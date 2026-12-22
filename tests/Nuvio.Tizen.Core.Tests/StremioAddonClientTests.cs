using System.Net;
using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Models;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class StremioAddonClientTests
{
    [Fact]
    public void CanonicalizeAddonUrl_And_BuildAddonResourceUrl_Preserve_Queries()
    {
        Assert.Equal(
            "https://torrentio.strem.fun/sort=quality",
            StremioAddonClient.CanonicalizeAddonUrl("https://torrentio.strem.fun/sort=quality/manifest.json/"));

        Assert.Equal(
            "https://addon.example.com/stream/movie/tt12345.json?token=xyz",
            StremioAddonClient.BuildAddonResourceUrl(
                "https://addon.example.com/manifest.json?token=xyz",
                "stream/movie/tt12345.json"));
    }

    [Fact]
    public async Task FetchManifest_Catalog_Meta_Streams_And_Subtitles_Work_EndToEnd()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var host = req.RequestUri!.Host;
            var path = req.RequestUri.AbsolutePath;

            if (host == "meta.addon")
            {
                if (path == "/manifest.json")
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "id": "com.linvo.cinemeta",
                          "name": "Cinemeta",
                          "version": "3.0.1",
                          "types": ["movie", "series"],
                          "resources": ["catalog", "meta"],
                          "catalogs": [
                            { "id": "top", "type": "movie", "name": "Popular", "extra": [{ "name": "search", "isRequired": false }] },
                            { "id": "search_only", "type": "movie", "name": "Search Only", "extra": [{ "name": "search", "isRequired": true }] }
                          ]
                        }
                        """);
                }
                if (path == "/catalog/movie/top/search=Duna.json")
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "metas": [
                            {
                              "id": "tt15239678",
                              "type": "movie",
                              "name": "Dune: Part Two",
                              "poster": "https://img/poster.jpg",
                              "releaseInfo": "2024",
                              "imdbRating": "8.6",
                              "genres": ["Sci-Fi", "Adventure"]
                            }
                          ]
                        }
                        """);
                }
                if (path == "/meta/series/tt0903747.json")
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "meta": {
                            "id": "tt0903747",
                            "type": "series",
                            "name": "Breaking Bad",
                            "videos": [
                              { "id": "tt0903747:2:1", "season": 2, "episode": 1, "title": "Seven Thirty-Seven" },
                              { "id": "tt0903747:1:2", "season": 1, "episode": 2, "title": "Cat's in the Bag" },
                              { "id": "tt0903747:1:1", "season": 1, "episode": 1, "title": "Pilot" }
                            ]
                          }
                        }
                        """);
                }
            }

            if (host == "stream.addon")
            {
                if (path == "/manifest.json")
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "id": "org.stream.test",
                          "name": "DebridAddon",
                          "version": "1.0.0",
                          "types": ["movie"],
                          "resources": ["stream", "subtitles"]
                        }
                        """);
                }
                if (path == "/stream/movie/tt15239678.json")
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "streams": [
                            {
                              "name": "RD+ 4K",
                              "title": "Dune.Part.Two.2024.2160p.DV.HDR10.DDP5.1.mkv",
                              "url": "https://rd.cdn/dune.mkv",
                              "behaviorHints": {
                                "filename": "Dune.Part.Two.2024.2160p.DV.mkv",
                                "videoSize": 18000000000,
                                "proxyHeaders": { "request": { "User-Agent": "NuvioTV" } }
                              }
                            },
                            {
                              "name": "P2P Only",
                              "title": "Dune.1080p.DTS-HD.MA",
                              "infoHash": "abcdef123456",
                              "fileIdx": 0
                            },
                            {
                              "name": "TorBox Deferred",
                              "title": "Dune.1080p.AAC.mp4",
                              "clientResolve": {
                                "service": "torbox",
                                "infoHash": "999aaa888",
                                "filename": "Dune.mp4"
                              }
                            }
                          ]
                        }
                        """);
                }
                if (path == "/subtitles/movie/tt15239678.json")
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                        {
                          "subtitles": [
                            { "id": "sub1", "url": "https://subs/en.srt", "lang": "eng" },
                            { "id": "sub2", "url": "https://subs/pt.srt", "lang": "pob" },
                            { "id": "sub3", "url": "https://subs/es.srt", "lang": "spa" }
                          ]
                        }
                        """);
                }
            }

            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new StremioAddonClient(new HttpClient(handler));

        var metaManifest = await client.FetchManifestAsync("https://meta.addon/manifest.json");
        Assert.NotNull(metaManifest);
        Assert.Equal("Cinemeta", metaManifest!.Name);
        Assert.False(metaManifest.Catalogs[0].RequiresExtra);
        Assert.True(metaManifest.Catalogs[0].HasSearch);
        Assert.True(metaManifest.Catalogs[1].RequiresExtra);

        var catalogResults = await client.FetchCatalogAsync("https://meta.addon", "movie", "top", "Duna");
        Assert.Single(catalogResults);
        Assert.Equal("Dune: Part Two", catalogResults[0].Name);
        Assert.Equal("https://meta.addon", catalogResults[0].AddonBaseUrl);

        var meta = await client.FetchMetaAsync("https://meta.addon", "series", "tt0903747");
        Assert.NotNull(meta);
        Assert.Equal(3, meta!.Videos.Count);
        Assert.Equal("tt0903747:1:1", meta.Videos[0].Id);
        Assert.Equal("tt0903747:2:1", meta.Videos[2].Id);

        var streamManifest = await client.FetchManifestAsync("https://stream.addon");
        Assert.NotNull(streamManifest);

        // Without Debrid keys: P2P & clientResolve are excluded; only direct HTTP remains
        var noKeysStreams = await client.FetchStreamsAsync(
            new[] { metaManifest, streamManifest! },
            "movie",
            "tt15239678",
            new DebridKeys());
        Assert.Single(noKeysStreams);
        Assert.Equal("RD+ 4K", noKeysStreams[0].Name);
        Assert.Equal("NuvioTV", noKeysStreams[0].ProxyRequestHeaders?["User-Agent"]);

        // With TorBox key: all 3 streams appear, and P2P DTS-HD triggers compatibility warning
        var withKeysStreams = await client.FetchStreamsAsync(
            new[] { streamManifest },
            "movie",
            "tt15239678",
            new DebridKeys { TorboxApiKey = "tb-key" });
        Assert.Equal(3, withKeysStreams.Count);
        Assert.False(withKeysStreams[1].Compatibility.IsSafe);
        Assert.Equal("torbox", withKeysStreams[2].ClientResolveService);

        // Subtitles prioritize Brazilian Portuguese first, then English
        var subs = await client.FetchSubtitlesAsync(new[] { streamManifest }, "movie", "tt15239678");
        Assert.Equal(3, subs.Count);
        Assert.Equal("pob", subs[0].Lang);
        Assert.Equal("eng", subs[1].Lang);
    }

    [Fact]
    public async Task ShortForm_ExtraSupported_SkipPagination_And_BalancedSeriesSelection_Work()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/manifest.json")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "id": "org.tmdb.addon",
                      "name": "TMDB Addon",
                      "version": "1.0.0",
                      "types": ["movie", "series"],
                      "resources": ["catalog"],
                      "catalogs": [
                        { "id": "m1", "type": "movie", "name": "Trending", "extraSupported": ["search", "skip"], "pageSize": 25 },
                        { "id": "m2", "type": "movie", "name": "Popular", "extraSupported": ["skip"] },
                        { "id": "m3", "type": "movie", "name": "Top Rated" },
                        { "id": "m4", "type": "movie", "name": "Cinema" },
                        { "id": "s1", "type": "series", "name": "Trending Shows", "extraSupported": ["search", "skip"] },
                        { "id": "s2", "type": "series", "name": "Search Shows", "extraRequired": ["search"] }
                      ]
                    }
                    """);
            }
            if (req.RequestUri.AbsolutePath == "/catalog/series/s1/search=Breaking&skip=25.json")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    { "metas": [{ "id": "tt0903747", "type": "series", "name": "Breaking Bad" }] }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new StremioAddonClient(new HttpClient(handler));
        var manifest = await client.FetchManifestAsync("https://tmdb.addon");
        Assert.NotNull(manifest);

        Assert.True(manifest!.Catalogs[0].HasSearch);
        Assert.True(manifest.Catalogs[0].SupportsSkip);
        Assert.Equal(25, manifest.Catalogs[0].SkipStep);
        Assert.True(manifest.Catalogs[5].IsSearchOnly);
        Assert.True(manifest.Catalogs[5].HasSearch);

        // Even with 4 movie catalogs before s1, balanced home selection guarantees s1 series appears early!
        var selected = StremioAddonClient.SelectBalancedHomeCatalogs(new[] { manifest }, Array.Empty<HomeCatalogOrderEntry>(), maxRows: 4);
        Assert.Contains(selected, pair => pair.Catalog.Type == "series" && pair.Catalog.Id == "s1");
        Assert.DoesNotContain(selected, pair => pair.Catalog.Id == "s2");

        // Obey HomeCatalogOrder (disable m1, promote s1 first with custom title)
        var ordered = StremioAddonClient.SelectBalancedHomeCatalogs(
            new[] { manifest },
            new[]
            {
                new HomeCatalogOrderEntry { AddonId = "org.tmdb.addon", Type = "movie", CatalogId = "m1", Enabled = false, Order = 0 },
                new HomeCatalogOrderEntry { AddonId = "org.tmdb.addon", Type = "series", CatalogId = "s1", Enabled = true, Order = 1, CustomTitle = "Top Séries" }
            },
            maxRows: 4);
        Assert.Equal("s1", ordered[0].Catalog.Id);
        Assert.Equal("Top Séries", ordered[0].CustomTitle);
        Assert.DoesNotContain(ordered, p => p.Catalog.Id == "m1");

        var searchSkipRes = await client.FetchCatalogAsync("https://tmdb.addon", "series", "s1", searchQuery: "Breaking", skip: 25);
        Assert.Single(searchSkipRes);
        Assert.Equal("Breaking Bad", searchSkipRes[0].Name);
    }
}
