using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Tracking;

public sealed record SimklPinInfo
{
    public string UserCode { get; init; } = string.Empty;
    public string DeviceCode { get; init; } = string.Empty;
    public string VerificationUrl { get; init; } = "https://simkl.com/pin";
    public string? VerificationUriComplete { get; init; }
    public int ExpiresInSeconds { get; init; } = 900;
    public int PollIntervalSeconds { get; init; } = 5;
    public bool IsOAuth2DeviceFlow => !string.IsNullOrWhiteSpace(DeviceCode);
}

public sealed record SimklPollResult
{
    public string Status { get; init; } = "pending"; // pending, slow_down, approved, expired, denied, failed
    public SimklAuthSession? Session { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Cliente Simkl compatível com o Nuvio Android e com apps Simkl OAuth 2.0:
/// - OAuth 2.0 Device Flow (POST /oauth2/device + POST /oauth2/token) com fallback automático para PIN legado (/oauth/pin)
/// - Scrobble (/scrobble/start, /scrobble/pause, /scrobble/stop)
/// - Sync de assistidos e biblioteca (/sync/all-items, /sync/history, /sync/history/remove, /sync/add-to-list)
/// </summary>
public sealed class SimklClient
{
    private const string BaseUrl = "https://api.simkl.com";
    private const string DeviceCodeGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly string _clientSecret;

    public SimklClient(HttpClient httpClient, string clientId, string? clientSecret = null)
    {
        _http = httpClient;
        _clientId = (clientId ?? string.Empty).Trim();
        _clientSecret = (clientSecret ?? string.Empty).Trim();
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_clientId);

    public async Task<SimklPinInfo?> StartPinAuthAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            NuvioDiagnosticsLog.Write("SYNC", "Simkl StartPinAuth abortado: NuvioSimklClientId vazio.");
            return null;
        }

        // 1. Tenta o fluxo OAuth 2.0 Device Flow (padrão atual de apps Simkl: POST /oauth2/device)
        var oauth2Pin = await TryStartOAuth2DeviceFlowAsync(ct).ConfigureAwait(false);
        if (oauth2Pin is not null)
        {
            return oauth2Pin;
        }

        // 2. Fallback para o fluxo legado GET /oauth/pin (usado por apps Simkl PIN antigos como o Nuvio Android legado)
        return await TryStartLegacyPinFlowAsync(ct).ConfigureAwait(false);
    }

