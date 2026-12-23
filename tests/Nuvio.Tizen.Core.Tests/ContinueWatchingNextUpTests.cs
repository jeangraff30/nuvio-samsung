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
}
