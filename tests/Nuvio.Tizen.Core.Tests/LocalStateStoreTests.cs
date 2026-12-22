using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Storage;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class LocalStateStoreTests : IDisposable
{
    private readonly string _tempDir;

    public LocalStateStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nuvio-tizen-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Loads_Default_Server_And_Addons_When_Missing()
    {
        var defaultServer = new NuvioServerConfig
        {
            BackendUrl = "https://supabase.example.co",
            PublishableKey = "sb-anon-key",
            TvLoginWebBaseUrl = "https://nuvio.tv/tv-login",
            DeviceLoginWebBaseUrl = "https://nuvio.tv/link"
        };

        var store = new LocalStateStore(_tempDir, defaultServer);
        var s = store.Current;

        Assert.Equal("https://supabase.example.co", s.ServerConfig.BackendUrl);
        Assert.Equal("sb-anon-key", s.ServerConfig.PublishableKey);
        Assert.Contains("https://v3-cinemeta.strem.io", s.AddonUrls);
        Assert.Contains("https://opensubtitles-v3.strem.io", s.AddonUrls);
        Assert.Equal(1, s.ActiveProfileId);
        Assert.Single(s.Profiles);
    }

    [Fact]
    public void Persists_Auth_Canonicalized_Addons_And_DebridKeys_Across_Reload()
    {
        var defaultServer = new NuvioServerConfig
        {
            BackendUrl = "https://supabase.example.co",
            PublishableKey = "sb-anon-key"
        };

        var store = new LocalStateStore(_tempDir, defaultServer);
        store.Update(prev => prev with
        {
            AuthSession = new NuvioAuthSession
            {
                AccessToken = "jwt-access",
                RefreshToken = "jwt-refresh",
                UserId = "user-123",
                Email = "user@nuvio.tv"
            },
            ActiveProfileId = 2,
            AddonUrls = new List<string>
            {
                "https://torrentio.strem.fun/manifest.json",
                "https://TORRENTIO.strem.fun/manifest.json/",
                "https://cinemeta.example.org/cfg?x=1/manifest.json"
            },
            DebridKeys = new DebridKeys
            {
                TorboxApiKey = "tb-key",
                RealDebridApiKey = "rd-key"
            }
        });

        var reloaded = new LocalStateStore(_tempDir, defaultServer).Current;

        Assert.True(reloaded.AuthSession?.IsAuthenticated);
        Assert.Equal("user@nuvio.tv", reloaded.AuthSession?.Email);
        Assert.Equal(2, reloaded.ActiveProfileId);
        Assert.Equal(2, reloaded.AddonUrls.Count);
        Assert.Equal("https://torrentio.strem.fun", reloaded.AddonUrls[0]);
        Assert.Equal("https://cinemeta.example.org/cfg?x=1/manifest.json", reloaded.AddonUrls[1]);
        Assert.Equal("tb-key", reloaded.DebridKeys.TorboxApiKey);
        Assert.Equal("rd-key", reloaded.DebridKeys.RealDebridApiKey);
    }

    [Fact]
    public void Recovers_Gracefully_When_Json_Is_Corrupted()
    {
        File.WriteAllText(Path.Combine(_tempDir, "nuvio_state.json"), "{ not valid json !!!");

        var store = new LocalStateStore(_tempDir, new NuvioServerConfig
        {
            BackendUrl = "https://fallback.example.co",
            PublishableKey = "fallback-key"
        });

        Assert.Equal("https://fallback.example.co", store.Current.ServerConfig.BackendUrl);
        Assert.Equal(2, store.Current.AddonUrls.Count);
    }

    [Fact]
    public void Persists_Progress_Library_Watched_CatalogOrder_And_Settings()
    {
        var store = new LocalStateStore(_tempDir, new NuvioServerConfig
        {
            BackendUrl = "https://supabase.example.co",
            PublishableKey = "sb-key"
        });

        store.Update(prev => prev with
        {
            WatchProgress = new List<WatchProgressEntry>
            {
                new()
                {
                    ProgressKey = WatchProgressEntry.BuildProgressKey("tt0903747", 2, 5),
                    ContentId = "tt0903747",
                    ContentType = "series",
                    VideoId = "tt0903747:2:5",
                    Name = "Breaking Bad",
                    Season = 2,
                    Episode = 5,
                    PositionMs = 600_000,
                    DurationMs = 2_800_000,
                    LastWatchedMs = 1700000000
                }
            },
            LibraryItems = new List<LibraryItem>
            {
                new() { Id = "tt0816692", Type = "movie", Name = "Interstellar", AddedAtMs = 1700000100 }
            },
            WatchedItems = new List<WatchedItemEntry>
            {
                new() { ContentId = "tt15239678", ContentType = "movie", Title = "Dune 2", WatchedAtMs = 1700000200 }
            },
            HomeCatalogOrder = new List<HomeCatalogOrderEntry>
            {
                new() { AddonId = "com.linvo.cinemeta", Type = "series", CatalogId = "top", Enabled = true, Order = 0, CustomTitle = "Populares" }
            },
            Collections = new List<SyncedCollectionSummary>
            {
                new()
                {
                    Id = "col-1",
                    Title = "Coleção Matrix",
                    Items = new List<CatalogItem>
                    {
                        new() { Id = "tt0133093", Type = "movie", Name = "Matrix" }
                    }
                }
            },
            Settings = new AppUserSettings
            {
                PreferredAudioLanguage = "en",
                PreferredSubtitleLanguage = "pt",
                SubtitleFontSize = 44,
                HideUnsafeTizenStreams = true,
                ForceLocalProxy = true,
                AutoPlayBestSource = true,
                SubtitleBold = true,
                SubtitleBottomOffset = 15,
                PreferredAspectModeIndex = 3,
                DefaultPlaybackSpeed = 1.25f,
                OsdClockEnabled = false,
                PauseOverlayEnabled = false,
                AccentTheme = "crimson"
            }
        });

        var reloaded = new LocalStateStore(_tempDir).Current;
        Assert.Single(reloaded.WatchProgress);
        Assert.Equal("tt0903747_s2e5", reloaded.WatchProgress[0].ProgressKey);
        Assert.False(reloaded.WatchProgress[0].IsCompleted);
        Assert.Single(reloaded.LibraryItems);
        Assert.Equal("Interstellar", reloaded.LibraryItems[0].Name);
        Assert.Single(reloaded.WatchedItems);
        Assert.Single(reloaded.HomeCatalogOrder);
        Assert.Equal("Populares", reloaded.HomeCatalogOrder[0].CustomTitle);
        Assert.Single(reloaded.Collections);
        Assert.Equal("Coleção Matrix", reloaded.Collections[0].Title);
        Assert.Single(reloaded.Collections[0].Items);
        Assert.Equal("en", reloaded.Settings.PreferredAudioLanguage);
        Assert.Equal(44, reloaded.Settings.SubtitleFontSize);
        Assert.True(reloaded.Settings.HideUnsafeTizenStreams);
        Assert.True(reloaded.Settings.ForceLocalProxy);
        Assert.True(reloaded.Settings.AutoPlayBestSource);
        Assert.True(reloaded.Settings.SubtitleBold);
        Assert.Equal(15, reloaded.Settings.SubtitleBottomOffset);
        Assert.Equal(3, reloaded.Settings.PreferredAspectModeIndex);
        Assert.Equal(1.25f, reloaded.Settings.DefaultPlaybackSpeed);
        Assert.False(reloaded.Settings.OsdClockEnabled);
        Assert.False(reloaded.Settings.PauseOverlayEnabled);
        Assert.Equal("crimson", reloaded.Settings.AccentTheme);
    }

    [Fact]
    public void UpdateDeferred_Updates_Memory_Immediately_And_Flush_Persists_To_Disk()
    {
        var store = new LocalStateStore(_tempDir);
        store.UpdateDeferred(s => s with
        {
            WatchProgress = new List<WatchProgressEntry>
            {
                new()
                {
                    ProgressKey = "tt1111111_s1e2",
                    ContentId = "tt1111111",
                    ContentType = "series",
                    Name = "Série Teste",
                    Season = 1,
                    Episode = 2,
                    PositionMs = 120_000,
                    DurationMs = 2_400_000,
                    LastWatchedMs = 1_700_000_000_000
                }
            }
        });

        Assert.Single(store.Current.WatchProgress);
        Assert.Equal(120_000, store.Current.WatchProgress[0].PositionMs);

        store.Flush();

        var reloaded = new LocalStateStore(_tempDir).Current;
        Assert.Single(reloaded.WatchProgress);
        Assert.Equal("tt1111111_s1e2", reloaded.WatchProgress[0].ProgressKey);
        Assert.Equal(120_000, reloaded.WatchProgress[0].PositionMs);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
