using Nuvio.Tizen.Core.Models;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class AmbientModeTests
{
    [Fact]
    public void BuildSlides_FiltersSelectedCatalogs_OnlyReleasedBackdrops_AndUsesEnrichedData()
    {
        var rowA = new CatalogRowData
        {
            Key = "cat_movies",
            Title = "Filmes",
            Type = "movie",
            Items = new List<CatalogItem>
            {
                new() { Id = "tt1", Type = "movie", Name = "Released Film", Released = "2024-05-01", Background = "https://img/bg1.jpg", ImdbRating = "8.4" },
                new() { Id = "tt2", Type = "movie", Name = "Future Film", Released = "2099-01-01", Background = "https://img/bg2.jpg" },
                new() { Id = "tt3", Type = "movie", Name = "No Backdrop", Released = "2023-01-01", Poster = "https://img/p3.jpg" }
            }
        };
        var rowB = new CatalogRowData
        {
            Key = "cat_series",
            Title = "Séries",
            Type = "series",
            Items = new List<CatalogItem>
            {
                new() { Id = "tt4", Type = "series", Name = "Great Show", Released = "2024-02-01", Background = "https://img/bg4.jpg", Logo = "https://img/l4.png", ImdbRating = "9.1" }
            }
        };

        var enriched = new Dictionary<string, CatalogItem>
        {
            ["tt1"] = new CatalogItem
            {
                Id = "tt1", Type = "movie", Name = "Released Film", Released = "2024-05-01",
                Background = "https://image.tmdb.org/t/p/w1280/clean1.jpg",
                Logo = "https://image.tmdb.org/t/p/w500/logo1.png",
                ImdbRating = "8.7"
            }
        };

        // Selected only cat_movies -> excludes cat_series, excludes future & no-backdrop, applies enriched logo & rating
        var filtered = AmbientSlideBuilder.BuildSlides(new[] { rowA, rowB }, new[] { "cat_movies" }, enrichedById: enriched);
        Assert.Single(filtered);
        Assert.Equal("tt1", filtered[0].Id);
        Assert.Equal("https://image.tmdb.org/t/p/w500/logo1.png", filtered[0].LogoUrl);
        Assert.Equal("Filme  ·  ★ 8.7", filtered[0].BuildTopMetaLine("Filme", "Programa de TV"));

        // Default (empty selection) -> interleaves both catalogs
        var all = AmbientSlideBuilder.BuildSlides(new[] { rowA, rowB }, Array.Empty<string>(), enrichedById: enriched);
        Assert.Equal(2, all.Count);
        Assert.Contains(all, s => s.Id == "tt1");
        Assert.Contains(all, s => s.Id == "tt4");
    }

    [Fact]
    public void AmbientIdleGuard_TriggersAfterTimeout_AndSwallowsWakeKeyDownAndUp()
    {
        var guard = new AmbientIdleGuard(initialNowMs: 1_000);

        Assert.False(guard.ShouldTrigger(nowMs: 1_000 + 4 * 60_000L, enabled: true, timeoutMinutes: 5, allowed: true));
        Assert.False(guard.ShouldTrigger(nowMs: 1_000 + 5 * 60_000L, enabled: false, timeoutMinutes: 5, allowed: true));
        Assert.False(guard.ShouldTrigger(nowMs: 1_000 + 5 * 60_000L, enabled: true, timeoutMinutes: 5, allowed: false));
        Assert.True(guard.ShouldTrigger(nowMs: 1_000 + 5 * 60_000L, enabled: true, timeoutMinutes: 5, allowed: true));

        guard.Show();
        Assert.True(guard.IsShowing);

        // First KeyDown wakes & dismisses Ambient Mode and is swallowed
        Assert.True(guard.ConsumeKeyEvent(keyCode: 36, isDown: true, isUp: false, nowMs: 400_000, out bool dismissed));
        Assert.True(dismissed);
        Assert.False(guard.IsShowing);

        // Matching KeyUp of the wake key is ALSO swallowed so it doesn't click anything underneath
        Assert.True(guard.ConsumeKeyEvent(keyCode: 36, isDown: false, isUp: true, nowMs: 400_050, out bool dismissedOnUp));
        Assert.False(dismissedOnUp);

        // Subsequent normal key passes through cleanly
        Assert.False(guard.ConsumeKeyEvent(keyCode: 36, isDown: true, isUp: false, nowMs: 401_000, out _));
    }

    [Fact]
    public void NextMotion_NeverRepeatsImmediatePreviousMotion()
    {
        var rng = new Random(42);
        AmbientMotionPreset? prev = null;
        for (int i = 0; i < 30; i++)
        {
            var next = AmbientSlideBuilder.NextMotion(prev, rng);
            if (prev is not null)
            {
                Assert.NotEqual(prev.Value, next);
            }
            prev = next;
        }
    }
}
