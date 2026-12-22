using System.Net;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Models;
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
}
