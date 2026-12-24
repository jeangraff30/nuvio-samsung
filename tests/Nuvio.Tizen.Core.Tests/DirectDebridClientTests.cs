using System.Net;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class DirectDebridClientTests
{
    [Fact]
    public async Task Returns_DirectHttp_Immediately_And_Errors_Without_Keys()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("Should not call HTTP"));
        using var client = new DirectDebridClient(new HttpClient(handler));

        var direct = await client.ResolveStreamAsync(
            new AddonStreamItem { Url = "https://cdn.example/video.mkv", Filename = "video.mkv" },
            new DebridKeys());

        Assert.True(direct.Success);
        Assert.Equal("Direct", direct.ProviderUsed);
        Assert.Equal("https://cdn.example/video.mkv", direct.Url);

        var missingKey = await client.ResolveStreamAsync(
            new AddonStreamItem { InfoHash = "deadbeef", ClientResolveService = "torbox" },
            new DebridKeys());

        Assert.False(missingKey.Success);
        Assert.Contains("Nenhuma chave Debrid", missingKey.ErrorMessage);
    }

    [Fact]
    public async Task Resolves_TorBox_With_Season_Episode_Matching()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/api/torrents/createtorrent")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"data":{"torrent_id":555}}""");
            }
            if (path == "/v1/api/torrents/mylist")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "data": {
                        "files": [
                          { "id": 10, "short_name": "readme.txt", "size": 1024 },
                          { "id": 11, "short_name": "Show.S02E01.1080p.mkv", "size": 2000000000 },
                          { "id": 12, "short_name": "Show.S02E05.1080p.mkv", "size": 2100000000 }
                        ]
                      }
                    }
                    """);
            }
            if (path == "/v1/api/torrents/requestdl")
            {
                Assert.Contains("file_id=12", req.RequestUri.Query);
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"data":"https://tb-cdn.example/s02e05.mkv"}""");
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new DirectDebridClient(
            new HttpClient(handler),
            torboxBaseUrl: "https://tb.mock");

        var outcome = await client.ResolveStreamAsync(
            new AddonStreamItem { ClientResolveService = "torbox", InfoHash = "abc123" },
            new DebridKeys { TorboxApiKey = "tb-token" },
            season: 2,
            episode: 5);

        Assert.True(outcome.Success);
        Assert.Equal("TorBox", outcome.ProviderUsed);
        Assert.Equal("https://tb-cdn.example/s02e05.mkv", outcome.Url);
        Assert.Equal("Show.S02E05.1080p.mkv", outcome.Filename);
    }

    [Fact]
    public async Task Resolves_RealDebrid_Flow()
    {
        int infoCalls = 0;
        var handler = new StubHttpMessageHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/torrents/addMagnet")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"id":"RD123"}""");
            }
            if (path == "/torrents/info/RD123")
            {
                infoCalls++;
                return infoCalls == 1
                    ? StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "files": [
                            { "id": 1, "path": "/sample.mp4", "bytes": 5000000 },
                            { "id": 2, "path": "/Movie.2024.2160p.mkv", "bytes": 15000000000 }
                          ]
                        }
                        """)
                    : StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "status": "downloaded",
                          "links": ["https://real-debrid.com/d/LINK1"]
                        }
                        """);
            }
            if (path == "/torrents/selectFiles/RD123")
            {
                Assert.Contains("files=2", body);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (path == "/unrestrict/link")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "download": "https://rd-cdn.example/Movie.2024.2160p.mkv",
                      "filename": "Movie.2024.2160p.mkv"
                    }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new DirectDebridClient(
            new HttpClient(handler),
            realDebridBaseUrl: "https://rd.mock");

        var outcome = await client.ResolveStreamAsync(
            new AddonStreamItem { ClientResolveService = "realdebrid", InfoHash = "hash999" },
            new DebridKeys { RealDebridApiKey = "rd-token" });

        Assert.True(outcome.Success);
        Assert.Equal("Real-Debrid", outcome.ProviderUsed);
        Assert.Equal("https://rd-cdn.example/Movie.2024.2160p.mkv", outcome.Url);
    }

    [Fact]
    public async Task Resolves_Premiumize_DirectDl()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/transfer/directdl")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "status": "success",
                      "content": [
                        { "path": "/Pack/S01E01.mkv", "size": 1000, "link": "https://pm.cdn/e1.mkv" },
                        { "path": "/Pack/S01E03.mkv", "size": 1000, "link": "https://pm.cdn/e3.mkv" }
                      ]
                    }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new DirectDebridClient(
            new HttpClient(handler),
            premiumizeBaseUrl: "https://pm.mock");

        var outcome = await client.ResolveStreamAsync(
            new AddonStreamItem { ClientResolveService = "premiumize", InfoHash = "pmhash" },
            new DebridKeys { PremiumizeApiKey = "pm-token" },
            season: 1,
            episode: 3);

        Assert.True(outcome.Success);
        Assert.Equal("Premiumize", outcome.ProviderUsed);
        Assert.Equal("https://pm.cdn/e3.mkv", outcome.Url);
    }

    [Fact]
    public async Task TorBox_DeviceAuth_Start_And_Poll_Succeeds()
    {
        int pollCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/api/user/auth/device/start")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "success": true,
                      "data": {
                        "device_code": "dev-tb-1",
                        "code": "TB-9988",
                        "verification_url": "https://torbox.app/device?code=TB-9988",
                        "friendly_verification_url": "torbox.app/device",
                        "interval": 5
                      }
                    }
                    """);
            }
            if (path == "/v1/api/user/auth/device/token")
            {
                pollCalls++;
                return pollCalls == 1
                    ? StubHttpMessageHandler.Json(HttpStatusCode.Conflict, """{"success":false,"detail":"Code has not been used yet"}""")
                    : StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"success":true,"data":{"access_token":"tb-key-xyz"}}""");
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new DirectDebridClient(new HttpClient(handler), torboxBaseUrl: "https://tb.mock");
        var session = await client.StartDeviceAuthAsync("torbox");
        Assert.NotNull(session);
        Assert.Equal("TB-9988", session!.UserCode);

        var firstPoll = await client.PollDeviceAuthAsync("torbox", session.DeviceCode);
        Assert.Equal(DebridDeviceAuthPollStatus.Pending, firstPoll.Status);

        var secondPoll = await client.PollDeviceAuthAsync("torbox", session.DeviceCode);
        Assert.Equal(DebridDeviceAuthPollStatus.Authorized, secondPoll.Status);
        Assert.Equal("tb-key-xyz", secondPoll.AccessToken);
    }

    [Fact]
    public async Task Batch_CheckCached_And_PreResolve_Cache_Hit_Work()
    {
        int createCalls = 0;
        const string hashA = "0123456789abcdef0123456789abcdef01234567";
        const string hashB = "fedcba9876543210fedcba9876543210fedcba98";

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/api/torrents/checkcached")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, $$"""
                    {
                      "success": true,
                      "data": {
                        "{{hashA}}": { "name": "Movie.4K.mkv", "size": 9876543210 }
                      }
                    }
                    """);
            }
            if (path == "/v1/api/torrents/createtorrent")
            {
                createCalls++;
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"data":{"torrent_id":77}}""");
            }
            if (path == "/v1/api/torrents/mylist")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"data":{"files":[{"id":1,"short_name":"Movie.4K.mkv","size":9876543210}]}}""");
            }
            if (path == "/v1/api/torrents/requestdl")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"data":"https://tb-cdn.example/movie4k.mkv"}""");
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new DirectDebridClient(new HttpClient(handler), torboxBaseUrl: "https://tb.mock");
        var keys = new DebridKeys { TorboxApiKey = "tb-token" };

        var cached = await client.CheckCachedHashesAsync(new[] { hashA, hashB }, keys, "torbox");
        Assert.NotNull(cached);
        Assert.True(cached!.ContainsKey(hashA));
        Assert.False(cached.ContainsKey(hashB));
        Assert.Equal("Movie.4K.mkv", cached[hashA].Name);

        var stream = new AddonStreamItem { InfoHash = hashA, ClientResolveService = "torbox" };
        int preResolved = await client.PreResolveTopStreamsAsync(new[] { stream }, keys, "torbox", maxCount: 2, season: null, episode: null);
        Assert.Equal(1, preResolved);
        Assert.Equal(1, createCalls);

        // Second resolve MUST hit in-memory cache with 0 extra HTTP calls!
        var instant = await client.ResolveStreamAsync(stream, keys, preferredProvider: "torbox");
        Assert.True(instant.Success);
        Assert.Equal("https://tb-cdn.example/movie4k.mkv", instant.Url);
        Assert.Equal(1, createCalls);
    }

    [Fact]
    public void MediaLanguageCatalog_Contains_Full_Android_Language_Parity()
    {
        Assert.True(MediaLanguageCatalog.AllLanguages.Count >= 74);
        Assert.Equal("Português (Brasil)", MediaLanguageCatalog.GetDisplayName("pt", isAudio: true));
        Assert.Equal("Português (Brasil)", MediaLanguageCatalog.GetDisplayName("pt-br", isAudio: true));
        Assert.Equal("English (United States)", MediaLanguageCatalog.GetDisplayName("en", isAudio: true));
        Assert.Contains(MediaLanguageCatalog.AllLanguages, l => l.Code == "ja");
        Assert.Contains(MediaLanguageCatalog.AllLanguages, l => l.Code == "es-419");
        Assert.Contains(MediaLanguageCatalog.AllLanguages, l => l.Code == "zh-TW");
        Assert.Contains(MediaLanguageCatalog.AllLanguages, l => l.Code == "zu");
    }
}
