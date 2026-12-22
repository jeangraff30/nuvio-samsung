using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Tracking;

public sealed record TraktDeviceCodeInfo
{
    public string DeviceCode { get; init; } = string.Empty;
    public string UserCode { get; init; } = string.Empty;
    public string VerificationUrl { get; init; } = "https://trakt.tv/activate";
    public int ExpiresInSeconds { get; init; } = 600;
    public int PollIntervalSeconds { get; init; } = 5;
}

public sealed record TraktPollResult
{
    public string Status { get; init; } = "pending"; // pending, approved, expired, denied, slow_down, failed
    public TraktAuthSession? Session { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record TrackingSyncSnapshot
{
    public List<WatchedItemEntry> WatchedItems { get; init; } = new();
    public List<LibraryItem> WatchlistItems { get; init; } = new();
}

/// <summary>
/// Cliente Trakt v2 convertido do Nuvio Android (TraktAuthService / TraktApi / TraktHistoryService):
/// - OAuth Device Code (/oauth/device/code, /oauth/device/token, /oauth/token, /oauth/revoke)
/// - Scrobble (/scrobble/start, /scrobble/pause, /scrobble/stop)
/// - Sync de assistidos (/sync/watched/*, /sync/history, /sync/history/remove)
/// - Sync de watchlist/biblioteca (/sync/watchlist, /sync/watchlist/remove)
/// </summary>
public sealed class TraktClient
{
    private const string BaseUrl = "https://api.trakt.tv";
    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public TraktClient(HttpClient httpClient, string clientId, string clientSecret)
    {
        _http = httpClient;
        _clientId = (clientId ?? string.Empty).Trim();
        _clientSecret = (clientSecret ?? string.Empty).Trim();
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_clientId);

    public async Task<TraktDeviceCodeInfo?> RequestDeviceCodeAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return null;

        var payload = JsonSerializer.Serialize(new { client_id = _clientId });
        using var req = CreateRequest(HttpMethod.Post, "/oauth/device/code", null, payload);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
        if (root is null) return null;

        var deviceCode = root["device_code"]?.GetValue<string>() ?? string.Empty;
        var userCode = root["user_code"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode)) return null;

        return new TraktDeviceCodeInfo
        {
            DeviceCode = deviceCode,
            UserCode = userCode,
            VerificationUrl = root["verification_url"]?.GetValue<string>() ?? "https://trakt.tv/activate",
            ExpiresInSeconds = root["expires_in"]?.GetValue<int>() ?? 600,
            PollIntervalSeconds = Math.Max(5, root["interval"]?.GetValue<int>() ?? 5)
        };
    }

    public async Task<TraktPollResult> PollDeviceTokenAsync(string deviceCode, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(deviceCode))
        {
            return new TraktPollResult { Status = "failed", ErrorMessage = "Credenciais Trakt ausentes." };
        }

        var bodyObj = new Dictionary<string, string>
        {
            ["code"] = deviceCode,
            ["client_id"] = _clientId
        };
        if (!string.IsNullOrWhiteSpace(_clientSecret))
        {
            bodyObj["client_secret"] = _clientSecret;
        }
        var payload = JsonSerializer.Serialize(bodyObj);

        using var req = CreateRequest(HttpMethod.Post, "/oauth/device/token", null, payload);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

        int status = (int)resp.StatusCode;
        if (status == 400) return new TraktPollResult { Status = "pending" };
        if (status == 404 || status == 410) return new TraktPollResult { Status = "expired" };
        if (status == 418) return new TraktPollResult { Status = "denied" };
        if (status == 429) return new TraktPollResult { Status = "slow_down" };
        if (!resp.IsSuccessStatusCode)
        {
            return new TraktPollResult { Status = "failed", ErrorMessage = $"HTTP {status}" };
        }

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var root = JsonNode.Parse(body)?.AsObject();
        var accessToken = root?["access_token"]?.GetValue<string>() ?? string.Empty;
        var refreshToken = root?["refresh_token"]?.GetValue<string>() ?? string.Empty;
        long createdAt = root?["created_at"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long expiresIn = root?["expires_in"]?.GetValue<long>() ?? 7776000;

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return new TraktPollResult { Status = "failed", ErrorMessage = "Token inválido." };
        }

