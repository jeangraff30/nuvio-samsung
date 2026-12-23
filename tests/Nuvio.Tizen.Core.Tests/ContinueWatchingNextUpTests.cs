using Nuvio.Tizen.Core.Models;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class ContinueWatchingNextUpTests
{
    [Fact]
    public void TryResolveNextAiredEpisode_ReturnsNoNext_WhenSeriesEndsAtEp40()
    {
        var meta = new MetaDetail
        {
            Id = "tt1234567",
            Type = "series",
            Name = "Série 40 Eps",
            Videos = Enumerable.Range(1, 40)
                .Select(e => new EpisodeItem { Id = $"tt1234567:1:{e}", Season = 1, Episode = e, Released = "2024-01-01" })
                .ToList()
        };

        var res = meta.TryResolveNextAiredEpisode(1, 40);
        Assert.True(res.HasKnownCatalog);
        Assert.False(res.HasNextEpisode);

        var entry = new WatchProgressEntry
        {
            ProgressKey = "tt1234567:1:40",
            ContentId = "tt1234567",
            ContentType = "series",
            VideoId = "tt1234567:1:40",
            Name = "Série 40 Eps",
            Season = 1,
            Episode = 40,
            PositionMs = 2_600_000,
            DurationMs = 2_700_000,
            LastWatchedMs = 10_000,
            NextUpVerifiedSeason = 1,
            NextUpVerifiedEpisode = 40,
            HasNextAiredEpisode = res.HasNextEpisode
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { entry });
        Assert.Empty(cw);
    }

    [Fact]
    public void TryResolveNextAiredEpisode_IgnoresFutureUnreleasedEp41()
    {
        var videos = Enumerable.Range(1, 40)
            .Select(e => new EpisodeItem { Id = $"tt999:1:{e}", Season = 1, Episode = e, Released = "2024-01-01" })
            .ToList();
        videos.Add(new EpisodeItem { Id = "tt999:1:41", Season = 1, Episode = 41, Released = "2099-12-31" });

        var meta = new MetaDetail { Id = "tt999", Type = "series", Name = "Em andamento", Videos = videos };
        var res = meta.TryResolveNextAiredEpisode(1, 40);

        Assert.True(res.HasKnownCatalog);
        Assert.False(res.HasNextEpisode);
    }

    [Fact]
    public void TryResolveNextAiredEpisode_RollsOverToNextSeasonEpisode1_InsteadOfBogusEp41()
    {
        var videos = Enumerable.Range(1, 40)
            .Select(e => new EpisodeItem { Id = $"tt555:1:{e}", Season = 1, Episode = e, Released = "2023-05-01" })
            .ToList();
        videos.Add(new EpisodeItem { Id = "tt555:2:1", Season = 2, Episode = 1, Title = "Season 2 Premiere", Released = "2024-05-01" });

        var meta = new MetaDetail { Id = "tt555", Type = "series", Name = "Duas Temporadas", Videos = videos };
        var res = meta.TryResolveNextAiredEpisode(1, 40);

        Assert.True(res.HasKnownCatalog);
        Assert.True(res.HasNextEpisode);
        Assert.Equal(2, res.NextSeason);
        Assert.Equal(1, res.NextEpisode);
        Assert.Equal("tt555:2:1", res.NextVideoId);

        var entry = new WatchProgressEntry
        {
            ProgressKey = "tt555:1:40",
            ContentId = "tt555",
            ContentType = "series",
            VideoId = "tt555:1:40",
            Name = "Duas Temporadas",
            Season = 1,
            Episode = 40,
            PositionMs = 2_700_000,
            DurationMs = 2_700_000,
            LastWatchedMs = 10_000,
            NextUpVerifiedSeason = 1,
            NextUpVerifiedEpisode = 40,
            HasNextAiredEpisode = res.HasNextEpisode,
            NextAiredSeason = res.NextSeason,
            NextAiredEpisode = res.NextEpisode,
            NextAiredVideoId = res.NextVideoId,
            NextAiredEpisodeTitle = res.NextEpisodeTitle
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { entry });
        Assert.Single(cw);
        Assert.True(cw[0].IsNextUp);
        Assert.Equal(2, cw[0].Season);
        Assert.Equal(1, cw[0].Episode);
        Assert.Equal("tt555:2:1", cw[0].VideoId);
    }

    [Fact]
    public void DeduplicateForContinueWatching_NeverFabricatesPhantomEp41_WhenUnverified()
    {
        // Paridade com Nuvio Android: sem verificação de catálogo real, Ep 40 concluído NÃO inventa Ep 41
        var entry = new WatchProgressEntry
        {
            ProgressKey = "kitsu:47083_s1e40",
            ContentId = "kitsu:47083",
            ContentType = "series",
            VideoId = "kitsu:47083:40",
            Name = "Anime 40 Eps",
            Season = 1,
            Episode = 40,
            PositionMs = 1_440_000,
            DurationMs = 1_440_000,
            LastWatchedMs = 20_000
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { entry });
        Assert.Empty(cw);

        var seeds = WatchProgressEntry.ExtractCompletedSeriesSeeds(new[] { entry });
        Assert.Single(seeds);
        Assert.Equal("kitsu:47083", seeds[0].NormalizedSeriesKey);
        Assert.Equal(1, seeds[0].Season);
        Assert.Equal(40, seeds[0].Episode);
    }

    [Fact]
    public void NormalizeContentKey_PreservesKitsuAndTmdbNamespaces()
    {
        Assert.Equal("kitsu:47083", WatchProgressEntry.NormalizeContentKey("kitsu:47083:40"));
        Assert.Equal("kitsu:47083", WatchProgressEntry.NormalizeContentKey("kitsu:47083_s1e40"));
        Assert.Equal("kitsu:47083", WatchProgressEntry.NormalizeContentKey("kitsu:47083"));
        Assert.Equal("tmdb:12345", WatchProgressEntry.NormalizeContentKey("tmdb:12345:1:40"));
        Assert.Equal("tt7441658", WatchProgressEntry.NormalizeContentKey("tt7441658:1:40"));
        Assert.Equal("tt7441658", WatchProgressEntry.NormalizeContentKey("tt7441658_s1e40"));
    }

    [Fact]
    public void TryResolveNextAiredEpisode_MapsAbsoluteAnimeSeedToMultiSeasonCatalog()
    {
        // Anime com 40 eps divididos em S1 (1..24) + S2 (1..16), progresso salvo como S1 E40 (numeração absoluta)
        var videos = Enumerable.Range(1, 24)
            .Select(e => new EpisodeItem { Id = $"tt888:1:{e}", Season = 1, Episode = e, Released = "2023-01-01" })
            .Concat(Enumerable.Range(1, 16)
                .Select(e => new EpisodeItem { Id = $"tt888:2:{e}", Season = 2, Episode = e, Released = "2024-01-01" }))
            .ToList();

        var meta = new MetaDetail { Id = "tt888", Type = "series", Name = "Anime Multi-Temporada", Videos = videos };

        // Concluiu ep absoluto 40 (= S2 E16, o último) -> NÃO deve oferecer S2 E1 nem Ep 41!
        var resEnd = meta.TryResolveNextAiredEpisode(1, 40);
        Assert.True(resEnd.HasKnownCatalog);
        Assert.False(resEnd.HasNextEpisode);

        // Concluiu ep absoluto 24 (= S1 E24) -> avança para S2 E1
        var resMid = meta.TryResolveNextAiredEpisode(1, 24);
        Assert.True(resMid.HasKnownCatalog);
        Assert.True(resMid.HasNextEpisode);
        Assert.Equal(2, resMid.NextSeason);
        Assert.Equal(1, resMid.NextEpisode);
    }

    [Fact]
    public void TryResolveNextAiredEpisode_TreatsUndatedOrUnavailableNextEpisodeAsUnaired()
    {
        var videos = Enumerable.Range(1, 40)
            .Select(e => new EpisodeItem { Id = $"tt777:1:{e}", Season = 1, Episode = e, Released = "2024-01-01" })
            .ToList();
        videos.Add(new EpisodeItem { Id = "tt777:1:41", Season = 1, Episode = 41, Released = null, Available = null });
        videos.Add(new EpisodeItem { Id = "tt777:1:42", Season = 1, Episode = 42, Released = "2024-02-01", Available = false });

        var meta = new MetaDetail { Id = "tt777", Type = "series", Name = "Sem Data Ep41", Videos = videos };
        var res = meta.TryResolveNextAiredEpisode(1, 40);

        Assert.True(res.HasKnownCatalog);
        Assert.False(res.HasNextEpisode);
    }
}
