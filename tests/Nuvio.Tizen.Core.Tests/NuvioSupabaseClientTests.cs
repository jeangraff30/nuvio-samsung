using System.Net;
using System.Text;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Models;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class NuvioSupabaseClientTests
{
    private static readonly NuvioServerConfig TestServer = new()
    {
        BackendUrl = "https://mock.supabase.local",
        PublishableKey = "anon-public-key",
        TvLoginWebBaseUrl = "https://nuvio.tv/tv-login",
        DeviceLoginWebBaseUrl = "https://nuvio.tv/link"
    };

    [Fact]
    public async Task DiscoverCustomServerAsync_Validates_WellKnown_Nuvio_Document()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/.well-known/nuvio")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "service": "nuvio",
                      "self_hosted": true,
                      "backend_url": "https://my-nuvio.example.com/",
                      "publishable_key": "custom-anon-123"
                    }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new NuvioSupabaseClient(new HttpClient(handler));
        var cfg = await client.DiscoverCustomServerAsync("https://my-nuvio.example.com");

        Assert.True(cfg.IsCustom);
        Assert.Equal("https://my-nuvio.example.com", cfg.BackendUrl);
        Assert.Equal("custom-anon-123", cfg.PublishableKey);
        Assert.Equal("https://my-nuvio.example.com/link", cfg.DeviceLoginWebBaseUrl);

        var badHandler = new StubHttpMessageHandler((_, _) =>
            StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"service":"other","self_hosted":false}"""));
        using var badClient = new NuvioSupabaseClient(new HttpClient(badHandler));
        await Assert.ThrowsAsync<InvalidDataException>(() => badClient.DiscoverCustomServerAsync("https://other.example"));
    }

    [Fact]
    public async Task StartDeviceLoginAsync_Supports_V2_And_Falls_Back_To_Legacy()
    {
        var v2Handler = new StubHttpMessageHandler((req, _) =>
        {
            Assert.Equal("/rest/v1/rpc/start_device_login_session", req.RequestUri!.AbsolutePath);
            return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                [{
                  "device_code": "dev-secret-999",
                  "user_code": "ABCD-1234",
                  "verification_uri": "https://nuvio.tv/link",
                  "verification_uri_complete": "https://nuvio.tv/link?code=ABCD-1234",
                  "expires_at": "2030-01-01T00:00:00Z",
                  "poll_interval_seconds": 4
                }]
                """);
        });

        using var v2Client = new NuvioSupabaseClient(new HttpClient(v2Handler));
        var v2Session = await v2Client.StartDeviceLoginAsync(TestServer, "Samsung QN90D");
        Assert.False(v2Session.Legacy);
        Assert.Equal("dev-secret-999", v2Session.DeviceCode);
        Assert.Equal("ABCD-1234", v2Session.UserCode);
        Assert.Equal(4, v2Session.PollIntervalSeconds);

        var legacyHandler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("start_device_login_session", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(
                    HttpStatusCode.NotFound,
                    """{"message":"Could not find the function public.start_device_login_session in the schema cache"}""");
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                [{
                  "code": "LEG-7788",
                  "web_url": "https://nuvio.tv/tv-login?code=LEG-7788",
                  "expires_at": "2030-01-01T00:00:00Z",
                  "poll_interval_seconds": 3
                }]
                """);
        });

        using var legacyClient = new NuvioSupabaseClient(new HttpClient(legacyHandler));
        var legacySession = await legacyClient.StartDeviceLoginAsync(TestServer, "Samsung TV");
        Assert.True(legacySession.Legacy);
        Assert.Equal("LEG-7788", legacySession.DeviceCode);
        Assert.Equal("LEG-7788", legacySession.UserCode);
        Assert.Equal("https://nuvio.tv/tv-login?code=LEG-7788", legacySession.VerificationUriComplete);
    }

    [Fact]
    public async Task Poll_And_Exchange_Send_ApiKey_And_Extract_Jwt_Claims_Without_User_Object()
    {
        var jwt = BuildUnsignedJwt("""{"sub":"user-uuid-42","email":"tv@nuvio.tv"}""");

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/rest/v1/rpc/poll_tv_login_session")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """[{"status":"approved","poll_interval_seconds":5}]""");
            }
            if (req.RequestUri!.AbsolutePath == "/functions/v1/tv-logins-exchange")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, $$"""
                    {
                      "access_token": "{{jwt}}",
                      "refresh_token": "ref-abc",
                      "expires_in": 3600
                    }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new NuvioSupabaseClient(new HttpClient(handler));
        var (status, pollSec) = await client.PollTvLoginAsync(TestServer, "dev-code", "nonce-1");
        Assert.Equal("approved", status);
        Assert.Equal(5, pollSec);

        var session = await client.ExchangeTvLoginAsync(TestServer, "dev-code", "nonce-1");
        Assert.Equal(jwt, session.AccessToken);
        Assert.Equal("ref-abc", session.RefreshToken);
        Assert.Equal("user-uuid-42", session.UserId);
        Assert.Equal("tv@nuvio.tv", session.Email);

        Assert.All(handler.Requests, r => Assert.Equal("anon-public-key", r.Headers["apikey"]));
        Assert.All(handler.Requests, r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task SignInWithEmail_And_PullFullSync_Handle_Expired_Jwt_Refresh_And_Parse_All_Data()
    {
        int ownerCallCount = 0;
        var handler = new StubHttpMessageHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/auth/v1/token" && req.RequestUri.Query.Contains("grant_type=password", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "access_token": "old-jwt",
                      "refresh_token": "rt-1",
                      "expires_in": 3600,
                      "user": { "id": "usr-1", "email": "alice@nuvio.tv" }
                    }
                    """);
            }
            if (path == "/auth/v1/token" && req.RequestUri.Query.Contains("grant_type=refresh_token", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "access_token": "fresh-jwt",
                      "refresh_token": "rt-2",
                      "expires_in": 3600,
                      "user": { "id": "usr-1", "email": "alice@nuvio.tv" }
                    }
                    """);
            }
            if (path == "/rest/v1/rpc/get_sync_owner")
            {
                ownerCallCount++;
                if (ownerCallCount == 1)
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.Unauthorized, """{"message":"JWT expired"}""");
                }
                Assert.Equal("Bearer fresh-jwt", req.Headers.Authorization?.ToString());
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, "\"owner-999\"");
            }
            if (path == "/rest/v1/rpc/sync_pull_profiles")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [
                      {"profile_index": 1, "name": "Casa", "avatar_color_hex": "#38BDF8", "uses_primary_addons": false},
                      {"profile_index": 2, "name": "Kids", "avatar_color_hex": "#22C55E", "uses_primary_addons": true}
                    ]
                    """);
            }
            if (path == "/rest/v1/addons")
            {
                Assert.Contains("user_id=eq.owner-999", req.RequestUri.Query);
                Assert.Contains("profile_id=eq.1", req.RequestUri.Query);
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [
                      {"url": "https://torrentio.strem.fun/manifest.json", "name": "Torrentio RD", "sort_order": 0, "enabled": true},
                      {"url": "https://disabled.example/manifest.json", "name": "Disabled", "sort_order": 1, "enabled": false},
                      {"url": "https://v3-cinemeta.strem.io", "name": "Cinemeta", "sort_order": 2, "enabled": true}
                    ]
                    """);
            }
            if (path == "/rest/v1/rpc/sync_pull_provider_credentials")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [
                      {"provider": "debrid:torbox", "credential_json": {"api_key": "tb-secret"}},
                      {"provider": "debrid:realdebrid", "credential_json": {"api_key": "rd-secret"}},
                      {"provider": "debrid:premiumize", "credential_json": {"api_key": "pm-secret"}}
                    ]
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new NuvioSupabaseClient(new HttpClient(handler));
        var initialSession = await client.SignInWithEmailAsync(TestServer, "alice@nuvio.tv", "pass123");
        Assert.Equal("old-jwt", initialSession.AccessToken);

        var sync = await client.PullFullSyncAsync(TestServer, initialSession, requestedProfileId: 2);

        Assert.Equal("fresh-jwt", sync.Session.AccessToken);
        Assert.Equal("owner-999", sync.EffectiveOwnerId);
        Assert.Equal(2, sync.EffectiveProfileId);
        Assert.Equal(2, sync.Profiles.Count);
        Assert.Equal(new[] { "https://torrentio.strem.fun", "https://v3-cinemeta.strem.io" }, sync.AddonUrls);
        Assert.Equal("Torrentio RD", sync.AddonNames["https://torrentio.strem.fun"]);
        Assert.Equal("tb-secret", sync.DebridKeys.TorboxApiKey);
        Assert.Equal("rd-secret", sync.DebridKeys.RealDebridApiKey);
        Assert.Equal("pm-secret", sync.DebridKeys.PremiumizeApiKey);
    }

    [Fact]
    public async Task PullFullSync_And_Outbound_Progress_Library_Watched_Work()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/rest/v1/rpc/get_sync_owner") return StubHttpMessageHandler.Json(HttpStatusCode.OK, "\"usr-1\"");
            if (path == "/rest/v1/rpc/sync_pull_profiles") return StubHttpMessageHandler.Json(HttpStatusCode.OK, "[]");
            if (path == "/rest/v1/addons") return StubHttpMessageHandler.Json(HttpStatusCode.OK, "[]");
            if (path == "/rest/v1/rpc/sync_pull_provider_credentials") return StubHttpMessageHandler.Json(HttpStatusCode.OK, "[]");
            if (path == "/rest/v1/rpc/sync_pull_home_catalog_settings")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [{
                      "profile_id": 1,
                      "settings_json": {
                        "items": [
                          {"addon_id":"com.linvo.cinemeta","type":"series","catalog_id":"top","enabled":true,"order":0,"custom_title":"Top Séries"}
                        ]
                      }
                    }]
                    """);
            }
            if (path == "/rest/v1/rpc/sync_pull_watch_progress")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [{
                      "content_id": "tt0903747",
                      "content_type": "series",
                      "video_id": "tt0903747:1:2",
                      "season": 1,
                      "episode": 2,
                      "position": 500000,
                      "duration": 2900000,
                      "last_watched": 1700000000,
                      "progress_key": "tt0903747_s1e2"
                    }]
                    """);
            }
            if (path == "/rest/v1/rpc/sync_pull_library")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [{
                      "content_id": "tt0816692",
                      "content_type": "movie",
                      "name": "Interstellar",
                      "poster": "https://img/p.jpg",
                      "imdb_rating": 8.7,
                      "genres": ["Sci-Fi"],
                      "added_at": 1700000500
                    }]
                    """);
            }
            if (path == "/rest/v1/rpc/sync_pull_watched_items")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [{
                      "content_id": "tt0816692",
                      "content_type": "movie",
                      "title": "Interstellar",
                      "watched_at": 1700000900
                    }]
                    """);
            }
            if (path == "/rest/v1/rpc/sync_pull_collections")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    [{
                      "collections_json": [
                        {
                          "id": "col-marvel",
                          "title": "Marvel Multiverso",
                          "backdropImageUrl": "https://img/col-bg.jpg",
                          "items": [
                            { "id": "tt4154796", "type": "movie", "name": "Vingadores: Ultimato", "poster": "https://img/eg.jpg", "releaseInfo": "2019" }
                          ]
                        }
                      ]
                    }]
                    """);
            }
            if (path.StartsWith("/rest/v1/rpc/sync_push_", StringComparison.Ordinal) ||
                path.StartsWith("/rest/v1/rpc/sync_delete_", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, "null");
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new NuvioSupabaseClient(new HttpClient(handler));
        var session = new NuvioAuthSession { AccessToken = "jwt-ok", RefreshToken = "rt-ok", UserId = "usr-1", Email = "u@nuvio.tv" };

        var sync = await client.PullFullSyncAsync(TestServer, session, 1);
        Assert.Single(sync.HomeCatalogOrder);
        Assert.Equal("Top Séries", sync.HomeCatalogOrder[0].CustomTitle);
        Assert.Single(sync.WatchProgress);
        Assert.Equal(500000, sync.WatchProgress[0].PositionMs);
        Assert.Single(sync.LibraryItems);
        Assert.Equal("8.7", sync.LibraryItems[0].ImdbRating);
        Assert.Single(sync.WatchedItems);
        Assert.Single(sync.Collections);
        Assert.Equal("Marvel Multiverso", sync.Collections[0].Title);
        Assert.Single(sync.Collections[0].Items);
        Assert.Equal("tt4154796", sync.Collections[0].Items[0].Id);

        await client.PushWatchProgressAsync(TestServer, session, 1, sync.WatchProgress[0]);
        await client.DeleteWatchProgressAsync(TestServer, session, 1, "tt0903747_s1e2");
        await client.PushWatchedItemAsync(TestServer, session, 1, sync.WatchedItems[0]);
        await client.PushLibraryItemAsync(TestServer, session, 1, sync.LibraryItems[0]);
        await client.DeleteLibraryItemAsync(TestServer, session, 1, "tt0816692", "movie");

        Assert.Contains(handler.Requests, r => r.Url.EndsWith("/sync_push_watch_progress", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, r => r.Url.EndsWith("/sync_delete_watch_progress", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, r => r.Url.EndsWith("/sync_push_watched_items", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, r => r.Url.EndsWith("/sync_push_library_items", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, r => r.Url.EndsWith("/sync_delete_library_items", StringComparison.Ordinal));
    }

    private static string BuildUnsignedJwt(string payloadJson)
    {
        static string B64Url(string text) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(text))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

        return $"{B64Url("""{"alg":"none","typ":"JWT"}""")}.{B64Url(payloadJson)}.sig";
    }
}
