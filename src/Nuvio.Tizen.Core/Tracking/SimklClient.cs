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
    public string VerificationUrl { get; init; } = "https://simkl.com/pin";
    public int ExpiresInSeconds { get; init; } = 900;
    public int PollIntervalSeconds { get; init; } = 5;
}

public sealed record SimklPollResult
{
    public string Status { get; init; } = "pending"; // pending, approved, expired, failed
    public SimklAuthSession? Session { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Cliente Simkl convertido do Nuvio Android (SimklAuthRepository / SimklApiClient / SimklMutationBodies):
/// - OAuth PIN (/oauth/pin, /oauth/pin/{user_code}, /users/settings)
/// - Scrobble (/scrobble/start, /scrobble/pause, /scrobble/stop)
/// - Sync de assistidos (/sync/all-items/*/completed, /sync/history, /sync/history/remove)
/// - Sync de biblioteca/plantowatch (/sync/all-items/*/plantowatch, /sync/add-to-list)
/// </summary>
public sealed class SimklClient
{
    private const string BaseUrl = "https://api.simkl.com";
    private readonly HttpClient _http;
    private readonly string _clientId;

    public SimklClient(HttpClient httpClient, string clientId)
    {
        _http = httpClient;
        _clientId = (clientId ?? string.Empty).Trim();
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_clientId);

    public async Task<SimklPinInfo?> StartPinAuthAsync(CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            NuvioDiagnosticsLog.Write("SYNC", "Simkl StartPinAuth abortado: NuvioSimklClientId vazio.");
            return null;
        }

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
        NuvioDiagnosticsLog.Write("SYNC", $"Simkl PIN gerado: code={userCode}, url={verifyUrl}");

        return new SimklPinInfo
        {
            UserCode = userCode,
            VerificationUrl = verifyUrl,
            ExpiresInSeconds = root["expires_in"]?.GetValue<int>() ?? 900,
            PollIntervalSeconds = Math.Max(5, root["interval"]?.GetValue<int>() ?? 5)
        };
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
            using var req = CreateRequest(HttpMethod.Get, "/sync/all-items/", session.AccessToken, null, "extended=full");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return snapshot;

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            if (root is null) return snapshot;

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
        var imdb = ids["imdb"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(imdb)) return imdb;
        var tmdb = ids["tmdb"]?.GetValue<long?>();
        if (tmdb is > 0) return $"tmdb:{tmdb.Value}";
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
