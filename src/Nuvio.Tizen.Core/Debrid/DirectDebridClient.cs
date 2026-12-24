using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Streams;

namespace Nuvio.Tizen.Core.Debrid;

public sealed record DebridDeviceAuthSession(
    string ProviderId,
    string DeviceCode,
    string UserCode,
    string VerificationUrl,
    string FriendlyVerificationUrl,
    int IntervalSeconds,
    string? ExpiresAt);

public enum DebridDeviceAuthPollStatus
{
    Authorized,
    Pending,
    Expired,
    Failed
}

public sealed record DebridDeviceAuthPollResult(
    DebridDeviceAuthPollStatus Status,
    string? AccessToken = null,
    string? ErrorMessage = null);

public sealed record DebridCachedHashInfo(
    string ProviderId,
    string ProviderName,
    string? Name,
    long? SizeBytes);

/// <summary>
/// Full Android-parity Direct Debrid client for TorBox, Real-Debrid, and Premiumize:
/// - Direct resolution for clientResolve / infoHash / magnet streams with pack episode matching
/// - Device Code / QR authentication for TorBox and Premiumize
/// - Batch cache verification (checkcached) for TorBox (with alias fallback) and Premiumize
/// - Instant playback pre-resolution with bounded in-memory resolved link cache
/// </summary>
public sealed class DirectDebridClient : IDisposable
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".mov", ".m4v", ".ts", ".m2ts", ".webm"
    };

    private static readonly Regex BtihRegex = new(@"btih:([0-9a-fA-F]{32,40})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly TimeSpan ResolvedCacheTtl = TimeSpan.FromMinutes(25);

    private sealed record CachedResolutionEntry(DebridResolveOutcome Outcome, DateTimeOffset ExpiresAtUtc);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _torboxBaseUrl;
    private readonly string _realDebridBaseUrl;
    private readonly string _premiumizeBaseUrl;
    private readonly ConcurrentDictionary<string, CachedResolutionEntry> _resolvedCache = new(StringComparer.OrdinalIgnoreCase);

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

    public static string? ExtractNormalizedInfoHash(AddonStreamItem stream)
    {
        var direct = (stream.ClientResolveInfoHash ?? stream.InfoHash)?.Trim();
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct.ToLowerInvariant();
        }
        if (!string.IsNullOrWhiteSpace(stream.ClientResolveMagnetUri))
        {
            var m = BtihRegex.Match(stream.ClientResolveMagnetUri!);
            if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
        }
        return null;
    }

    public DebridResolveOutcome? TryGetCachedResolution(AddonStreamItem stream, int? season = null, int? episode = null, string? preferredProvider = null)
    {
        var key = BuildResolutionCacheKey(stream, season, episode, preferredProvider);
        if (string.IsNullOrEmpty(key)) return null;
        if (_resolvedCache.TryGetValue(key, out var entry))
        {
            if (DateTimeOffset.UtcNow < entry.ExpiresAtUtc)
            {
                return entry.Outcome;
            }
            _resolvedCache.TryRemove(key, out _);
        }
        return null;
    }

    public void ClearResolvedCache() => _resolvedCache.Clear();

    public async Task<DebridResolveOutcome> ResolveStreamAsync(
        AddonStreamItem stream,
        DebridKeys keys,
        int? season = null,
        int? episode = null,
        CancellationToken ct = default,
        string? preferredProvider = null,
        bool enabled = true)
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

        if (!enabled)
        {
            return new DebridResolveOutcome { Success = false, ErrorMessage = "Debrid direto desativado nas configurações." };
        }

        var cacheKey = BuildResolutionCacheKey(stream, season, episode, preferredProvider);
        if (!string.IsNullOrEmpty(cacheKey) &&
            _resolvedCache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow < cached.ExpiresAtUtc)
        {
            return cached.Outcome;
        }

        var magnet = !string.IsNullOrWhiteSpace(stream.ClientResolveMagnetUri)
            ? stream.ClientResolveMagnetUri!
            : BuildMagnetUri(stream.ClientResolveInfoHash ?? stream.InfoHash);

        if (string.IsNullOrWhiteSpace(magnet))
        {
            return new DebridResolveOutcome { Success = false, ErrorMessage = "Stream sem URL nem infoHash/magnet." };
        }

        var provider = PickProvider(stream.ClientResolveService, preferredProvider, keys);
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

        var outcome = provider switch
        {
            "torbox" => await ResolveTorboxAsync(keys.TorboxApiKey.Trim(), magnet, hintIdx, hintName, season, episode, ct).ConfigureAwait(false),
            "realdebrid" => await ResolveRealDebridAsync(keys.RealDebridApiKey.Trim(), magnet, hintIdx, hintName, season, episode, ct).ConfigureAwait(false),
            "premiumize" => await ResolvePremiumizeAsync(keys.PremiumizeApiKey.Trim(), magnet, hintName, season, episode, ct).ConfigureAwait(false),
            _ => new DebridResolveOutcome { Success = false, ErrorMessage = $"Provedor Debrid não suportado: {provider}" }
        };

        if (outcome.Success && !string.IsNullOrWhiteSpace(outcome.Url) && !string.IsNullOrEmpty(cacheKey))
        {
            if (_resolvedCache.Count > 64)
            {
                PruneExpiredCache();
            }
            _resolvedCache[cacheKey] = new CachedResolutionEntry(outcome, DateTimeOffset.UtcNow.Add(ResolvedCacheTtl));
        }

        return outcome;
    }

    /// <summary>
    /// Background instant-playback preparation (Android DirectDebridStreamPreparer parity):
    /// pre-resolves up to <paramref name="maxCount"/> top Debrid-backed streams so clicking Play starts immediately.
    /// </summary>
    public async Task<int> PreResolveTopStreamsAsync(
        IReadOnlyList<AddonStreamItem> streams,
        DebridKeys keys,
        string? preferredProvider,
        int maxCount,
        int? season,
        int? episode,
        CancellationToken ct = default)
    {
        if (maxCount <= 0 || streams.Count == 0) return 0;
        var provider = PickProvider(null, preferredProvider, keys);
        if (provider is null) return 0;

        int prepared = 0;
        int attempted = 0;
        int cap = Math.Clamp(maxCount, 1, 5);

        foreach (var stream in streams)
        {
            if (ct.IsCancellationRequested || prepared >= cap || attempted >= cap + 2) break;
            if (stream.IsDirectHttp || !stream.HasTorrentReference) continue;
            if (stream.DebridCacheVerified == false) continue;

            if (TryGetCachedResolution(stream, season, episode, preferredProvider) is not null)
            {
                prepared++;
                continue;
            }

            attempted++;
            try
            {
                var outcome = await ResolveStreamAsync(stream, keys, season, episode, ct, preferredProvider, enabled: true).ConfigureAwait(false);
                if (outcome.Success && !string.IsNullOrWhiteSpace(outcome.Url))
                {
                    prepared++;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Best-effort background preparation
            }
        }

        return prepared;
    }

    /// <summary>
    /// Batch torrent cache verification matching Android LocalDebridService (TorBox + Premiumize).
    /// </summary>
    public async Task<Dictionary<string, DebridCachedHashInfo>?> CheckCachedHashesAsync(
        IReadOnlyList<string> hashes,
        DebridKeys keys,
        string? preferredProvider = null,
        CancellationToken ct = default)
    {
        var normalized = hashes
            .Select(h => (h ?? string.Empty).Trim().ToLowerInvariant())
            .Where(h => h.Length >= 32)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .ToList();
        if (normalized.Count == 0) return new Dictionary<string, DebridCachedHashInfo>(StringComparer.OrdinalIgnoreCase);

        var provider = PickCacheCheckProvider(preferredProvider, keys);
        if (provider is null) return null;

        return provider switch
        {
            "torbox" => await CheckTorboxCachedAsync(keys.TorboxApiKey.Trim(), normalized, ct).ConfigureAwait(false),
            "premiumize" => await CheckPremiumizeCachedAsync(keys.PremiumizeApiKey.Trim(), normalized, ct).ConfigureAwait(false),
            _ => null
        };
    }

    public static bool SupportsBatchCacheCheck(DebridKeys keys, string? preferredProvider = null) =>
        PickCacheCheckProvider(preferredProvider, keys) is not null;

    // ── Device Code / QR Authentication (TorBox & Premiumize — Android parity) ──

    public async Task<DebridDeviceAuthSession?> StartDeviceAuthAsync(
        string providerId,
        string? premiumizeClientId = null,
        CancellationToken ct = default)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        if (norm == "torbox")
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{_torboxBaseUrl}/v1/api/user/auth/device/start?app=Nuvio");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var root = JsonNode.Parse(body)?.AsObject();
            if (root?["success"]?.GetValue<bool?>() == false) return null;
            var data = root?["data"]?.AsObject();
            var deviceCode = data?["device_code"]?.GetValue<string>()?.Trim();
            var userCode = data?["code"]?.GetValue<string>()?.Trim();
            var verUrl = data?["verification_url"]?.GetValue<string>()?.Trim();
            var friendlyUrl = data?["friendly_verification_url"]?.GetValue<string>()?.Trim();
            int interval = Math.Max(2, data?["interval"]?.GetValue<int?>() ?? 5);
            var expiresAt = data?["expires_at"]?.GetValue<string>()?.Trim();

            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode) || string.IsNullOrWhiteSpace(verUrl))
            {
                return null;
            }

            return new DebridDeviceAuthSession(
                ProviderId: "torbox",
                DeviceCode: deviceCode!,
                UserCode: userCode!,
                VerificationUrl: verUrl!,
                FriendlyVerificationUrl: !string.IsNullOrWhiteSpace(friendlyUrl) ? friendlyUrl! : verUrl!,
                IntervalSeconds: interval,
                ExpiresAt: expiresAt);
        }

        if (norm == "premiumize")
        {
            var cid = (premiumizeClientId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cid)) return null;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_premiumizeBaseUrl}/token")
            {
                Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("response_type", "device_code"),
                    new KeyValuePair<string, string>("client_id", cid)
                })
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var data = JsonNode.Parse(body)?.AsObject();
            var deviceCode = data?["device_code"]?.GetValue<string>()?.Trim();
            var userCode = data?["user_code"]?.GetValue<string>()?.Trim();
            var verUri = data?["verification_uri"]?.GetValue<string>()?.Trim();
            var verComplete = data?["verification_uri_complete"]?.GetValue<string>()?.Trim();
            int interval = Math.Max(2, data?["interval"]?.GetValue<int?>() ?? 5);
            int? expiresIn = data?["expires_in"]?.GetValue<int?>();

            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode) || string.IsNullOrWhiteSpace(verUri))
            {
                return null;
            }

            return new DebridDeviceAuthSession(
                ProviderId: "premiumize",
                DeviceCode: deviceCode!,
                UserCode: userCode!,
                VerificationUrl: verUri!,
                FriendlyVerificationUrl: !string.IsNullOrWhiteSpace(verComplete) ? verComplete! : verUri!,
                IntervalSeconds: interval,
                ExpiresAt: expiresIn is > 0 ? $"{expiresIn}s" : null);
        }

        return null;
    }

    public async Task<DebridDeviceAuthPollResult> PollDeviceAuthAsync(
        string providerId,
        string deviceCode,
        string? premiumizeClientId = null,
        CancellationToken ct = default)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        var code = (deviceCode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Failed, ErrorMessage: "Código de dispositivo inválido.");
        }

        if (norm == "torbox")
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_torboxBaseUrl}/v1/api/user/auth/device/token")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { device_code = code }), Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonObject? root = null;
            try { root = JsonNode.Parse(body)?.AsObject(); } catch { }

            var token = root?["data"]?["access_token"]?.GetValue<string>()?.Trim();
            if (resp.IsSuccessStatusCode && root?["success"]?.GetValue<bool?>() != false && !string.IsNullOrWhiteSpace(token))
            {
                return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Authorized, AccessToken: token);
            }

            var errMsg = $"{root?["error"]?.GetValue<string>()} {root?["detail"]?.GetValue<string>()} {body}".ToLowerInvariant();
            if (errMsg.Contains("pending") || errMsg.Contains("not authorized") || errMsg.Contains("not been used") ||
                errMsg.Contains("not used yet") || errMsg.Contains("scan the code") ||
                (int)resp.StatusCode is 404 or 409 or 425)
            {
                return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Pending);
            }
            if (errMsg.Contains("expired") || (int)resp.StatusCode == 410)
            {
                return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Expired, ErrorMessage: "Código expirado.");
            }
            return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Failed, ErrorMessage: root?["detail"]?.GetValue<string>() ?? root?["error"]?.GetValue<string>() ?? $"HTTP {(int)resp.StatusCode}");
        }

        if (norm == "premiumize")
        {
            var cid = (premiumizeClientId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(cid))
            {
                return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Failed, ErrorMessage: "Premiumize Client ID ausente.");
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_premiumizeBaseUrl}/token")
            {
                Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("grant_type", "device_code"),
                    new KeyValuePair<string, string>("code", code),
                    new KeyValuePair<string, string>("client_id", cid)
                })
            };
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonObject? root = null;
            try { root = JsonNode.Parse(body)?.AsObject(); } catch { }

            var token = root?["access_token"]?.GetValue<string>()?.Trim();
            if (resp.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(token))
            {
                return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Authorized, AccessToken: token);
            }

            var errCode = (root?["error"]?.GetValue<string>() ?? string.Empty).Trim().ToLowerInvariant();
            return errCode switch
            {
                "authorization_pending" or "slow_down" => new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Pending),
                "invalid_grant" or "expired_token" => new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Expired, ErrorMessage: "Código expirado."),
                _ => new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Failed, ErrorMessage: root?["error_description"]?.GetValue<string>() ?? errCode)
            };
        }

        return new DebridDeviceAuthPollResult(DebridDeviceAuthPollStatus.Failed, ErrorMessage: $"Provedor não suportado: {providerId}");
    }

    private async Task<Dictionary<string, DebridCachedHashInfo>?> CheckTorboxCachedAsync(
        string apiKey,
        List<string> hashes,
        CancellationToken ct)
    {
        var initial = await RequestTorboxCachedMapAsync(apiKey, hashes, ct).ConfigureAwait(false);
        if (initial is null) return null;

        // TorBox alternative-hash alias handling (matches Android resolveTorboxAliasMatches)
        if (initial.Keys.All(k => hashes.Contains(k, StringComparer.OrdinalIgnoreCase)))
        {
            return initial;
        }
        if (hashes.Count == 1)
        {
            var firstVal = initial.Values.FirstOrDefault();
            if (firstVal is not null)
            {
                return new Dictionary<string, DebridCachedHashInfo>(StringComparer.OrdinalIgnoreCase)
                {
                    [hashes[0]] = firstVal
                };
            }
            return initial;
        }

        var merged = new Dictionary<string, DebridCachedHashInfo>(initial, StringComparer.OrdinalIgnoreCase);
        var missing = hashes.Where(h => !merged.ContainsKey(h)).Take(12).ToList();
        foreach (var h in missing)
        {
            if (ct.IsCancellationRequested) break;
            var single = await RequestTorboxCachedMapAsync(apiKey, new List<string> { h }, ct).ConfigureAwait(false);
            var item = single?.Values.FirstOrDefault();
            if (item is not null)
            {
                merged[h] = item;
            }
        }
        return merged;
    }

    private async Task<Dictionary<string, DebridCachedHashInfo>?> RequestTorboxCachedMapAsync(
        string apiKey,
        List<string> hashes,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_torboxBaseUrl}/v1/api/torrents/checkcached?format=object")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { hashes }), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            if (root?["success"]?.GetValue<bool?>() == false) return null;

            var map = new Dictionary<string, DebridCachedHashInfo>(StringComparer.OrdinalIgnoreCase);
            if (root?["data"] is JsonObject dataObj)
            {
                foreach (var kv in dataObj)
                {
                    if (kv.Value is not JsonObject itemObj) continue;
                    var hashKey = kv.Key.Trim().ToLowerInvariant();
                    map[hashKey] = new DebridCachedHashInfo(
                        ProviderId: "torbox",
                        ProviderName: "TorBox",
                        Name: itemObj["name"]?.GetValue<string>(),
                        SizeBytes: itemObj["size"]?.GetValue<long?>());
                }
            }
            return map;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<Dictionary<string, DebridCachedHashInfo>?> CheckPremiumizeCachedAsync(
        string apiKey,
        List<string> hashes,
        CancellationToken ct)
    {
        try
        {
            var formItems = hashes
                .Select(h => new KeyValuePair<string, string>("items[]", $"magnet:?xt=urn:btih:{h}"))
                .ToList();
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_premiumizeBaseUrl}/api/cache/check")
            {
                Content = new FormUrlEncodedContent(formItems)
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            if (string.Equals(root?["status"]?.GetValue<string>(), "error", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var responses = root?["response"] as JsonArray;
            var filenames = root?["filename"] as JsonArray;
            var filesizes = root?["filesize"] as JsonArray;

            var map = new Dictionary<string, DebridCachedHashInfo>(StringComparer.OrdinalIgnoreCase);
            if (responses is null) return map;

            for (int i = 0; i < Math.Min(hashes.Count, responses.Count); i++)
            {
                if (responses[i]?.GetValue<bool?>() != true) continue;
                string? fn = i < (filenames?.Count ?? 0) ? filenames![i]?.GetValue<string>() : null;
                long? sz = null;
                if (i < (filesizes?.Count ?? 0) && filesizes![i] is { } szNode)
                {
                    if (long.TryParse(szNode.ToString(), out var parsedSz)) sz = parsedSz;
                }
                map[hashes[i]] = new DebridCachedHashInfo("premiumize", "Premiumize", fn, sz);
            }
            return map;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static string? PickProvider(string? requestedService, string? preferredProvider, DebridKeys keys)
    {
        var req = NormalizeProviderId(requestedService);
        if (req == "torbox" && !string.IsNullOrWhiteSpace(keys.TorboxApiKey)) return "torbox";
        if (req == "premiumize" && !string.IsNullOrWhiteSpace(keys.PremiumizeApiKey)) return "premiumize";
        if (req == "realdebrid" && !string.IsNullOrWhiteSpace(keys.RealDebridApiKey)) return "realdebrid";

        var pref = NormalizeProviderId(preferredProvider);
        if (pref == "torbox" && !string.IsNullOrWhiteSpace(keys.TorboxApiKey)) return "torbox";
        if (pref == "realdebrid" && !string.IsNullOrWhiteSpace(keys.RealDebridApiKey)) return "realdebrid";
        if (pref == "premiumize" && !string.IsNullOrWhiteSpace(keys.PremiumizeApiKey)) return "premiumize";

        if (!string.IsNullOrWhiteSpace(keys.TorboxApiKey)) return "torbox";
        if (!string.IsNullOrWhiteSpace(keys.RealDebridApiKey)) return "realdebrid";
        if (!string.IsNullOrWhiteSpace(keys.PremiumizeApiKey)) return "premiumize";
        return null;
    }

    private static string? PickCacheCheckProvider(string? preferredProvider, DebridKeys keys)
    {
        var pref = NormalizeProviderId(preferredProvider);
        if (pref == "torbox" && !string.IsNullOrWhiteSpace(keys.TorboxApiKey)) return "torbox";
        if (pref == "premiumize" && !string.IsNullOrWhiteSpace(keys.PremiumizeApiKey)) return "premiumize";

        if (!string.IsNullOrWhiteSpace(keys.TorboxApiKey)) return "torbox";
        if (!string.IsNullOrWhiteSpace(keys.PremiumizeApiKey)) return "premiumize";
        return null;
    }

    private static string NormalizeProviderId(string? id)
    {
        var v = (id ?? string.Empty).Trim().ToLowerInvariant();
        return v switch
        {
            "real-debrid" or "rd" => "realdebrid",
            "tb" => "torbox",
            "pm" => "premiumize",
            _ => v
        };
    }

    private static string BuildResolutionCacheKey(AddonStreamItem stream, int? season, int? episode, string? preferredProvider)
    {
        var id = ExtractNormalizedInfoHash(stream) ?? stream.ClientResolveMagnetUri?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(id)) return string.Empty;
        var svc = NormalizeProviderId(stream.ClientResolveService ?? preferredProvider);
        return $"{svc}|{id}|s{season ?? 0}e{episode ?? 0}|f{stream.ClientResolveFileIdx ?? stream.FileIdx ?? -1}";
    }

    private void PruneExpiredCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _resolvedCache)
        {
            if (now >= kv.Value.ExpiresAtUtc)
            {
                _resolvedCache.TryRemove(kv.Key, out _);
            }
        }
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
