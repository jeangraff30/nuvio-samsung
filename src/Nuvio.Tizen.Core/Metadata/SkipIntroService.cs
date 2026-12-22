using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Metadata;

/// <summary>
/// Agrega segmentos de pulo (abertura, recap, encerramento) a partir de 3 provedores em paralelo,
/// espelhando o SkipIntroRepository do Nuvio Android:
/// 1. IntroDB (api.introdb.app)
/// 2. AniSkip (api.aniskip.com/v2 — gratuito, sem API key, via MAL ID)
/// 3. Anime-Skip (api.anime-skip.com/graphql — via AniList ID + X-Client-ID opcional)
/// </summary>
public sealed class SkipIntroService
{
    private const string IntroDbBaseUrl = "https://api.introdb.app";
    private const string AniSkipBaseUrl = "https://api.aniskip.com/v2/";
    private const string AnimeSkipBaseUrl = "https://api.anime-skip.com/";
    private const string ArmBaseUrl = "https://arm.haglund.dev/api/v2/";
    private const string NoIdMarker = "__none__";

    private sealed record ResolvedAnimeIds(string? ImdbId, string? MalId, string? AniListId);

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, List<IntroSkipSegment>> _segmentCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ResolvedAnimeIds> _armCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _animeSkipShowIdCache = new(StringComparer.OrdinalIgnoreCase);

    public SkipIntroService(HttpClient httpClient)
    {
        _http = httpClient;
    }

    public async Task<List<IntroSkipSegment>> FetchSkipSegmentsAsync(
        string? contentId,
        string? imdbId,
        int? season,
        int? episode,
        bool animeSkipEnabled = true,
        string? animeSkipClientId = null,
        CancellationToken ct = default)
    {
        if (episode is not > 0) return new List<IntroSkipSegment>();

        string normalizedContent = (contentId ?? string.Empty).Trim();
        string normalizedImdb = (imdbId ?? string.Empty).Trim();
        if (!normalizedImdb.StartsWith("tt", StringComparison.OrdinalIgnoreCase) &&
            normalizedContent.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            normalizedImdb = normalizedContent.Split(':')[0];
        }

        int ep = episode.Value;
        int? s = season is > 0 ? season : null;
        string cleanClientId = (animeSkipClientId ?? string.Empty).Trim();
        string cacheKey = $"{normalizedContent}|{normalizedImdb}|S{s ?? 0}E{ep}|{(animeSkipEnabled ? 1 : 0)}|{(cleanClientId.Length > 0 ? 1 : 0)}";
        if (_segmentCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            var linkedCt = timeoutCts.Token;

            // 1. Dispara IntroDB em paralelo se houver IMDb + temporada
            Task<List<IntroSkipSegment>> introDbTask = !string.IsNullOrWhiteSpace(normalizedImdb) && s is > 0
                ? FetchFromIntroDbAsync(normalizedImdb, s.Value, ep, linkedCt)
                : Task.FromResult(new List<IntroSkipSegment>());

            // 2. Resolve IDs de anime (MAL + AniList) a partir de kitsu:/mal:/anilist:/tt...
            Task<ResolvedAnimeIds?> animeIdsTask = animeSkipEnabled
                ? ResolveAnimeIdsAsync(normalizedContent, normalizedImdb, s, linkedCt)
                : Task.FromResult<ResolvedAnimeIds?>(null);

            var animeIds = await animeIdsTask.ConfigureAwait(false);

            // Se não tínhamos IMDb mas ARM descobriu o IMDb a partir de kitsu/mal, consulta IntroDB também
            if (string.IsNullOrWhiteSpace(normalizedImdb) &&
                !string.IsNullOrWhiteSpace(animeIds?.ImdbId) &&
                s is > 0)
            {
                introDbTask = FetchFromIntroDbAsync(animeIds!.ImdbId!, s.Value, ep, linkedCt);
            }

            Task<List<IntroSkipSegment>> aniSkipTask = animeSkipEnabled && !string.IsNullOrWhiteSpace(animeIds?.MalId)
                ? FetchFromAniSkipAsync(animeIds!.MalId!, ep, linkedCt)
                : Task.FromResult(new List<IntroSkipSegment>());

            Task<List<IntroSkipSegment>> animeSkipTask = animeSkipEnabled &&
                                                         !string.IsNullOrWhiteSpace(cleanClientId) &&
                                                         !string.IsNullOrWhiteSpace(animeIds?.AniListId)
                ? FetchFromAnimeSkipGraphQlAsync(animeIds!.AniListId!, ep, s, cleanClientId, linkedCt)
                : Task.FromResult(new List<IntroSkipSegment>());

            await Task.WhenAll(introDbTask, aniSkipTask, animeSkipTask).ConfigureAwait(false);

            var merged = MergeByPriority(
                introDbTask.Result,
                aniSkipTask.Result,
                animeSkipTask.Result);

            if (merged.Count > 0)
            {
                _segmentCache[cacheKey] = merged;
            }
            return merged;
        }
        catch
        {
            return new List<IntroSkipSegment>();
        }
    }