        var username = await FetchUsernameAsync(accessToken, ct).ConfigureAwait(false) ?? "Trakt";
        return new TraktPollResult
        {
            Status = "approved",
            Session = new TraktAuthSession
            {
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                Username = username,
                ExpiresAtEpochSec = createdAt + expiresIn
            }
        };
    }

    public async Task<TraktAuthSession?> EnsureValidSessionAsync(TraktAuthSession? session, CancellationToken ct = default)
    {
        if (!IsConfigured || session is null || !session.IsAuthenticated) return null;

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (session.ExpiresAtEpochSec <= 0 || now + 120 < session.ExpiresAtEpochSec)
        {
            return session;
        }

        if (string.IsNullOrWhiteSpace(session.RefreshToken)) return session;

        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bodyObj = new Dictionary<string, string>
            {
                ["refresh_token"] = session.RefreshToken,
                ["client_id"] = _clientId,
                ["redirect_uri"] = "urn:ietf:wg:oauth:2.0:oob",
                ["grant_type"] = "refresh_token"
            };
            if (!string.IsNullOrWhiteSpace(_clientSecret))
            {
                bodyObj["client_secret"] = _clientSecret;
            }
            var payload = JsonSerializer.Serialize(bodyObj);

            using var req = CreateRequest(HttpMethod.Post, "/oauth/token", null, payload);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return session;

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            var newAccess = root?["access_token"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(newAccess)) return session;

            var newRefresh = root?["refresh_token"]?.GetValue<string>() ?? session.RefreshToken;
            long createdAt = root?["created_at"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expiresIn = root?["expires_in"]?.GetValue<long>() ?? 7776000;

            return session with
            {
                AccessToken = newAccess,
                RefreshToken = newRefresh,
                ExpiresAtEpochSec = createdAt + expiresIn
            };
        }
        catch
        {
            return session;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task RevokeAsync(TraktAuthSession? session, CancellationToken ct = default)
    {
        if (!IsConfigured || session is null || !session.IsAuthenticated) return;
        try
        {
            var bodyObj = new Dictionary<string, string>
            {
                ["token"] = session.AccessToken,
                ["client_id"] = _clientId
            };
            if (!string.IsNullOrWhiteSpace(_clientSecret))
            {
                bodyObj["client_secret"] = _clientSecret;
            }
            var payload = JsonSerializer.Serialize(bodyObj);
            using var req = CreateRequest(HttpMethod.Post, "/oauth/revoke", null, payload);
            using var _ = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch { /* ignore */ }
    }

    public async Task<bool> ScrobbleAsync(
        TraktAuthSession session,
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
        TraktAuthSession session,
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

        var body = BuildHistoryPayload(ids, contentType, season, episode, watched);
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
        TraktAuthSession session,
        bool add,
        string contentId,
        string contentType,
        CancellationToken ct = default)
    {
        if (!IsConfigured || !session.IsAuthenticated) return false;
        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase);
        var body = new JsonObject
        {
            [isSeries ? "shows" : "movies"] = new JsonArray
            {
                new JsonObject { ["ids"] = ids }
            }
        };

        var path = add ? "/sync/watchlist" : "/sync/watchlist/remove";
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

    public async Task<TrackingSyncSnapshot> PullSyncSnapshotAsync(TraktAuthSession session, CancellationToken ct = default)
    {
        var snapshot = new TrackingSyncSnapshot();
        if (!IsConfigured || !session.IsAuthenticated) return snapshot;

        var moviesTask = PullWatchedMoviesAsync(session.AccessToken, ct);
        var showsTask = PullWatchedShowsAsync(session.AccessToken, ct);
        var watchlistTask = PullWatchlistAsync(session.AccessToken, ct);

        await Task.WhenAll(moviesTask, showsTask, watchlistTask).ConfigureAwait(false);

        snapshot.WatchedItems.AddRange(moviesTask.Result);
        snapshot.WatchedItems.AddRange(showsTask.Result);
        snapshot.WatchlistItems.AddRange(watchlistTask.Result);
        return snapshot;
    }

    private async Task<string?> FetchUsernameAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Get, "/users/settings", accessToken, null);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            return root?["user"]?["username"]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<WatchedItemEntry>> PullWatchedMoviesAsync(string accessToken, CancellationToken ct)
    {
        var list = new List<WatchedItemEntry>();
        try
        {
            using var req = CreateRequest(HttpMethod.Get, "/sync/watched/movies", accessToken, null);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;

            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonArray;
            if (arr is null) return list;

            foreach (var node in arr.OfType<JsonObject>())
            {
                var movie = node["movie"]?.AsObject();
                var id = ExtractPrimaryId(movie?["ids"]?.AsObject());
                if (string.IsNullOrWhiteSpace(id)) continue;

                var title = movie?["title"]?.GetValue<string>() ?? id;
                long watchedAt = ParseIsoToMs(node["last_watched_at"]?.GetValue<string>());
                list.Add(new WatchedItemEntry
                {
                    ContentId = id,
                    ContentType = "movie",
                    Title = title,
                    WatchedAtMs = watchedAt
                });
            }
        }
        catch { /* ignore */ }
        return list;
    }

    private async Task<List<WatchedItemEntry>> PullWatchedShowsAsync(string accessToken, CancellationToken ct)
    {
        var list = new List<WatchedItemEntry>();
        try
        {
            using var req = CreateRequest(HttpMethod.Get, "/sync/watched/shows", accessToken, null);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;

            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonArray;
            if (arr is null) return list;

            foreach (var node in arr.OfType<JsonObject>())
            {
                var show = node["show"]?.AsObject();
                var id = ExtractPrimaryId(show?["ids"]?.AsObject());
                if (string.IsNullOrWhiteSpace(id)) continue;

                var showTitle = show?["title"]?.GetValue<string>() ?? id;
                var seasons = node["seasons"] as JsonArray;
                if (seasons is null) continue;

                foreach (var seasonObj in seasons.OfType<JsonObject>())
                {
                    int seasonNum = seasonObj["number"]?.GetValue<int>() ?? 0;
                    if (seasonNum <= 0) continue;
                    var eps = seasonObj["episodes"] as JsonArray;
                    if (eps is null) continue;

                    foreach (var epObj in eps.OfType<JsonObject>())
                    {
                        int epNum = epObj["number"]?.GetValue<int>() ?? 0;
                        if (epNum <= 0) continue;
                        long watchedAt = ParseIsoToMs(epObj["last_watched_at"]?.GetValue<string>());
                        list.Add(new WatchedItemEntry
                        {
                            ContentId = id,
                            ContentType = "series",
                            Title = $"{showTitle} — S{seasonNum:00}E{epNum:00}",
                            Season = seasonNum,
                            Episode = epNum,
                            WatchedAtMs = watchedAt
                        });
                    }
                }
            }
        }
        catch { /* ignore */ }
        return list;
    }

    private async Task<List<LibraryItem>> PullWatchlistAsync(string accessToken, CancellationToken ct)
    {
        var list = new List<LibraryItem>();
        try
        {
            using var req = CreateRequest(HttpMethod.Get, "/sync/watchlist", accessToken, null);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;

            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonArray;
            if (arr is null) return list;

            foreach (var node in arr.OfType<JsonObject>())
            {
                var type = node["type"]?.GetValue<string>() ?? string.Empty;
                bool isMovie = type.Equals("movie", StringComparison.OrdinalIgnoreCase);
                bool isShow = type.Equals("show", StringComparison.OrdinalIgnoreCase);
                if (!isMovie && !isShow) continue;

                var media = node[isMovie ? "movie" : "show"]?.AsObject();
                var id = ExtractPrimaryId(media?["ids"]?.AsObject());
                if (string.IsNullOrWhiteSpace(id)) continue;

                list.Add(new LibraryItem
                {
                    Id = id,
                    Type = isMovie ? "movie" : "series",
                    Name = media?["title"]?.GetValue<string>() ?? id,
                    AddedAtMs = ParseIsoToMs(node["listed_at"]?.GetValue<string>())
                });
            }
        }
        catch { /* ignore */ }
        return list;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, string? accessToken, string? jsonBody)
    {
        var req = new HttpRequestMessage(method, BaseUrl + path);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("trakt-api-version", "2");
        req.Headers.TryAddWithoutValidation("trakt-api-key", _clientId);
        req.Headers.TryAddWithoutValidation("User-Agent", "NuvioTV-Tizen/2.1");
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

    private static JsonObject BuildHistoryPayload(JsonObject ids, string contentType, int? season, int? episode, bool includeTimestamp)
    {
        string nowIso = DateTimeOffset.UtcNow.ToString("O");
        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase);
        if (isSeries && season is > 0 && episode is > 0)
        {
            var epObj = new JsonObject { ["number"] = episode.Value };
            if (includeTimestamp) epObj["watched_at"] = nowIso;
            return new JsonObject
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

        var mediaObj = new JsonObject { ["ids"] = ids };
        if (includeTimestamp) mediaObj["watched_at"] = nowIso;
        return new JsonObject
        {
            [isSeries ? "shows" : "movies"] = new JsonArray { mediaObj }
        };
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
        else if (int.TryParse(clean, out int numericTmdb))
        {
            ids["tmdb"] = numericTmdb;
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
