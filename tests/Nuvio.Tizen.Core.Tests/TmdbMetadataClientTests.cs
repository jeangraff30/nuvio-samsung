using System.Net;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class TmdbMetadataClientTests
{
    [Fact]
    public async Task SearchMulti_Resolves_Movies_And_Series_With_Images_And_ImdbId()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/3/search/multi")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "results": [
                        {
                          "id": 157336,
                          "media_type": "movie",
                          "title": "Interestelar",
                          "release_date": "2014-11-05",
                          "poster_path": "/interposter.jpg",
                          "backdrop_path": "/interbg.jpg",
                          "overview": "Equipe espacial busca novo lar.",
                          "vote_average": 8.43
                        },
                        {
                          "id": 1396,
                          "media_type": "tv",
                          "name": "Breaking Bad",
                          "first_air_date": "2008-01-20",
                          "poster_path": "/bbposter.jpg",
                          "backdrop_path": "/bbbg.jpg",
                          "overview": "Professor de química vira produtor.",
                          "vote_average": 8.91
                        },
                        {
                          "id": 999,
                          "media_type": "person",
                          "name": "Bryan Cranston"
                        }
                      ]
                    }
                    """);
            }
            if (path == "/3/tv/1396/external_ids")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"imdb_id":"tt0903747"}""");
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new TmdbMetadataClient("tmdb-test-key", new HttpClient(handler), "https://mock.tmdb/3");
        var results = await client.SearchMultiAsync("Interestelar");

        Assert.Equal(2, results.Count);
        Assert.Equal("movie", results[0].Type);
        Assert.Equal("Interestelar", results[0].Name);
        Assert.Equal("tmdb:157336", results[0].Id);
        Assert.Equal("2014", results[0].ReleaseInfo);
        Assert.Equal("8.4", results[0].ImdbRating);
        Assert.Equal("https://image.tmdb.org/t/p/w342/interposter.jpg", results[0].Poster);

        Assert.Equal("series", results[1].Type);
        Assert.Equal("tmdb:1396", results[1].Id);

        Assert.True(TmdbMetadataClient.TryParseTmdbNumericId(results[1].Id, out int tmdbId));
        var imdb = await client.ResolveImdbIdAsync(results[1].Type, tmdbId);
        Assert.Equal("tt0903747", imdb);
    }

    [Fact]
    public async Task EnrichMetaAsync_Picks_PtLogo_Synopsis_And_Cast()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/3/find/tt0903747")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"tv_results":[{"id":1396}],"movie_results":[]}""");
            }
            if (path == "/3/tv/1396")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "id": 1396,
                      "name": "Breaking Bad: A Química do Mal",
                      "overview": "Sinopse traduzida em PT-BR.",
                      "backdrop_path": "/tmdb-bg.jpg",
                      "genres": [{ "name": "Drama" }, { "name": "Crime" }],
                      "external_ids": { "imdb_id": "tt0903747" },
                      "images": {
                        "logos": [
                          { "iso_639_1": "en", "file_path": "/logo-en.png", "vote_average": 5.5 },
                          { "iso_639_1": "pt", "file_path": "/logo-pt.png", "vote_average": 5.0 }
                        ]
                      },
                      "credits": {
                        "cast": [{ "name": "Bryan Cranston" }, { "name": "Aaron Paul" }]
                      }
                    }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new TmdbMetadataClient("tmdb-test-key", new HttpClient(handler), "https://mock.tmdb/3");
        var enriched = await client.EnrichMetaAsync(new MetaDetail
        {
            Id = "tt0903747",
            Type = "series",
            Name = "Breaking Bad",
            Description = "English overview"
        });

        Assert.Equal("Breaking Bad: A Química do Mal", enriched.Name);
        Assert.Equal("Sinopse traduzida em PT-BR.", enriched.Description);
        Assert.Equal("https://image.tmdb.org/t/p/w500/logo-pt.png", enriched.Logo);
        Assert.Equal("https://image.tmdb.org/t/p/w1280/tmdb-bg.jpg", enriched.Background);
        Assert.Equal(new[] { "Bryan Cranston", "Aaron Paul" }, enriched.Cast);
        Assert.Equal(new[] { "Drama", "Crime" }, enriched.Genres);
    }

    [Fact]
    public async Task EnrichMetaAsync_Extracts_Collection_And_Youtube_Trailer()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/3/find/tt0816692")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"movie_results":[{"id":157336}],"tv_results":[]}""");
            }
            if (path == "/3/movie/157336")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "id": 157336,
                      "title": "Interestelar",
                      "overview": "Buraco de minhoca.",
                      "belongs_to_collection": { "id": 777001, "name": "Coleção Espacial Nolan" },
                      "videos": {
                        "results": [
                          { "site": "YouTube", "type": "Teaser", "key": "teaser1" },
                          { "site": "YouTube", "type": "Trailer", "key": "zSWdZVtXT7E", "name": "Trailer Oficial PT-BR" }
                        ]
                      },
                      "external_ids": { "imdb_id": "tt0816692" }
                    }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new TmdbMetadataClient("tmdb-test-key", new HttpClient(handler), "https://mock.tmdb/3");
        var enriched = await client.EnrichMetaAsync(new MetaDetail { Id = "tt0816692", Type = "movie", Name = "Interstellar" });

        Assert.Equal(777001, enriched.CollectionId);
        Assert.Equal("Coleção Espacial Nolan", enriched.CollectionName);
        Assert.Equal("zSWdZVtXT7E", enriched.TrailerKey);
        Assert.Equal("Trailer Oficial PT-BR", enriched.TrailerName);
    }

    [Fact]
    public async Task Discover_Recommendations_And_Collection_Return_Mapped_CatalogItems()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;
            if (path == "/3/discover/movie")
            {
                Assert.Contains("with_genres=878", query);
                Assert.Contains("primary_release_year=2024", query);
                Assert.Contains("sort_by=vote_average.desc", query);
                Assert.Contains("page=2", query);
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "results": [
                        { "id": 693134, "title": "Duna: Parte Dois", "release_date": "2024-02-27", "poster_path": "/duna2.jpg", "vote_average": 8.3 }
                      ]
                    }
                    """);
            }
            if (path == "/3/find/tt15239678")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"movie_results":[{"id":693134}],"tv_results":[]}""");
            }
            if (path == "/3/movie/693134/recommendations")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "results": [
                        { "id": 438631, "title": "Duna", "release_date": "2021-09-15", "poster_path": "/duna1.jpg", "vote_average": 7.8 }
                      ]
                    }
                    """);
            }
            if (path == "/3/collection/726871")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                    {
                      "id": 726871,
                      "name": "Coleção Duna",
                      "overview": "Adaptações de Denis Villeneuve.",
                      "backdrop_path": "/duna-col-bg.jpg",
                      "parts": [
                        { "id": 693134, "title": "Duna: Parte Dois", "release_date": "2024-02-27", "poster_path": "/duna2.jpg" },
                        { "id": 438631, "title": "Duna", "release_date": "2021-09-15", "poster_path": "/duna1.jpg" }
                      ]
                    }
                    """);
            }
            return StubHttpMessageHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var client = new TmdbMetadataClient("tmdb-test-key", new HttpClient(handler), "https://mock.tmdb/3");

        var disc = await client.DiscoverAsync("movie", genreId: 878, year: 2024, sortBy: "vote_average.desc", page: 2);
        Assert.Single(disc);
        Assert.Equal("tmdb:693134", disc[0].Id);
        Assert.Equal("Duna: Parte Dois", disc[0].Name);

        var recs = await client.GetRecommendationsAsync("movie", "tt15239678");
        Assert.Single(recs);
        Assert.Equal("tmdb:438631", recs[0].Id);

        var col = await client.GetCollectionAsync(726871);
        Assert.NotNull(col);
        Assert.Equal("Coleção Duna", col!.Name);
        Assert.Equal(2, col.Parts.Count);
        Assert.Equal("Duna", col.Parts[0].Name);
        Assert.Equal("Duna: Parte Dois", col.Parts[1].Name);
    }

    [Fact]
    public async Task EnrichMeta_Populates_CastMembers_Trailers_And_Brazil_Certification()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/196322"))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "id": 196322,
                  "name": "Matéria Escura",
                  "overview": "O professor de física Jason Dessen é sequestrado.",
                  "backdrop_path": "/dm_bg.jpg",
                  "episode_run_time": [48],
                  "genres": [{ "name": "Ficção científica" }, { "name": "Suspense" }],
                  "external_ids": { "imdb_id": "tt19231492" },
                  "credits": {
                    "cast": [
                      { "name": "Joel Edgerton", "character": "Jason Dessen", "profile_path": "/joel.jpg" },
                      { "name": "Jennifer Connelly", "character": "Daniela Dessen", "profile_path": "/jenn.jpg" }
                    ]
                  },
                  "videos": {
                    "results": [
                      { "site": "YouTube", "type": "Trailer", "key": "abc123", "name": "Trailer Oficial" },
                      { "site": "YouTube", "type": "Featurette", "key": "xyz999", "name": "Por dentro dos mundos" }
                    ]
                  },
                  "content_ratings": {
                    "results": [
                      { "iso_3166_1": "BR", "rating": "16" }
                    ]
                  }
                }
                """);
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbMetadataClient("demo-key", http);

        var enriched = await client.EnrichMetaAsync(new MetaDetail { Id = "tmdb:196322", Type = "series", Name = "Dark Matter" });

        Assert.Equal("A16", enriched.Certification);
        Assert.Equal(2, enriched.CastMembers.Count);
        Assert.Equal("Joel Edgerton", enriched.CastMembers[0].Name);
        Assert.Equal("Jason Dessen", enriched.CastMembers[0].Character);
        Assert.Equal("https://image.tmdb.org/t/p/w300/joel.jpg", enriched.CastMembers[0].ProfileUrl);
        Assert.Equal(2, enriched.Trailers.Count);
        Assert.Equal("https://img.youtube.com/vi/abc123/hqdefault.jpg", enriched.Trailers[0].ThumbnailUrl);
    }

    [Fact]
    public async Task EnrichCatalogArtwork_Prefers_Textless_Backdrop_And_Poster_With_Pt_Logo()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/find/tt9999999"))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                { "movie_results": [{ "id": 555 }] }
                """);
            }
            if (path.EndsWith("/movie/555"))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "id": 555,
                  "title": "O Pequeno Guerreiro",
                  "overview": "Sinopse PT-BR limpa.",
                  "backdrop_path": "/default_with_text.jpg",
                  "poster_path": "/poster_with_text.jpg",
                  "genres": [{ "name": "Drama" }, { "name": "Ação" }],
                  "images": {
                    "backdrops": [
                      { "iso_639_1": "en", "file_path": "/en_text_bg.jpg", "vote_average": 9.0, "width": 1920 },
                      { "iso_639_1": null, "file_path": "/clean_bg.jpg", "vote_average": 7.5, "width": 1920 }
                    ],
                    "posters": [
                      { "iso_639_1": "en", "file_path": "/en_poster.jpg", "vote_average": 9.0 },
                      { "iso_639_1": null, "file_path": "/clean_poster.jpg", "vote_average": 7.2 }
                    ],
                    "logos": [
                      { "iso_639_1": "en", "file_path": "/en_logo.png", "vote_average": 8.0 },
                      { "iso_639_1": "pt", "file_path": "/pt_logo.png", "vote_average": 7.0 }
                    ]
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbMetadataClient("demo-key", http);

        var item = new CatalogItem { Id = "tt9999999", Type = "movie", Name = "Little Warrior", Poster = "https://old/p.jpg" };
        var enriched = await client.EnrichCatalogArtworkAsync(item, "pt-BR", wantCleanPoster: true);

        Assert.Equal("O Pequeno Guerreiro", enriched.Name);
        Assert.Equal("https://image.tmdb.org/t/p/w1280/clean_bg.jpg", enriched.Background);
        Assert.Equal("https://image.tmdb.org/t/p/w342/clean_poster.jpg", enriched.Poster);
        Assert.True(enriched.HasCleanTextlessPoster);
        Assert.Equal("https://image.tmdb.org/t/p/w500/pt_logo.png", enriched.Logo);
        Assert.Contains("Drama", enriched.Genres);
    }

    [Fact]
    public async Task EnrichCatalogArtwork_Leaves_HasCleanTextlessPoster_False_When_Only_Texted_Posters_Exist()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/find/tt8888888"))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """{ "tv_results": [{ "id": 777 }] }""");
            }
            if (path.EndsWith("/tv/777"))
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "id": 777,
                  "name": "Série Teste",
                  "poster_path": "/texted_poster.jpg",
                  "images": {
                    "posters": [
                      { "iso_639_1": "en", "file_path": "/en_only_poster.jpg", "vote_average": 9.0 }
                    ],
                    "logos": [
                      { "iso_639_1": "pt", "file_path": "/pt_logo.png", "vote_average": 8.0 }
                    ]
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbMetadataClient("demo-key", http);

        var item = new CatalogItem { Id = "tt8888888", Type = "series", Name = "Test Show", Poster = "https://old/p.jpg" };
        var enriched = await client.EnrichCatalogArtworkAsync(item, "pt-BR", wantCleanPoster: true);

        Assert.False(enriched.HasCleanTextlessPoster);
        Assert.Equal("https://old/p.jpg", enriched.Poster);
    }

    [Fact]
    public async Task EnrichCatalogArtwork_Falls_Back_To_Textless_Backdrop_Even_Without_Logo_And_Retries_429()
    {
        int detailCalls = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/4242"))
            {
                detailCalls++;
                if (detailCalls == 1)
                {
                    var resp429 = new HttpResponseMessage((HttpStatusCode)429);
                    resp429.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                    return resp429;
                }

                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "id": 4242,
                  "name": "Série Sem Pôster Limpo",
                  "poster_path": "/texted_default.jpg",
                  "images": {
                    "backdrops": [
                      { "iso_639_1": null, "file_path": "/clean_bg_only.jpg", "vote_average": 8.0, "width": 1920 }
                    ],
                    "posters": [
                      { "iso_639_1": "en", "file_path": "/en_texted.jpg", "vote_average": 9.0 }
                    ],
                    "logos": []
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbMetadataClient("demo-key", http);

        var item = new CatalogItem
        {
            Id = "tmdb:series:4242",
            Type = "series",
            Name = "Fallback Show",
            Poster = "https://old/landscape.jpg",
            PosterShape = "landscape",
            IsSourceLandscape = true
        };

        Assert.False(item.HasCompleteHomeArt);
        Assert.True(TmdbMetadataClient.TryParseTmdbNumericId("tmdb:series:4242", out int parsedId));
        Assert.Equal(4242, parsedId);

        var enriched = await client.EnrichCatalogArtworkAsync(item, "pt-BR", wantCleanPoster: true);

        Assert.Equal(2, detailCalls);
        Assert.Equal(1, client.RateLimitHits);
        Assert.True(enriched.HasCleanTextlessPoster);
        Assert.True(enriched.HasCleanTextlessBackground);
        Assert.Equal("https://image.tmdb.org/t/p/w1280/clean_bg_only.jpg", enriched.Poster);
        Assert.Equal("https://image.tmdb.org/t/p/w1280/clean_bg_only.jpg", enriched.Background);
    }

    [Fact]
    public void CatalogItem_IsReleasedAsOf_Filters_Future_Dates_Years_And_Unreleased_Status()
    {
        var today = new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc);

        Assert.True(new CatalogItem { Name = "Released Movie", Released = "2026-06-15", Status = "Released" }.IsReleasedAsOf(today));
        Assert.True(new CatalogItem { Name = "Older Series", ReleaseInfo = "2024–", Status = "Returning Series" }.IsReleasedAsOf(today));
        Assert.False(new CatalogItem { Name = "Future Exact Date", Released = "2026-12-18", Status = "Released" }.IsReleasedAsOf(today));
        Assert.False(new CatalogItem { Name = "Future Year Only", ReleaseInfo = "2027" }.IsReleasedAsOf(today));
        Assert.False(new CatalogItem { Name = "In Production", Released = "2026-01-01", Status = "In Production" }.IsReleasedAsOf(today));
        Assert.False(new CatalogItem { Name = "Planned", Status = "Planned" }.IsReleasedAsOf(today));
    }
}