    private async Task<ResolvedAnimeIds?> ResolveAnimeIdsAsync(
        string contentId,
        string imdbId,
        int? season,
        CancellationToken ct)
    {
        string? directMal = null;
        string? directAniList = null;
        string? armSource = null;
        string? armId = null;

        if (!string.IsNullOrWhiteSpace(contentId))
        {
            var parts = contentId.Split(':');
            string prefix = parts[0].ToLowerInvariant();
            string val = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            if (prefix == "mal" && !string.IsNullOrWhiteSpace(val))
            {
                directMal = val;
                armSource = "myanimelist";
                armId = val;
            }
            else if (prefix == "anilist" && !string.IsNullOrWhiteSpace(val))
            {
                directAniList = val;
                armSource = "anilist";
                armId = val;
            }
            else if (prefix == "kitsu" && !string.IsNullOrWhiteSpace(val))
            {
                armSource = "kitsu";
                armId = val;
            }
        }

        if (armSource is null && !string.IsNullOrWhiteSpace(imdbId) && imdbId.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            armSource = "imdb";
            armId = imdbId;
        }

        if (armSource is null || string.IsNullOrWhiteSpace(armId))
        {
            return directMal is not null || directAniList is not null
                ? new ResolvedAnimeIds(imdbId, directMal, directAniList)
                : null;
        }

        string cacheKey = $"{armSource}:{armId}:S{season ?? 1}";
        if (_armCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            string url = armSource == "imdb"
                ? $"{ArmBaseUrl}imdb?id={Uri.EscapeDataString(armId)}"
                : $"{ArmBaseUrl}ids?source={Uri.EscapeDataString(armSource)}&id={Uri.EscapeDataString(armId)}";

            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var fallback = new ResolvedAnimeIds(imdbId, directMal, directAniList);
                _armCache[cacheKey] = fallback;
                return fallback;
            }

            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var node = JsonNode.Parse(raw);
            JsonObject? bestObj = null;

            if (node is JsonObject singleObj)
            {
                bestObj = singleObj;
            }
            else if (node is JsonArray arr && arr.Count > 0)
            {
                // Para /api/v2/imdb, o ARM retorna uma lista ordenada por temporada (índice season-1)
                int idx = season is > 1 && (season.Value - 1) < arr.Count ? (season.Value - 1) : 0;
                bestObj = arr[idx] as JsonObject ?? arr[0] as JsonObject;
            }

            string? mal = directMal ?? ReadIdAsString(bestObj?["myanimelist"]);
            string? anilist = directAniList ?? ReadIdAsString(bestObj?["anilist"]);
            string? resolvedImdb = !string.IsNullOrWhiteSpace(imdbId) ? imdbId : ReadIdAsString(bestObj?["imdb"]);

            var resolved = new ResolvedAnimeIds(resolvedImdb, mal, anilist);
            _armCache[cacheKey] = resolved;
            return resolved;
        }
        catch
        {
            return directMal is not null || directAniList is not null
                ? new ResolvedAnimeIds(imdbId, directMal, directAniList)
                : null;
        }
    }

    private async Task<List<IntroSkipSegment>> FetchFromIntroDbAsync(string imdbId, int season, int episode, CancellationToken ct)
    {
        var results = new List<IntroSkipSegment>();
        try
        {
            var url = $"{IntroDbBaseUrl}/segments?imdb_id={Uri.EscapeDataString(imdbId)}&season={season}&episode={episode}";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (node is JsonObject obj)
                {
                    TryAddIntroDbSegment(results, obj["recap"] as JsonObject, "recap", "Pular Recap");
                    TryAddIntroDbSegment(results, obj["intro"] as JsonObject, "intro", "Pular Abertura");
                    TryAddIntroDbSegment(results, obj["outro"] as JsonObject, "outro", "Pular Encerramento");
                    TryAddIntroDbSegment(results, obj["credits"] as JsonObject, "credits", "Pular Créditos");
                }
                if (results.Count > 0) return results;
            }

            var introUrl = $"{IntroDbBaseUrl}/intro?imdb_id={Uri.EscapeDataString(imdbId)}&season={season}&episode={episode}";
            using var introResp = await _http.GetAsync(introUrl, ct).ConfigureAwait(false);
            if (introResp.IsSuccessStatusCode)
            {
                var introObj = JsonNode.Parse(await introResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
                TryAddIntroDbSegment(results, introObj, "intro", "Pular Abertura");
            }
        }
        catch { }
        return results;
    }

    private async Task<List<IntroSkipSegment>> FetchFromAniSkipAsync(string malId, int episode, CancellationToken ct)
    {
        var results = new List<IntroSkipSegment>();
        try
        {
            var url = $"{AniSkipBaseUrl}skip-times/{Uri.EscapeDataString(malId)}/{episode}?types[]=op&types[]=ed&types[]=recap&types[]=mixed-op&types[]=mixed-ed&episodeLength=0";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return results;

            var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            if (node?["found"]?.GetValue<bool>() != true) return results;

            if (node["results"] is JsonArray arr)
            {
                foreach (var item in arr.OfType<JsonObject>())
                {
                    var skipType = item["skipType"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? string.Empty;
                    var interval = item["interval"] as JsonObject;
                    double? startSec = interval?["startTime"]?.GetValue<double?>();
                    double? endSec = interval?["endTime"]?.GetValue<double?>();
                    if (startSec is null || endSec is null || double.IsNaN(startSec.Value) || double.IsNaN(endSec.Value)) continue;
                    if (startSec.Value < 0 || endSec.Value <= startSec.Value) continue;

                    var (normType, label) = MapSkipType(skipType);
                    if (normType is null) continue;

                    results.Add(new IntroSkipSegment
                    {
                        StartMs = (long)(startSec.Value * 1000.0),
                        EndMs = (long)(endSec.Value * 1000.0),
                        Type = normType,
                        Label = label,
                        Provider = "aniskip"
                    });
                }
            }
        }
        catch { }
        return results;
    }

    private async Task<List<IntroSkipSegment>> FetchFromAnimeSkipGraphQlAsync(
        string anilistId,
        int episode,
        int? season,
        string clientId,
        CancellationToken ct)
    {
        try
        {
            var showIds = await ResolveAnimeSkipShowIdsAsync(anilistId, clientId, ct).ConfigureAwait(false);
            if (showIds.Count == 0) return new List<IntroSkipSegment>();

            foreach (var showId in showIds)
            {
                var query = $"{{ findEpisodesByShowId(showId: \"{EscapeGraphQl(showId)}\") {{ season number baseDuration timestamps {{ at type {{ name }} }} }} }}";
                var data = await PostAnimeSkipGraphQlAsync(clientId, query, ct).ConfigureAwait(false);
                if (data?["findEpisodesByShowId"] is not JsonArray episodes) continue;

                List<IntroSkipSegment>? best = null;
                int bestCats = 0;

                foreach (var epObj in episodes.OfType<JsonObject>())
                {
                    if (!int.TryParse(ReadIdAsString(epObj["number"]), NumberStyles.Integer, CultureInfo.InvariantCulture, out int epNum) ||
                        epNum != episode)
                    {
                        continue;
                    }

                    if (season is > 0 &&
                        int.TryParse(ReadIdAsString(epObj["season"]), NumberStyles.Integer, CultureInfo.InvariantCulture, out int epSeason) &&
                        epSeason > 0 && epSeason != season.Value)
                    {
                        continue;
                    }

                    double? baseDuration = epObj["baseDuration"]?.GetValue<double?>();
                    var parsed = ParseAnimeSkipTimestamps(epObj["timestamps"] as JsonArray, baseDuration);
                    if (parsed.Count == 0) continue;

                    int cats = parsed.Select(x => SegmentCategory(x.Type)).Where(c => c is not null).Distinct().Count();
                    if (best is null || cats > bestCats || (cats == bestCats && parsed.Count > best.Count))
                    {
                        best = parsed;
                        bestCats = cats;
                    }
                }

                if (best is { Count: > 0 })
                {
                    return best;
                }
            }
        }
        catch { }
        return new List<IntroSkipSegment>();
    }

    private async Task<List<string>> ResolveAnimeSkipShowIdsAsync(string anilistId, string clientId, CancellationToken ct)
    {
        if (_animeSkipShowIdCache.TryGetValue(anilistId, out var cached))
        {
            return cached == NoIdMarker ? new List<string>() : new List<string> { cached };
        }

        var query = $"{{ findShowsByExternalId(service: ANILIST, serviceId: \"{EscapeGraphQl(anilistId)}\") {{ id }} }}";
        var data = await PostAnimeSkipGraphQlAsync(clientId, query, ct).ConfigureAwait(false);
        var ids = new List<string>();
        if (data?["findShowsByExternalId"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>())
            {
                var id = item["id"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
            }
        }

        if (ids.Count == 1) _animeSkipShowIdCache[anilistId] = ids[0];
        else if (ids.Count == 0) _animeSkipShowIdCache[anilistId] = NoIdMarker;

        return ids;
    }

    private async Task<JsonObject?> PostAnimeSkipGraphQlAsync(string clientId, string query, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{AnimeSkipBaseUrl}graphql");
        req.Headers.TryAddWithoutValidation("X-Client-ID", clientId);
        var payload = JsonSerializer.Serialize(new { query });
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
        return root?["data"] as JsonObject;
    }

    private static List<IntroSkipSegment> ParseAnimeSkipTimestamps(JsonArray? timestamps, double? baseDuration)
    {
        var results = new List<IntroSkipSegment>();
        if (timestamps is null || timestamps.Count == 0) return results;

        var items = new List<(double At, string TypeName)>();
        foreach (var ts in timestamps.OfType<JsonObject>())
        {
            double? at = ts["at"]?.GetValue<double?>();
            string? typeName = (ts["type"] as JsonObject)?["name"]?.GetValue<string>();
            if (at is >= 0 && !string.IsNullOrWhiteSpace(typeName))
            {
                items.Add((at.Value, typeName!.Trim().ToLowerInvariant()));
            }
        }
        items.Sort((a, b) => a.At.CompareTo(b.At));

        for (int i = 0; i < items.Count; i++)
        {
            var (at, rawType) = items[i];
            var (normType, label) = rawType switch
            {
                "intro" or "new intro" or "mixed intro" => ("intro", "Pular Abertura"),
                "credits" or "new credits" or "mixed credits" => ("outro", "Pular Encerramento"),
                "recap" => ("recap", "Pular Recap"),
                _ => ((string?)null, string.Empty)
            };
            if (normType is null) continue;

            double endSec;
            if (i + 1 < items.Count)
            {
                endSec = items[i + 1].At;
                if (endSec <= at) continue;
            }
            else if (normType == "outro" && (baseDuration is null || at >= baseDuration.Value / 2.0))
            {
                endSec = baseDuration is > 0 && baseDuration.Value > at ? baseDuration.Value : at + 120.0;
            }
            else
            {
                continue;
            }

            results.Add(new IntroSkipSegment
            {
                StartMs = (long)(at * 1000.0),
                EndMs = (long)(endSec * 1000.0),
                Type = normType,
                Label = label,
                Provider = "animeskip"
            });
        }

        return results;
    }

    private static List<IntroSkipSegment> MergeByPriority(params List<IntroSkipSegment>[] providerResults)
    {
        var chosen = new Dictionary<string, IntroSkipSegment>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var list in providerResults)
        {
            foreach (var seg in list)
            {
                var cat = SegmentCategory(seg.Type);
                if (cat is null || chosen.ContainsKey(cat)) continue;
                chosen[cat] = seg;
                order.Add(cat);
            }
        }
        return order.Select(k => chosen[k]).OrderBy(s => s.StartMs).ToList();
    }

    private static void TryAddIntroDbSegment(List<IntroSkipSegment> target, JsonObject? obj, string type, string label)
    {
        if (obj is null) return;
        long? startMs = obj["start_ms"]?.GetValue<long?>();
        long? endMs = obj["end_ms"]?.GetValue<long?>();
        if (startMs is null && obj["start_sec"]?.GetValue<double?>() is { } ss) startMs = (long)(ss * 1000.0);
        if (endMs is null && obj["end_sec"]?.GetValue<double?>() is { } es) endMs = (long)(es * 1000.0);
        if (startMs is >= 0 && endMs > startMs)
        {
            target.Add(new IntroSkipSegment
            {
                StartMs = startMs.Value,
                EndMs = endMs.Value,
                Type = type,
                Label = label,
                Provider = "introdb"
            });
        }
    }

    private static (string? NormType, string Label) MapSkipType(string skipType) => skipType switch
    {
        "op" or "mixed-op" or "intro" => ("intro", "Pular Abertura"),
        "ed" or "mixed-ed" or "outro" or "credits" or "ending" => ("outro", "Pular Encerramento"),
        "recap" => ("recap", "Pular Recap"),
        _ => (null, string.Empty)
    };

    private static string? SegmentCategory(string? type) => (type ?? string.Empty).ToLowerInvariant() switch
    {
        "intro" or "op" or "mixed-op" => "opening",
        "outro" or "ed" or "mixed-ed" or "credits" or "ending" => "ending",
        "recap" => "recap",
        _ => null
    };

    private static string? ReadIdAsString(JsonNode? node)
    {
        if (node is null) return null;
        try
        {
            if (node is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) return s.Trim();
                if (v.TryGetValue<long>(out var l) && l > 0) return l.ToString(CultureInfo.InvariantCulture);
            }
        }
        catch { }
        return null;
    }

    private static string EscapeGraphQl(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