    private async Task<SimklPinInfo?> TryStartOAuth2DeviceFlowAsync(CancellationToken ct)
    {
        try
        {
            var payload = new JsonObject { ["client_id"] = _clientId };
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/oauth2/device");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("User-Agent", "NuvioTV/2.1");
            req.Headers.TryAddWithoutValidation("simkl-api-key", _clientId);
            req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                NuvioDiagnosticsLog.Write("SYNC", $"Simkl POST /oauth2/device retornou HTTP {(int)resp.StatusCode} (tentando /oauth/pin): {TruncateForLog(body)}");
                return null;
            }

            var root = JsonNode.Parse(body)?.AsObject();
            var deviceCode = root?["device_code"]?.GetValue<string>()?.Trim() ?? string.Empty;
            var userCode = root?["user_code"]?.GetValue<string>()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode))
            {
                NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth2/device resposta incompleta: {TruncateForLog(body)}");
                return null;
            }

            var verifyUrl = root?["verification_uri"]?.GetValue<string>()?.Trim()
                ?? root?["verification_url"]?.GetValue<string>()?.Trim()
                ?? "https://simkl.com/pin";
            var verifyComplete = root?["verification_uri_complete"]?.GetValue<string>()?.Trim();
            int expiresIn = root?["expires_in"]?.GetValue<int>() ?? 900;
            int interval = Math.Max(5, root?["interval"]?.GetValue<int>() ?? 5);

            NuvioDiagnosticsLog.Write("SYNC", $"Simkl OAuth2 Device gerado: code={userCode}, url={verifyUrl}");
            return new SimklPinInfo
            {
                UserCode = userCode,
                DeviceCode = deviceCode,
                VerificationUrl = verifyUrl,
                VerificationUriComplete = string.IsNullOrWhiteSpace(verifyComplete) ? null : verifyComplete,
                ExpiresInSeconds = expiresIn > 0 ? expiresIn : 900,
                PollIntervalSeconds = interval
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth2/device exceção ({ex.GetType().Name}): {ex.Message}");
            return null;
        }
    }

    private async Task<SimklPinInfo?> TryStartLegacyPinFlowAsync(CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, "/oauth/pin", null, null);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth/pin falhou HTTP {(int)resp.StatusCode}: {TruncateForLog(body)}");
            return null;
        }

        var root = JsonNode.Parse(body)?.AsObject();
        if (root is null)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth/pin JSON inválido: {TruncateForLog(body)}");
            return null;
        }

        var result = root["result"]?.GetValue<string>();
        var userCode = root["user_code"]?.GetValue<string>() ?? string.Empty;
        if (!string.Equals(result, "OK", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(userCode))
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth/pin recusado (result={result}): {TruncateForLog(body)}");
            return null;
        }

        var verifyUrl = root["verification_uri"]?.GetValue<string>()
            ?? root["verification_url"]?.GetValue<string>()
            ?? "https://simkl.com/pin";
        NuvioDiagnosticsLog.Write("SYNC", $"Simkl PIN legado gerado: code={userCode}, url={verifyUrl}");

        return new SimklPinInfo
        {
            UserCode = userCode,
            VerificationUrl = verifyUrl,
            ExpiresInSeconds = root["expires_in"]?.GetValue<int>() ?? 900,
            PollIntervalSeconds = Math.Max(5, root["interval"]?.GetValue<int>() ?? 5)
        };
    }

    public Task<SimklPollResult> PollPinAsync(SimklPinInfo pinInfo, CancellationToken ct = default)
    {
        if (pinInfo is null)
        {
            return Task.FromResult(new SimklPollResult { Status = "failed", ErrorMessage = "Sessão PIN inválida." });
        }
        return pinInfo.IsOAuth2DeviceFlow
            ? PollOAuth2DeviceTokenAsync(pinInfo.DeviceCode, ct)
            : PollPinAsync(pinInfo.UserCode, ct);
    }

    private async Task<SimklPollResult> PollOAuth2DeviceTokenAsync(string deviceCode, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(deviceCode))
        {
            return new SimklPollResult { Status = "failed", ErrorMessage = "SIMKL_CLIENT_ID não configurado." };
        }

        var payload = new JsonObject
        {
            ["client_id"] = _clientId,
            ["device_code"] = deviceCode,
            ["grant_type"] = DeviceCodeGrantType
        };
        if (!string.IsNullOrWhiteSpace(_clientSecret))
        {
            payload["client_secret"] = _clientSecret;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/oauth2/token");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("User-Agent", "NuvioTV/2.1");
        req.Headers.TryAddWithoutValidation("simkl-api-key", _clientId);
        req.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonObject? root = null;
        try { root = JsonNode.Parse(body)?.AsObject(); } catch { }

        var err = root?["error"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? string.Empty;
        if (err == "authorization_pending")
        {
            return new SimklPollResult { Status = "pending" };
        }
        if (err == "slow_down")
        {
            return new SimklPollResult { Status = "slow_down" };
        }
        if (err == "expired_token")
        {
            return new SimklPollResult { Status = "expired", ErrorMessage = "Código expirado." };
        }
        if (err == "access_denied")
        {
            return new SimklPollResult { Status = "denied", ErrorMessage = "Acesso negado pelo usuário." };
        }

        if (!resp.IsSuccessStatusCode)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth2/token falhou HTTP {(int)resp.StatusCode}: {TruncateForLog(body)}");
            var desc = root?["error_description"]?.GetValue<string>() ?? root?["message"]?.GetValue<string>();
            return new SimklPollResult { Status = "failed", ErrorMessage = string.IsNullOrWhiteSpace(desc) ? $"HTTP {(int)resp.StatusCode}" : desc };
        }

        var token = root?["access_token"]?.GetValue<string>()?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(token))
        {
            var (username, accountId, accountType) = await FetchUserSettingsAsync(token, ct).ConfigureAwait(false);
            return new SimklPollResult
            {
                Status = "approved",
                Session = new SimklAuthSession
                {
                    AccessToken = token,
                    Username = string.IsNullOrWhiteSpace(username) ? "Simkl" : username!,
                    AccountId = accountId,
                    AccountType = accountType ?? string.Empty
                }
            };
        }

        NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth2/token resposta inesperada: {TruncateForLog(body)}");
        return new SimklPollResult { Status = "failed", ErrorMessage = "Resposta inválida do Simkl." };
    }

    public async Task<SimklPollResult> PollPinAsync(string userCode, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(userCode))
        {
            return new SimklPollResult { Status = "failed", ErrorMessage = "SIMKL_CLIENT_ID não configurado." };
        }

        using var req = CreateRequest(HttpMethod.Get, $"/oauth/pin/{Uri.EscapeDataString(userCode)}", null, null);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonObject? root = null;
        try { root = JsonNode.Parse(body)?.AsObject(); } catch { }

        var result = root?["result"]?.GetValue<string>() ?? string.Empty;
        if (string.Equals(result, "KO", StringComparison.OrdinalIgnoreCase))
        {
            return new SimklPollResult { Status = "pending" };
        }

        if (!resp.IsSuccessStatusCode)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth/pin/{userCode} falhou HTTP {(int)resp.StatusCode}: {TruncateForLog(body)}");
            return new SimklPollResult { Status = "failed", ErrorMessage = $"HTTP {(int)resp.StatusCode}" };
        }

        if (root is null)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth/pin/{userCode} JSON inválido: {TruncateForLog(body)}");
            return new SimklPollResult { Status = "failed", ErrorMessage = "Resposta inválida." };
        }

        var token = root["access_token"]?.GetValue<string>() ?? string.Empty;
        if (string.Equals(result, "OK", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(token))
        {
            var (username, accountId, accountType) = await FetchUserSettingsAsync(token, ct).ConfigureAwait(false);
            return new SimklPollResult
            {
                Status = "approved",
                Session = new SimklAuthSession
                {
                    AccessToken = token,
                    Username = string.IsNullOrWhiteSpace(username) ? "Simkl" : username!,
                    AccountId = accountId,
                    AccountType = accountType ?? string.Empty
                }
            };
        }

        NuvioDiagnosticsLog.Write("SYNC", $"Simkl /oauth/pin/{userCode} resposta inesperada: {TruncateForLog(body)}");
        return new SimklPollResult { Status = "failed", ErrorMessage = string.IsNullOrWhiteSpace(result) ? "Resposta inválida" : result };
    }

    private static string TruncateForLog(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "(vazio)" : (text.Length <= 220 ? text : text[..220] + "...");

    public async Task<bool> ScrobbleAsync(
        SimklAuthSession session,
        string action, // "start", "pause", "stop"
        string contentId,
        string contentType,
        int? season,
        int? episode,
        double progressPercent,
        CancellationToken ct = default)
    {
        if (!IsConfigured || !session.IsAuthenticated) return false;
        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        double clamped = Math.Clamp(Math.Round(progressPercent, 1), 0.0, 100.0);
        var body = new JsonObject
        {
            ["progress"] = clamped
        };

        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase) && season is > 0 && episode is > 0;
        if (isSeries)
        {
            body["show"] = new JsonObject { ["ids"] = ids };
            body["episode"] = new JsonObject
            {
                ["season"] = season!.Value,
                ["number"] = episode!.Value
            };
        }
        else
        {
            body["movie"] = new JsonObject { ["ids"] = ids };
        }

        try
        {
            using var req = CreateRequest(HttpMethod.Post, $"/scrobble/{action}", session.AccessToken, body.ToJsonString());
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.Conflict;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> SetWatchedAsync(
        SimklAuthSession session,
        bool watched,
        string contentId,
        string contentType,
        int? season,
        int? episode,
        CancellationToken ct = default)
    {
        if (!IsConfigured || !session.IsAuthenticated) return false;
        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        string nowIso = DateTimeOffset.UtcNow.ToString("O");
        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase);

        JsonObject body;
        if (isSeries && season is > 0 && episode is > 0)
        {
            var epObj = new JsonObject { ["number"] = episode.Value };
            if (watched) epObj["watched_at"] = nowIso;
            body = new JsonObject
            {
                ["shows"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ids"] = ids,
                        ["seasons"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["number"] = season.Value,
                                ["episodes"] = new JsonArray { epObj }
                            }
                        }
                    }
                }
            };
        }
        else
        {
            var mediaObj = new JsonObject { ["ids"] = ids };
            if (watched) mediaObj["watched_at"] = nowIso;
            body = new JsonObject
            {
                [isSeries ? "shows" : "movies"] = new JsonArray { mediaObj }
            };
        }

        var path = watched ? "/sync/history" : "/sync/history/remove";
        try
        {
            using var req = CreateRequest(HttpMethod.Post, path, session.AccessToken, body.ToJsonString());
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> SetWatchlistAsync(
        SimklAuthSession session,
        bool add,
        string contentId,
        string contentType,
        CancellationToken ct = default)
    {
        if (!IsConfigured || !session.IsAuthenticated) return false;
        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase);
        var itemObj = new JsonObject { ["ids"] = ids };
        if (add) itemObj["to"] = "plantowatch";

        var body = new JsonObject
        {
            [isSeries ? "shows" : "movies"] = new JsonArray { itemObj }
        };

        var path = add ? "/sync/add-to-list" : "/sync/history/remove";
        try
        {
            using var req = CreateRequest(HttpMethod.Post, path, session.AccessToken, body.ToJsonString());
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<TrackingSyncSnapshot> PullSyncSnapshotAsync(SimklAuthSession session, CancellationToken ct = default)
    {
        var snapshot = new TrackingSyncSnapshot();
        if (!IsConfigured || !session.IsAuthenticated) return snapshot;

        try
        {
            using var req = CreateRequest(HttpMethod.Get, "/sync/all-items", session.AccessToken, null, "extended=full_anime_seasons&episode_watched_at=yes&include_all_episodes=yes");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return snapshot;

            var parsed = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (parsed is not JsonObject root) return snapshot;

            if (root["movies"] is JsonArray movies)
            {
                foreach (var entry in movies.OfType<JsonObject>())
                {
                    var status = entry["status"]?.GetValue<string>() ?? string.Empty;
                    var movie = entry["movie"]?.AsObject();
                    var id = ExtractPrimaryId(movie?["ids"]?.AsObject());
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var title = movie?["title"]?.GetValue<string>() ?? id;
                    long ts = ParseIsoToMs(entry["last_watched_at"]?.GetValue<string>() ?? entry["added_to_watchlist_at"]?.GetValue<string>());

                    if (status.Equals("completed", StringComparison.OrdinalIgnoreCase))
                    {
                        snapshot.WatchedItems.Add(new WatchedItemEntry
                        {
                            ContentId = id,
                            ContentType = "movie",
                            Title = title,
                            WatchedAtMs = ts
                        });
                    }
                    else if (status.Equals("plantowatch", StringComparison.OrdinalIgnoreCase))
                    {
                        snapshot.WatchlistItems.Add(new LibraryItem
                        {
                            Id = id,
                            Type = "movie",
                            Name = title,
                            AddedAtMs = ts
                        });
                    }
                }
            }

            foreach (var key in new[] { "shows", "anime" })
            {
                if (root[key] is not JsonArray shows) continue;
                foreach (var entry in shows.OfType<JsonObject>())
                {
                    var status = entry["status"]?.GetValue<string>() ?? string.Empty;
                    var show = entry["show"]?.AsObject();
                    var id = ExtractPrimaryId(show?["ids"]?.AsObject());
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var title = show?["title"]?.GetValue<string>() ?? id;
                    long ts = ParseIsoToMs(entry["last_watched_at"]?.GetValue<string>() ?? entry["added_to_watchlist_at"]?.GetValue<string>());

                    if (status.Equals("plantowatch", StringComparison.OrdinalIgnoreCase))
                    {
                        snapshot.WatchlistItems.Add(new LibraryItem
                        {
                            Id = id,
                            Type = "series",
                            Name = title,
                            AddedAtMs = ts
                        });
                    }

                    if (entry["seasons"] is JsonArray seasons)
                    {
                        foreach (var sObj in seasons.OfType<JsonObject>())
                        {
                            int seasonNum = sObj["number"]?.GetValue<int>() ?? 0;
                            if (seasonNum <= 0) continue;
                            if (sObj["episodes"] is not JsonArray eps) continue;
                            foreach (var epObj in eps.OfType<JsonObject>())
                            {
                                int epNum = epObj["number"]?.GetValue<int>() ?? 0;
                                if (epNum <= 0) continue;
                                snapshot.WatchedItems.Add(new WatchedItemEntry
                                {
                                    ContentId = id,
                                    ContentType = "series",
                                    Title = $"{title} — S{seasonNum:00}E{epNum:00}",
                                    Season = seasonNum,
                                    Episode = epNum,
                                    WatchedAtMs = ts
                                });
                            }
                        }
                    }
                }
            }
        }
        catch { /* ignore */ }

        // Em paridade com SimklSyncRemote.fetchPlayback() do Android: puxa posições em andamento (/sync/playback)
        try
        {
            using var pbReq = CreateRequest(HttpMethod.Get, "/sync/playback", session.AccessToken, null);
            using var pbResp = await _http.SendAsync(pbReq, ct).ConfigureAwait(false);
            if (pbResp.IsSuccessStatusCode)
            {
                var pbArr = JsonNode.Parse(await pbResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonArray;
                if (pbArr is not null)
                {
                    foreach (var node in pbArr.OfType<JsonObject>())
                    {
                        double progress = node["progress"]?.GetValue<double?>() ?? 0.0;
                        if (progress < 1.0 || progress >= 95.0) continue;

                        long pausedAt = ParseIsoToMs(node["paused_at"]?.GetValue<string>());
                        var type = node["type"]?.GetValue<string>() ?? string.Empty;

                        if (type.Equals("episode", StringComparison.OrdinalIgnoreCase) &&
                            node["episode"] is JsonObject ep &&
                            (node["show"] as JsonObject ?? node["anime"] as JsonObject) is { } showObj)
                        {
                            var id = ExtractPrimaryId(showObj["ids"] as JsonObject);
                            int sNum = ep["season"]?.GetValue<int?>() ?? 1;
                            int eNum = ep["episode"]?.GetValue<int?>() ?? ep["number"]?.GetValue<int?>() ?? 0;
                            if (string.IsNullOrWhiteSpace(id) || sNum <= 0 || eNum <= 0) continue;

                            long estDurMs = 45L * 60_000L;
                            long posMs = (long)Math.Round(estDurMs * (progress / 100.0));
                            snapshot.PlaybackProgress.Add(new WatchProgressEntry
                            {
                                ProgressKey = WatchProgressEntry.BuildProgressKey(id, sNum, eNum),
                                ContentId = id,
                                ContentType = "series",
                                VideoId = $"{id}:{sNum}:{eNum}",
                                Name = showObj["title"]?.GetValue<string>() ?? id,
                                Season = sNum,
                                Episode = eNum,
                                EpisodeTitle = ep["title"]?.GetValue<string>(),
                                PositionMs = posMs,
                                DurationMs = estDurMs,
                                LastWatchedMs = pausedAt
                            });
                        }
                        else if (node["movie"] is JsonObject movieObj)
                        {
                            var id = ExtractPrimaryId(movieObj["ids"] as JsonObject);
                            if (string.IsNullOrWhiteSpace(id)) continue;

                            long estDurMs = 110L * 60_000L;
                            long posMs = (long)Math.Round(estDurMs * (progress / 100.0));
                            snapshot.PlaybackProgress.Add(new WatchProgressEntry
                            {
                                ProgressKey = WatchProgressEntry.BuildProgressKey(id, null, null),
                                ContentId = id,
                                ContentType = "movie",
                                VideoId = id,
                                Name = movieObj["title"]?.GetValue<string>() ?? id,
                                PositionMs = posMs,
                                DurationMs = estDurMs,
                                LastWatchedMs = pausedAt
                            });
                        }
                    }
                }
            }
        }
        catch { /* ignore */ }

        return snapshot;
    }

    private async Task<(string? Username, long? AccountId, string? AccountType)> FetchUserSettingsAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/users/settings", accessToken, "{}");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, null, null);
            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            var user = root?["user"]?["name"]?.GetValue<string>();
            var acctId = root?["account"]?["id"]?.GetValue<long?>();
            var acctType = root?["account"]?["type"]?.GetValue<string>();
            return (user, acctId, acctType);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, string? accessToken, string? jsonBody, string? extraQuery = null)
    {
        var qs = $"client_id={Uri.EscapeDataString(_clientId)}&app-name=nuvio&app-version=2.1";
        if (!string.IsNullOrWhiteSpace(extraQuery)) qs += "&" + extraQuery;
        var sep = path.Contains('?') ? "&" : "?";
        var req = new HttpRequestMessage(method, BaseUrl + path + sep + qs);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("User-Agent", "NuvioTV/2.1");
        req.Headers.TryAddWithoutValidation("simkl-api-key", _clientId);
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        return req;
    }

    private static JsonObject BuildIdsObject(string rawId)
    {
        var ids = new JsonObject();
        if (string.IsNullOrWhiteSpace(rawId)) return ids;

        var clean = rawId.Trim().Split(':')[0];
        if (clean.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            ids["imdb"] = clean;
        }
        else if (rawId.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(rawId[5..].Split(':')[0], out int tmdbId))
        {
            ids["tmdb"] = tmdbId;
        }
        else if (rawId.StartsWith("mal:", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(rawId[4..].Split(':')[0], out int malId))
        {
            ids["mal"] = malId;
        }
        else if (rawId.StartsWith("anilist:", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(rawId[8..].Split(':')[0], out int aniId))
        {
            ids["anilist"] = aniId;
        }
        return ids;
    }

    private static string? ExtractPrimaryId(JsonObject? ids)
    {
        if (ids is null) return null;
        var imdb = ids["imdb"]?.ToString()?.Trim();
        if (!string.IsNullOrWhiteSpace(imdb)) return imdb;
        var tmdbRaw = ids["tmdb"]?.ToString()?.Trim();
        if (!string.IsNullOrWhiteSpace(tmdbRaw) && long.TryParse(tmdbRaw, out long tmdbVal) && tmdbVal > 0)
        {
            return $"tmdb:{tmdbVal}";
        }
        return null;
    }

    private static long ParseIsoToMs(string? iso)
    {
        if (!string.IsNullOrWhiteSpace(iso) && DateTimeOffset.TryParse(iso, out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
