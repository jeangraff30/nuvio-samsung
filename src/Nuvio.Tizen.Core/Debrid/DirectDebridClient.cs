using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Streams;

namespace Nuvio.Tizen.Core.Debrid;

/// <summary>
/// Resolves Debrid clientResolve or infoHash/magnet streams directly via TorBox,
/// Real-Debrid, or Premiumize REST APIs, including pack episode matching.
/// </summary>
public sealed class DirectDebridClient : IDisposable
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".mov", ".m4v", ".ts", ".m2ts", ".webm"
    };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _torboxBaseUrl;
    private readonly string _realDebridBaseUrl;
    private readonly string _premiumizeBaseUrl;

    public DirectDebridClient(
        HttpClient? httpClient = null,
        string torboxBaseUrl = "https://api.torbox.app",
        string realDebridBaseUrl = "https://api.real-debrid.com/rest/1.0",
        string premiumizeBaseUrl = "https://www.premiumize.me")
    {
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        _torboxBaseUrl = torboxBaseUrl.TrimEnd('/');
        _realDebridBaseUrl = realDebridBaseUrl.TrimEnd('/');
        _premiumizeBaseUrl = premiumizeBaseUrl.TrimEnd('/');
    }

    public async Task<DebridResolveOutcome> ResolveStreamAsync(
        AddonStreamItem stream,
        DebridKeys keys,
        int? season = null,
        int? episode = null,
        CancellationToken ct = default)
    {
        if (stream.IsDirectHttp)
        {
            return new DebridResolveOutcome
            {
                Success = true,
                Url = stream.Url,
                Filename = stream.Filename,
                ProviderUsed = "Direct"
            };
        }

        var magnet = !string.IsNullOrWhiteSpace(stream.ClientResolveMagnetUri)
            ? stream.ClientResolveMagnetUri!
            : BuildMagnetUri(stream.ClientResolveInfoHash ?? stream.InfoHash);

        if (string.IsNullOrWhiteSpace(magnet))
        {
            return new DebridResolveOutcome { Success = false, ErrorMessage = "Stream sem URL nem infoHash/magnet." };
        }

        var provider = PickProvider(stream.ClientResolveService, keys);
        if (provider is null)
        {
            return new DebridResolveOutcome
            {
                Success = false,
                ErrorMessage = "Nenhuma chave Debrid (TorBox, Premiumize ou Real-Debrid) configurada."
            };
        }

        var hintIdx = stream.ClientResolveFileIdx ?? stream.FileIdx;
        var hintName = stream.ClientResolveFilename ?? stream.Filename;

        return provider switch
        {
            "torbox" => await ResolveTorboxAsync(keys.TorboxApiKey.Trim(), magnet, hintIdx, hintName, season, episode, ct).ConfigureAwait(false),
            "realdebrid" => await ResolveRealDebridAsync(keys.RealDebridApiKey.Trim(), magnet, hintIdx, hintName, season, episode, ct).ConfigureAwait(false),
            "premiumize" => await ResolvePremiumizeAsync(keys.PremiumizeApiKey.Trim(), magnet, hintName, season, episode, ct).ConfigureAwait(false),
            _ => new DebridResolveOutcome { Success = false, ErrorMessage = $"Provedor Debrid não suportado: {provider}" }
        };
    }

    private static string? PickProvider(string? requestedService, DebridKeys keys)
    {
        var req = (requestedService ?? string.Empty).Trim().ToLowerInvariant();
        if (req is "torbox" && !string.IsNullOrWhiteSpace(keys.TorboxApiKey)) return "torbox";
        if (req is "premiumize" && !string.IsNullOrWhiteSpace(keys.PremiumizeApiKey)) return "premiumize";
        if (req is "realdebrid" or "real-debrid" && !string.IsNullOrWhiteSpace(keys.RealDebridApiKey)) return "realdebrid";

        if (!string.IsNullOrWhiteSpace(keys.TorboxApiKey)) return "torbox";
        if (!string.IsNullOrWhiteSpace(keys.RealDebridApiKey)) return "realdebrid";
        if (!string.IsNullOrWhiteSpace(keys.PremiumizeApiKey)) return "premiumize";
        return null;
    }

    private async Task<DebridResolveOutcome> ResolveTorboxAsync(
        string apiKey,
        string magnet,
        int? fileIdx,
        string? filename,
        int? season,
        int? episode,
        CancellationToken ct)
    {
        try
        {
            using var form = new MultipartFormDataContent
            {
                { new StringContent(magnet), "magnet" },
                { new StringContent("true"), "add_only_if_cached" },
                { new StringContent("false"), "allow_zip" }
            };
            using var createReq = new HttpRequestMessage(HttpMethod.Post, $"{_torboxBaseUrl}/v1/api/torrents/createtorrent");
            createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            createReq.Content = form;

            using var createResp = await _http.SendAsync(createReq, ct).ConfigureAwait(false);
            var createBody = await createResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!createResp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "TorBox", ErrorMessage = $"TorBox HTTP {(int)createResp.StatusCode}" };
            }

            var createNode = JsonNode.Parse(createBody)?.AsObject();
            var torrentId = createNode?["data"]?["torrent_id"]?.GetValue<int?>()
                ?? createNode?["data"]?["id"]?.GetValue<int?>();
            if (torrentId is null)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "TorBox", ErrorMessage = "TorBox: torrent não está em cache ou resposta inválida." };
            }

            using var infoReq = new HttpRequestMessage(HttpMethod.Get, $"{_torboxBaseUrl}/v1/api/torrents/mylist?id={torrentId}&bypass_cache=true");
            infoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var infoResp = await _http.SendAsync(infoReq, ct).ConfigureAwait(false);
            if (!infoResp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "TorBox", ErrorMessage = $"TorBox mylist HTTP {(int)infoResp.StatusCode}" };
            }

            var infoJson = JsonNode.Parse(await infoResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var filesArr = infoJson?["data"]?["files"] as JsonArray;
            var candidates = new List<DebridFileCandidate>();
            if (filesArr is not null)
            {
                int i = 0;
                foreach (var f in filesArr.OfType<JsonObject>())
                {
                    int id = f["id"]?.GetValue<int?>() ?? i;
                    string name = f["short_name"]?.GetValue<string>() ?? f["name"]?.GetValue<string>() ?? string.Empty;
                    long size = f["size"]?.GetValue<long?>() ?? 0;
                    candidates.Add(new DebridFileCandidate(id, i, name, size, null));
                    i++;
                }
            }

            var chosen = SelectBestVideoFile(candidates, fileIdx, filename, season, episode);
            if (chosen is null)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "TorBox", ErrorMessage = "TorBox: nenhum arquivo de vídeo compatível encontrado." };
            }

            var dlUrl = $"{_torboxBaseUrl}/v1/api/torrents/requestdl?token={Uri.EscapeDataString(apiKey)}&torrent_id={torrentId}&file_id={chosen.Id}&zip_link=false&redirect=false&append_name=false";
            using var dlReq = new HttpRequestMessage(HttpMethod.Get, dlUrl);
            dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var dlResp = await _http.SendAsync(dlReq, ct).ConfigureAwait(false);
            if (!dlResp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "TorBox", ErrorMessage = $"TorBox requestdl HTTP {(int)dlResp.StatusCode}" };
            }

            var dlJson = JsonNode.Parse(await dlResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var resolved = dlJson?["data"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(resolved))
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "TorBox", ErrorMessage = "TorBox não retornou URL de download." };
            }

            return new DebridResolveOutcome { Success = true, Url = resolved, Filename = chosen.Name, ProviderUsed = "TorBox" };
        }
        catch (Exception ex)
        {
            return new DebridResolveOutcome { Success = false, ProviderUsed = "TorBox", ErrorMessage = ex.Message };
        }
    }

    private async Task<DebridResolveOutcome> ResolveRealDebridAsync(
        string apiKey,
        string magnet,
        int? fileIdx,
        string? filename,
        int? season,
        int? episode,
        CancellationToken ct)
    {
        string? torrentId = null;
        bool succeeded = false;
        try
        {
            using var addReq = new HttpRequestMessage(HttpMethod.Post, $"{_realDebridBaseUrl}/torrents/addMagnet");
            addReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            addReq.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("magnet", magnet) });

            using var addResp = await _http.SendAsync(addReq, ct).ConfigureAwait(false);
            if (!addResp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = $"RD addMagnet HTTP {(int)addResp.StatusCode}" };
            }
            var addJson = JsonNode.Parse(await addResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            torrentId = addJson?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(torrentId))
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = "RD: ID do torrent vazio." };
            }

            using var infoBeforeReq = new HttpRequestMessage(HttpMethod.Get, $"{_realDebridBaseUrl}/torrents/info/{torrentId}");
            infoBeforeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var infoBeforeResp = await _http.SendAsync(infoBeforeReq, ct).ConfigureAwait(false);
            if (!infoBeforeResp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = $"RD info HTTP {(int)infoBeforeResp.StatusCode}" };
            }

            var infoBeforeJson = JsonNode.Parse(await infoBeforeResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var candidates = new List<DebridFileCandidate>();
            if (infoBeforeJson?["files"] is JsonArray filesArr)
            {
                int i = 0;
                foreach (var f in filesArr.OfType<JsonObject>())
                {
                    int id = f["id"]?.GetValue<int?>() ?? (i + 1);
                    string path = f["path"]?.GetValue<string>() ?? string.Empty;
                    long bytes = f["bytes"]?.GetValue<long?>() ?? 0;
                    candidates.Add(new DebridFileCandidate(id, i, path, bytes, null));
                    i++;
                }
            }

            var chosen = SelectBestVideoFile(candidates, fileIdx, filename, season, episode);
            if (chosen is null)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = "RD: nenhum arquivo de vídeo encontrado." };
            }

            using var selReq = new HttpRequestMessage(HttpMethod.Post, $"{_realDebridBaseUrl}/torrents/selectFiles/{torrentId}");
            selReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            selReq.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("files", chosen.Id.ToString()) });
            using var selResp = await _http.SendAsync(selReq, ct).ConfigureAwait(false);
            if (!selResp.IsSuccessStatusCode && (int)selResp.StatusCode != 202)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = $"RD selectFiles HTTP {(int)selResp.StatusCode}" };
            }

            using var infoAfterReq = new HttpRequestMessage(HttpMethod.Get, $"{_realDebridBaseUrl}/torrents/info/{torrentId}");
            infoAfterReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var infoAfterResp = await _http.SendAsync(infoAfterReq, ct).ConfigureAwait(false);
            if (!infoAfterResp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = $"RD infoAfter HTTP {(int)infoAfterResp.StatusCode}" };
            }

            var infoAfterJson = JsonNode.Parse(await infoAfterResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var status = infoAfterJson?["status"]?.GetValue<string>() ?? string.Empty;
            var link = (infoAfterJson?["links"] as JsonArray)?.FirstOrDefault()?.GetValue<string>();
            if (!status.Equals("downloaded", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(link))
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = $"RD: torrent não está instantâneo (status={status})." };
            }

            using var unrestrictReq = new HttpRequestMessage(HttpMethod.Post, $"{_realDebridBaseUrl}/unrestrict/link");
            unrestrictReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            unrestrictReq.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("link", link) });
            using var unrestrictResp = await _http.SendAsync(unrestrictReq, ct).ConfigureAwait(false);
            if (!unrestrictResp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = $"RD unrestrict HTTP {(int)unrestrictResp.StatusCode}" };
            }

            var unrestrictJson = JsonNode.Parse(await unrestrictResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var download = unrestrictJson?["download"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(download))
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = "RD não retornou link final." };
            }

            succeeded = true;
            return new DebridResolveOutcome
            {
                Success = true,
                Url = download,
                Filename = unrestrictJson?["filename"]?.GetValue<string>() ?? chosen.Name,
                ProviderUsed = "Real-Debrid"
            };
        }
        catch (Exception ex)
        {
            return new DebridResolveOutcome { Success = false, ProviderUsed = "Real-Debrid", ErrorMessage = ex.Message };
        }
        finally
        {
            if (!succeeded && !string.IsNullOrWhiteSpace(torrentId))
            {
                try
                {
                    using var delReq = new HttpRequestMessage(HttpMethod.Delete, $"{_realDebridBaseUrl}/torrents/delete/{torrentId}");
                    delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    await _http.SendAsync(delReq, CancellationToken.None).ConfigureAwait(false);
                }
                catch { /* ignore cleanup */ }
            }
        }
    }

    private async Task<DebridResolveOutcome> ResolvePremiumizeAsync(
        string apiKey,
        string magnet,
        string? filename,
        int? season,
        int? episode,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_premiumizeBaseUrl}/api/transfer/directdl");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("src", magnet) });

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Premiumize", ErrorMessage = $"Premiumize HTTP {(int)resp.StatusCode}" };
            }

            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (string.Equals(json?["status"]?.GetValue<string>(), "error", StringComparison.OrdinalIgnoreCase))
            {
                return new DebridResolveOutcome
                {
                    Success = false,
                    ProviderUsed = "Premiumize",
                    ErrorMessage = json?["message"]?.GetValue<string>() ?? "Premiumize erro"
                };
            }

            var candidates = new List<DebridFileCandidate>();
            if (json?["content"] is JsonArray arr)
            {
                int i = 0;
                foreach (var item in arr.OfType<JsonObject>())
                {
                    var path = item["path"]?.GetValue<string>() ?? string.Empty;
                    var link = item["link"]?.GetValue<string>();
                    long size = item["size"]?.GetValue<long?>() ?? 0;
                    if (!string.IsNullOrWhiteSpace(link))
                    {
                        candidates.Add(new DebridFileCandidate(i, i, path, size, link));
                    }
                    i++;
                }
            }

            var chosen = SelectBestVideoFile(candidates, null, filename, season, episode);
            if (chosen?.DirectLink is null)
            {
                return new DebridResolveOutcome { Success = false, ProviderUsed = "Premiumize", ErrorMessage = "Premiumize: arquivo não encontrado no cache." };
            }

            return new DebridResolveOutcome
            {
                Success = true,
                Url = chosen.DirectLink,
                Filename = chosen.Name,
                ProviderUsed = "Premiumize"
            };
        }
        catch (Exception ex)
        {
            return new DebridResolveOutcome { Success = false, ProviderUsed = "Premiumize", ErrorMessage = ex.Message };
        }
    }

    internal static DebridFileCandidate? SelectBestVideoFile(
        IReadOnlyList<DebridFileCandidate> candidates,
        int? fileIdx,
        string? filename,
        int? season,
        int? episode)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var videoOnly = candidates
            .Where(c => VideoExtensions.Contains(Path.GetExtension(c.Name)))
            .ToList();
        var pool = videoOnly.Count > 0 ? videoOnly : candidates.ToList();

        if (!string.IsNullOrWhiteSpace(filename))
        {
            var leaf = Path.GetFileName(filename.Trim());
            var exact = pool.FirstOrDefault(c => Path.GetFileName(c.Name).Equals(leaf, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }

        if (episode is > 0)
        {
            // Prioriza SxxEyy exato (score 3) e também cobre animes com numeração absoluta (ex.: "Black Clover - 70", "E070", score 2)
            var matched = pool
                .Select(c => (Candidate: c, Score: StreamEpisodeMatcher.ScoreFilenameForEpisode(c.Name, season, episode)))
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Candidate.SizeBytes)
                .Select(x => x.Candidate)
                .FirstOrDefault();
            if (matched is not null) return matched;
        }

        if (fileIdx is >= 0)
        {
            var byIdx = pool.FirstOrDefault(c => c.Index == fileIdx.Value || c.Id == fileIdx.Value);
            if (byIdx is not null) return byIdx;
        }

        return pool.OrderByDescending(c => c.SizeBytes).First();
    }

    private static string? BuildMagnetUri(string? infoHash)
    {
        var hash = (infoHash ?? string.Empty).Trim();
        return string.IsNullOrEmpty(hash) ? null : $"magnet:?xt=urn:btih:{hash}";
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    internal sealed record DebridFileCandidate(int Id, int Index, string Name, long SizeBytes, string? DirectLink);
}
