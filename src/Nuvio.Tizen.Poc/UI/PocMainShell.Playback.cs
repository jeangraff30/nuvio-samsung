using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Core.Storage;
using Nuvio.Tizen.Poc.Player;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Core.Tracking;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) inspired DALi coordinator for Nuvio TV (v1.2.0) on Samsung Tizen 9 & 10:
/// - Startup flow: "Quem está assistindo?" profile picker when signed in, or Login-by-Choice onboarding when signed out
/// - Floating frosted-glass left sidebar drawer + floating top-left navigation pill over full-bleed Hero
/// - Hardware-accelerated 4K playback + Chapters + Next Episode Preloading + Post-Play Movie Recommendations
/// </summary>
public sealed partial class PocMainShell
{

    private void LaunchEmulatorPreviewForSelection(
        MetaDetail meta,
        EpisodeItem? ep,
        AddonStreamItem? chosenStream = null,
        TrailerVideoItem? trailer = null)
    {
        _currentMeta = meta;
        _currentEpisode = ep;
        _nextEpisode = ep is not null ? FindNextEpisode(meta, ep) : null;

        bool isTrailer = trailer is not null;
        bool isSeries = ep is not null;

        var streams = isTrailer
            ? new List<AddonStreamItem>()
            : (_currentStreams.Count > 0
                ? _currentStreams.ToList()
                : BuildEmulatorPreviewStreams(meta, ep));
        if (chosenStream is not null && !streams.Contains(chosenStream))
        {
            streams.Insert(0, chosenStream);
        }
        _currentStreams = streams;

        var activeStream = chosenStream ?? streams.FirstOrDefault();
        var state = _store.Current;
        var settings = state.Settings;
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;

        string displayTitle = isTrailer
            ? (!string.IsNullOrWhiteSpace(trailer!.Name) ? trailer.Name : meta.Name)
            : meta.Name;
        string? epSubtitle = isTrailer
            ? "Trailer"
            : (isSeries
                ? $"T{ep!.Season}, E{ep.Episode} · {(string.IsNullOrWhiteSpace(ep.Title) ? $"Episódio {ep.Episode}" : ep.Title)}"
                : (!string.IsNullOrWhiteSpace(meta.ReleaseInfo) ? $"Filme · {meta.ReleaseInfo}" : "Filme"));

        var backdropUrl = !string.IsNullOrWhiteSpace(meta.Background)
            ? meta.Background
            : (ep is not null && !string.IsNullOrWhiteSpace(ep.Thumbnail)
                ? ep.Thumbnail
                : (trailer is not null && !string.IsNullOrWhiteSpace(trailer.ThumbnailUrl) ? trailer.ThumbnailUrl : meta.Poster));

        var req = new StreamPlaybackRequest
        {
            Title = displayTitle,
            EpisodeSubtitle = epSubtitle,
            Overview = isTrailer ? meta.Description : (ep?.Overview ?? meta.Description),
            ReleaseYear = meta.ReleaseInfo,
            Certification = meta.Certification,
            Genres = meta.Genres,
            Cast = meta.Cast,
            CastMembers = meta.CastMembers,
            BackdropUrl = backdropUrl,
            LogoUrl = meta.Logo,
            PosterUrl = meta.Poster,
            ContentId = contentId,
            ContentType = meta.Type,
            Season = ep?.Season,
            Episode = ep?.Episode,
            IsTrailer = isTrailer,
            Url = activeStream?.Url ?? "https://preview.local/emulator",
            StreamAddonName = isTrailer ? "YouTube InnerTube" : (activeStream?.AddonName ?? "Preview Emulador"),
            StreamName = isTrailer ? "HLS HD" : (activeStream?.Name ?? "4K UHD · HDR10"),
            StreamDescription = activeStream?.DisplayTitle,
            PreferredAudioLanguage = string.IsNullOrWhiteSpace(settings.PreferredAudioLanguage) ? "pt" : settings.PreferredAudioLanguage,
            PreferredSubtitleLanguage = string.IsNullOrWhiteSpace(settings.PreferredSubtitleLanguage) ? "pt" : settings.PreferredSubtitleLanguage,
            SubtitleFontSize = settings.SubtitleFontSize,
            SubtitleColorHex = settings.SubtitleColorHex,
            SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
            SubtitleBold = settings.SubtitleBold,
            SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
            SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
            SubtitleTextOpacity = settings.SubtitleTextOpacity,
            SubtitleBottomOffset = settings.SubtitleBottomOffset
        };

        var audioTracks = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "eng", Label = "Original: Inglês", DisplayName = "Original: Inglês", ChannelBadge = "5.1", IsOriginal = true },
            new() { Index = 1, Language = "eng", Label = "Inglês", DisplayName = "Inglês", ChannelBadge = "5.1", IsAudioDescription = true },
            new() { Index = 2, Language = "pt-br", Label = "Português (Brasil)", DisplayName = "Português (Brasil)", ChannelBadge = "5.1" },
            new() { Index = 3, Language = "pt-br", Label = "Português (Brasil)", DisplayName = "Português (Brasil)", ChannelBadge = "2.0", IsAudioDescription = true },
            new() { Index = 4, Language = "jpn", Label = "Japonês", DisplayName = "Japonês", ChannelBadge = "2.0" },
            new() { Index = 5, Language = "deu", Label = "Alemão", DisplayName = "Alemão", ChannelBadge = "5.1" }
        };

        var embeddedSubs = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "pt-br", Label = "Português (Brasil) [Forced]", DisplayName = "Português (Brasil)", IsForced = true },
            new() { Index = 1, Language = "pt-br", Label = "Português (Brasil)", DisplayName = "Português (Brasil)" },
            new() { Index = 2, Language = "eng", Label = "Inglês [CC]", DisplayName = "Inglês" },
            new() { Index = 3, Language = "spa", Label = "Espanhol", DisplayName = "Espanhol" },
            new() { Index = 4, Language = "jpn", Label = "Japonês", DisplayName = "Japonês" }
        };

        var externalSubs = _cachedSubtitles.Count > 0
            ? _cachedSubtitles.ToList()
            : new List<ExternalSubtitleItem>
            {
                new() { Id = "ext-pt-forced", Lang = "pt-BR", Label = "Português (Brasil) Forced", Url = "https://opensubtitles.local/pt-forced.srt" },
                new() { Id = "ext-pt", Lang = "pt-BR", Label = "Português (Brasil)", Url = "https://opensubtitles.local/pt.srt" },
                new() { Id = "ext-en", Lang = "en", Label = "Inglês SDH", Url = "https://opensubtitles.local/en-sdh.srt" }
            };

        long durationMs = EstimatePreviewDurationMs(meta, ep, isTrailer);
        var progKey = WatchProgressEntry.BuildProgressKey(contentId, ep?.Season, ep?.Episode);
        var existingProg = state.WatchProgress.FirstOrDefault(w =>
            string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase));
        long initialPosMs = existingProg is { IsCompleted: false, PositionMs: > 5_000 }
            ? Math.Min(existingProg.PositionMs, Math.Max(0, durationMs - 30_000))
            : (isTrailer ? 7_000L : 18_000L);

        var epWatched = state.WatchedItems
            .Where(w => w.Season is > 0 && w.Episode is > 0 &&
                (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) || w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(w => $"{meta.Id}:{w.Season}:{w.Episode}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var continueWatching = state.WatchProgress.Count > 0
            ? (IReadOnlyList<WatchProgressEntry>)state.WatchProgress
            : new List<WatchProgressEntry>
            {
                new()
                {
                    ProgressKey = progKey,
                    ContentId = contentId,
                    ContentType = meta.Type,
                    Name = meta.Name,
                    Poster = meta.Poster,
                    Backdrop = backdropUrl,
                    Logo = meta.Logo,
                    Season = ep?.Season,
                    Episode = ep?.Episode,
                    EpisodeTitle = ep?.Title,
                    PositionMs = initialPosMs,
                    DurationMs = durationMs,
                    LastWatchedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }
            };

        if (_streamPopup.IsOpen) _streamPopup.Close(notifyCaller: false);
        DismissSplashIfVisible();
        _activePlaybackRequest = req;
        _dashboardContainer.Hide();
        _player.EnterEmulatorPreview(req, audioTracks, selectedAudioIdx: 2, embeddedSubs, externalSubs, initialPositionMs: initialPosMs, durationMs: durationMs);
        _playerOverlay.EnterEmulatorPreviewUi(req, streams, meta, ep, _nextEpisode, epWatched, settings, continueWatching, state.WatchedItems);
    }

    private static List<AddonStreamItem> BuildEmulatorPreviewStreams(MetaDetail meta, EpisodeItem? ep)
    {
        var cleanTitle = meta.Name.Replace(' ', '.');
        var tag = ep is not null ? $".S{ep.Season:00}E{ep.Episode:00}" : (string.IsNullOrWhiteSpace(meta.ReleaseInfo) ? string.Empty : $".{meta.ReleaseInfo}");
        return new List<AddonStreamItem>
        {
            new() { AddonName = "Torrentio · RD+", Name = "4K UHD · HDR10", Title = $"{cleanTitle}{tag}.2160p.DDP5.1.Atmos · 18,4 GB", Url = "https://preview.local/4k-1" },
            new() { AddonName = "Comet · TorBox", Name = "4K UHD · DV", Title = $"{cleanTitle}{tag}.2160p.HEVC.5.1 · 14,2 GB", Url = "https://preview.local/4k-2" },
            new() { AddonName = "MediaFusion · RD+", Name = "1080p · Dual", Title = $"{cleanTitle}{tag}.1080p.WEB-DL.Dual.5.1 · 4,8 GB", Url = "https://preview.local/1080-1" },
            new() { AddonName = "Brazuca · Direct", Name = "1080p · Dublado", Title = $"{cleanTitle}{tag}.1080p.PT-BR · 3,1 GB", Url = "https://preview.local/1080-2" }
        };
    }

    private static long EstimatePreviewDurationMs(MetaDetail meta, EpisodeItem? ep, bool isTrailer)
    {
        if (isTrailer) return 138_000L;
        if (ep?.RuntimeMinutes is > 0) return ep.RuntimeMinutes.Value * 60_000L;
        if (!string.IsNullOrWhiteSpace(meta.Runtime))
        {
            var digits = new string(meta.Runtime.TakeWhile(c => char.IsDigit(c) || c == ' ').Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out int mins) && mins > 0) return mins * 60_000L;
        }
        return meta.Type.Equals("movie", StringComparison.OrdinalIgnoreCase) ? 118 * 60_000L : 48 * 60_000L;
    }

    public void HandleMediaPlayPause(string mode = "toggle")
    {
        if (!_player.IsInPlaybackMode) return;

        long now = Environment.TickCount64;
        if (now - _lastMediaToggleTicks < 350)
        {
            return;
        }
        _lastMediaToggleTicks = now;

        // Se estiver no modo contínuo 1x..5x, Play/PlayPause confirma e retoma; Pause confirma pausado
        if (_playerOverlay.IsShuttleScrubbing)
        {
            _playerOverlay.CommitScrub(resumePlayback: mode != "pause");
            return;
        }
        if (_playerOverlay.IsScrubbing)
        {
            _playerOverlay.CommitScrub(resumePlayback: false);
        }

        bool wasPlaying = _player.IsPlaying;
        bool wasPaused = _player.IsPaused;

        if (mode == "play" && wasPlaying)
        {
            _playerOverlay.TouchInteraction();
            return;
        }
        if (mode == "pause" && wasPaused)
        {
            _playerOverlay.TouchInteraction();
            return;
        }

        if (mode == "play") _player.Resume();
        else if (mode == "pause") _player.Pause();
        else _player.TogglePlayPause();

        _playerOverlay.TouchInteraction();
    }

    public void HandlePlaybackQuickSeek(int baseDeltaMs)
    {
        if (!_player.IsInPlaybackMode || baseDeltaMs == 0) return;
        int dir = baseDeltaMs > 0 ? 1 : -1;
        int tapStepMs = Math.Abs(baseDeltaMs) >= 15_000 ? Math.Abs(baseDeltaMs) : 10_000;
        _playerOverlay.HandleSeekKeyDown(dir, tapStepMs);
    }

    public void HandlePlaybackSeekKeyUp()
    {
        if (!_player.IsInPlaybackMode) return;
        _playerOverlay.HandleSeekKeyUp();
    }

    public void StartStream(StreamPlaybackRequest request)
    {
        DismissSplashIfVisible();
        var s = _store.Current.Settings;
        var enrichedReq = request with
        {
            UseProxy = request.UseProxy || s.ForceLocalProxy,
            PreferredAudioLanguage = string.IsNullOrWhiteSpace(request.PreferredAudioLanguage) ? s.PreferredAudioLanguage : request.PreferredAudioLanguage,
            PreferredSubtitleLanguage = string.IsNullOrWhiteSpace(request.PreferredSubtitleLanguage) ? s.PreferredSubtitleLanguage : request.PreferredSubtitleLanguage,
            SubtitleFontSize = s.SubtitleFontSize,
            SubtitleColorHex = s.SubtitleColorHex,
            SubtitleBackgroundAlpha = s.SubtitleBackgroundAlpha,
            SubtitleBold = s.SubtitleBold,
            SubtitleOutlineEnabled = s.SubtitleOutlineEnabled,
            SubtitleOutlineColorHex = s.SubtitleOutlineColorHex,
            SubtitleTextOpacity = s.SubtitleTextOpacity,
            SubtitleBottomOffset = s.SubtitleBottomOffset,
            PlaybackSpeed = s.DefaultPlaybackSpeed,
            AspectModeIndex = s.PreferredAspectModeIndex
        };

        long playGen = Interlocked.Increment(ref _playbackGeneration);
        _activePlaybackRequest = enrichedReq;
        SetStatusMessage($"Abrindo stream: {enrichedReq.Title}...");
        _ = _player.PlayAsync(enrichedReq);

        // Em paridade com ParentalGuideRepository do Android: busca descritores reais do IMDb sem bloquear o player
        var imdbForGuide = !string.IsNullOrWhiteSpace(_currentMeta?.ImdbId) ? _currentMeta!.ImdbId : enrichedReq.ContentId;
        if (!enrichedReq.IsTrailer && !string.IsNullOrWhiteSpace(imdbForGuide) && imdbForGuide!.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(async () =>
            {
                var info = await _parentalGuide.GetParentalGuideAsync(imdbForGuide).ConfigureAwait(false);
                if (info is null || Interlocked.Read(ref _playbackGeneration) != playGen) return;
                var descriptors = info.ToLocalizedDescriptors(3);
                if (descriptors.Count > 0)
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        if (Interlocked.Read(ref _playbackGeneration) == playGen && _player.IsInPlaybackMode)
                        {
                            _playerOverlay.SetParentalGuideDescriptors(descriptors);
                        }
                    });
                }
            });
        }
    }

    public void HandleLanCommand(LanCommandRequest cmd)
    {
        switch (cmd.Command.ToLowerInvariant())
        {
            case "play_pause":
                HandleMediaPlayPause();
                break;
            case "seek_forward":
                _player.SeekByMs(30_000);
                _playerOverlay.HandleQuickSeekFeedback(30_000);
                break;
            case "seek_backward":
                _player.SeekByMs(-30_000);
                _playerOverlay.HandleQuickSeekFeedback(-30_000);
                break;
            case "cycle_audio":
                _playerOverlay.ShowHud();
                _player.CycleAudioTrack();
                break;
            case "cycle_subtitle":
                _playerOverlay.ShowHud();
                _player.CycleSubtitleTrack();
                break;
            case "cycle_aspect":
                _playerOverlay.ShowHud();
                _player.CycleDisplayMode();
                break;
            case "replay_splash":
                ReplaySplash();
                break;
            case "stop":
                _ = _player.StopAsync();
                break;
        }
    }

    private async Task OpenDirectMovieStreamsAsync(CatalogItem item, bool forceManualPicker = false, EpisodeItem? episode = null)
    {
        StopInlineHeroTrailer();
        string lookupId = item.Id;
        if (TmdbMetadataClient.TryParseTmdbNumericId(item.Id, out int tmdbId) && _tmdb.IsConfigured)
        {
            lookupId = await _tmdb.ResolveImdbIdAsync(item.Type, tmdbId).ConfigureAwait(false) ?? item.Id;
        }

        var meta = new MetaDetail
        {
            Id = lookupId,
            ImdbId = lookupId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? lookupId : null,
            Type = item.Type,
            Name = item.Name,
            Poster = item.Poster,
            Background = item.Background,
            Logo = item.Logo,
            Description = item.Description,
            ReleaseInfo = item.ReleaseInfo,
            ImdbRating = item.ImdbRating,
            Genres = item.Genres,
            AddonBaseUrl = item.AddonBaseUrl
        };

        if (_store.Current.Settings.EnrichMetadataWithTmdbPtBr && _tmdb.IsConfigured)
        {
            meta = await _tmdb.EnrichMetaAsync(meta, "pt-BR").ConfigureAwait(false);
        }

        _currentMeta = meta;
        if (_activeScreen is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies
            or ActiveScreen.Discover or ActiveScreen.Collections or ActiveScreen.Search
            or ActiveScreen.Library or ActiveScreen.SeeAll)
        {
            _originBeforeDetail = _activeScreen;
        }
        await OpenStreamPickerAsync(meta, episode, forceManualPicker).ConfigureAwait(false);
    }

    private void FadeToBlackForPlayback(string message)
    {
        _ = message;
        UiThreadDispatcher.Post(() =>
        {
            try
            {
                bool alreadyVisible = _playTransitionCurtain.Visibility && _playTransitionCurtain.Opacity > 0.9f;
                if (alreadyVisible)
                {
                    _playTransitionCurtain.RaiseToTop();
                    if (_playTransitionSpinnerAnim is null)
                    {
                        _playTransitionSpinnerAnim = PlayerLoadingOverlay.StartSpinnerRotation(_playTransitionSpinner);
                    }
                    return;
                }

                _playTransitionCurtain.Opacity = 0f;
                _playTransitionCurtain.Show();
                _playTransitionCurtain.RaiseToTop();

                var oldSpin = _playTransitionSpinnerAnim;
                _playTransitionSpinnerAnim = null;
                try { oldSpin?.Stop(); oldSpin?.Dispose(); } catch { }
                _playTransitionSpinnerAnim = PlayerLoadingOverlay.StartSpinnerRotation(_playTransitionSpinner);

                var oldFade = _playTransitionAnim;
                _playTransitionAnim = null;
                try { oldFade?.Stop(); oldFade?.Dispose(); } catch { }

                _playTransitionAnim = new Animation(360)
                {
                    DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseInOutSine)
                };
                _playTransitionAnim.AnimateTo(_playTransitionCurtain, "Opacity", 1.0f);
                _playTransitionAnim.Play();
            }
            catch
            {
                _playTransitionCurtain.Opacity = 1.0f;
                _playTransitionCurtain.Show();
            }
        });
    }

    private void HidePlayTransitionCurtain() =>
        UiThreadDispatcher.Post(HidePlayTransitionCurtainImmediate);

    private void HidePlayTransitionCurtainImmediate()
    {
        var oldFade = _playTransitionAnim;
        _playTransitionAnim = null;
        try { oldFade?.Stop(); oldFade?.Dispose(); } catch { }

        var oldSpin = _playTransitionSpinnerAnim;
        _playTransitionSpinnerAnim = null;
        try { oldSpin?.Stop(); oldSpin?.Dispose(); } catch { }

        _playTransitionCurtain.Opacity = 0f;
        _playTransitionCurtain.Hide();
    }

    private static string ExtractQualityHint(AddonStreamItem stream)
    {
        var raw = $"{stream.Name} {stream.DisplayTitle}".ToUpperInvariant();
        if (raw.Contains("2160") || raw.Contains("4K") || raw.Contains("UHD")) return "4K";
        if (raw.Contains("1080")) return "1080p";
        if (raw.Contains("720")) return "720p";
        return string.Empty;
    }

    private List<AddonStreamItem> OrderStreamsWithRememberedPreference(
        IEnumerable<AddonStreamItem> streams,
        EpisodeItem? episode,
        bool hasDebrid,
        AppUserSettings settings,
        string? expectedTitle = null,
        string? contentId = null)
    {
        var list = streams.ToList();
        if (settings.HideUnsafeTizenStreams)
        {
            var safeOnly = list.Where(s => s.Compatibility.IsSafe).ToList();
            if (safeOnly.Count > 0) list = safeOnly;
        }

        var consensusTokens = Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.BuildBatchTitleConsensusTokens(list, expectedTitle);
        bool sameContentForBinge = !string.IsNullOrWhiteSpace(contentId) &&
            string.Equals(_lastBingeContentId, contentId, StringComparison.OrdinalIgnoreCase);
        var lastBingeGroup = sameContentForBinge ? (settings.LastStreamBingeGroup?.Trim() ?? string.Empty) : string.Empty;
        var lastAddon = settings.LastStreamAddonName?.Trim() ?? string.Empty;
        var lastQuality = settings.LastStreamQualityHint?.Trim() ?? string.Empty;
        var prefLang = settings.PreferredAudioLanguage;

        return list
            .OrderBy(s => Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.IsLikelyWrongSeriesOrMovie(s, consensusTokens) ? 1 : 0)
            .ThenBy(s => episode is not null && Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateStream(s, episode.Season, episode.Episode).Kind == Nuvio.Tizen.Core.Streams.EpisodeMatchKind.Mismatch ? 1 : 0)
            .ThenByDescending(s => s.Compatibility.IsSafe)
            .ThenByDescending(s => s.IsDirectHttp || (s.HasTorrentReference && hasDebrid))
            .ThenBy(s => Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateLanguageTier(s, prefLang))
            .ThenByDescending(s => !string.IsNullOrEmpty(lastBingeGroup) && string.Equals(s.BingeGroup?.Trim(), lastBingeGroup, StringComparison.OrdinalIgnoreCase))
            .ThenBy(s =>
            {
                if (episode is null) return 0;
                var eval = Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateStream(s, episode.Season, episode.Episode);
                return eval.Kind switch
                {
                    Nuvio.Tizen.Core.Streams.EpisodeMatchKind.Match => 0,
                    Nuvio.Tizen.Core.Streams.EpisodeMatchKind.Pack => 1,
                    Nuvio.Tizen.Core.Streams.EpisodeMatchKind.Unknown => 2,
                    _ => 3
                };
            })
            .ThenByDescending(s => !string.IsNullOrEmpty(lastAddon) && string.Equals(s.AddonName, lastAddon, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => !string.IsNullOrEmpty(lastQuality) && string.Equals(ExtractQualityHint(s), lastQuality, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(s => s.IsDirectHttp)
            .ToList();
    }

    /// <summary>
    /// Filtra candidatos de Auto-Play e Failover para nunca pular para outra série, episódio errado ou dublagem estrangeira (ex.: russo)
    /// quando existem fontes válidas no lote.
    /// </summary>
    private static List<AddonStreamItem> BuildSafeFailoverCandidates(
        List<AddonStreamItem> ordered,
        EpisodeItem? episode,
        string? expectedTitle,
        string? preferredAudioLang)
    {
        if (ordered.Count <= 1) return ordered;
        var consensus = Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.BuildBatchTitleConsensusTokens(ordered, expectedTitle);
        var clean = ordered.Where(s =>
        {
            if (Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.IsLikelyWrongSeriesOrMovie(s, consensus)) return false;
            if (episode is not null &&
                Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateStream(s, episode.Season, episode.Episode).Kind == Nuvio.Tizen.Core.Streams.EpisodeMatchKind.Mismatch)
            {
                return false;
            }
            if (Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateLanguageTier(s, preferredAudioLang) >= 3) return false;
            return true;
        }).ToList();

        return clean.Count > 0 ? clean : ordered;
    }

    private async Task OpenStreamPickerAsync(MetaDetail meta, EpisodeItem? episode, bool forceManualPicker = false)
    {
        var prev = Interlocked.Exchange(ref _streamCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var ct = _streamCts!.Token;

        _currentMeta = meta;
        _currentEpisode = episode;
        _nextEpisode = FindNextEpisode(meta, episode);
        ResetNextEpisodePreloadState();
        _cachedSubtitles = new List<ExternalSubtitleItem>();
        _currentStreams = Array.Empty<AddonStreamItem>();
        _failoverCandidates = new List<AddonStreamItem>();
        _failoverIndex = 0;
        _failoverAttempts = 0;
        _isFailoverBatchActive = false;

        var streamBaseId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var videoId = episode is not null
            ? (!string.IsNullOrWhiteSpace(episode.Id) ? episode.Id : $"{streamBaseId}:{episode.Season}:{episode.Episode}")
            : streamBaseId;

        var title = episode is not null
            ? $"{meta.Name} — S{episode.Season:00}E{episode.Episode:00}"
            : meta.Name;
        _activeStreamTitle = title;

        if (_isEmulator)
        {
            UiThreadDispatcher.Post(() => LaunchEmulatorPreviewForSelection(meta, episode));
            return;
        }

        var settings = _store.Current.Settings;
        bool autoPlay = !forceManualPicker && settings.AutoPlayBestSource;
        NuvioDiagnosticsLog.Write("PLAYER", $"Abrindo fontes: {title} ({videoId}, autoPlay={autoPlay})");
        if (autoPlay)
        {
            FadeToBlackForPlayback($"Carregando {title}...");
        }
        else
        {
            UiThreadDispatcher.Post(() => _streamPopup.OpenLoading(title));
        }

        try
        {
            var manifests = await EnsureManifestsLoadedAsync(ct).ConfigureAwait(false);

            var debridKeys = _store.Current.DebridKeys;
            bool hasDebrid = !string.IsNullOrWhiteSpace(debridKeys.RealDebridApiKey) ||
                             !string.IsNullOrWhiteSpace(debridKeys.TorboxApiKey) ||
                             !string.IsNullOrWhiteSpace(debridKeys.PremiumizeApiKey);

            // Busca de legendas (incluindo fallback OpenSubtitles) 100% fora do caminho crítico de abertura do stream
            _ = Task.Run(async () =>
            {
                try
                {
                    var subtitleAddons = manifests.ToList();
                    if (!subtitleAddons.Any(m => m.SupportsSubtitles(meta.Type)))
                    {
                        var openSub = await SafeFetchManifestAsync(OpenSubtitlesBaseUrl, ct).ConfigureAwait(false);
                        if (openSub is not null) subtitleAddons.Add(openSub);
                    }
                    var subs = await _addons.FetchSubtitlesAsync(subtitleAddons, meta.Type, videoId, ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested)
                    {
                        _cachedSubtitles = subs;
                        UiThreadDispatcher.Post(() => _streamPopup.SetSubtitlesSummary(_cachedSubtitles.Count));
                    }
                }
                catch { }
            }, ct);

            // StreamSearchSessionCache (10 min) + reaproveitamento de prefetch em voo (in-flight)
            var cacheKey = StreamSearchSessionCache.BuildKey(meta.Type, videoId, manifests, debridKeys);
            IReadOnlyList<AddonStreamItem>? readyStreams = null;
            if (_streamSessionCache.TryGet(cacheKey, out var cachedStreams))
            {
                readyStreams = cachedStreams;
            }
            else
            {
                var inFlight = TryGetInFlightPrefetchTask(cacheKey);
                if (inFlight is not null)
                {
                    NuvioDiagnosticsLog.Write("PLAYER", $"Prefetch in-flight reaproveitado ({videoId})");
                    try
                    {
                        var fetched = await inFlight.WaitAsync(ct).ConfigureAwait(false);
                        if (fetched is { Count: > 0 })
                        {
                            _streamSessionCache.Set(cacheKey, fetched);
                            readyStreams = fetched;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Fallback abaixo dispara busca normal
                    }
                }
                else
                {
                    CancelDetailStreamPrefetch(keepCacheKey: cacheKey);
                }
            }

            if (readyStreams is { Count: > 0 })
            {
                var cachedOrdered = OrderStreamsWithRememberedPreference(readyStreams, episode, hasDebrid, settings, meta.Name, streamBaseId);
                var cachedSafe = BuildSafeFailoverCandidates(cachedOrdered, episode, meta.Name, settings.PreferredAudioLanguage);
                _currentStreams = cachedOrdered;
                _failoverCandidates = cachedSafe;
                _failoverIndex = 0;
                _failoverAttempts = 0;
                _isFailoverBatchActive = cachedSafe.Count > 1;
                if (autoPlay && cachedSafe.Count > 0)
                {
                    await ResolveAndPlayStreamAsync(cachedSafe[0]).ConfigureAwait(false);
                    return;
                }
                var failedSnapshot = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);
                UiThreadDispatcher.Post(() =>
                {
                    if (!_streamPopup.IsOpen) _streamPopup.OpenLoading(title);
                    _streamPopup.SetFailedStreamKeys(failedSnapshot);
                    _streamPopup.BindStreams(cachedOrdered, episode?.Season, episode?.Episode);
                });
                return;
            }

            if (autoPlay)
            {
                // Early-Start com deadline curto (700ms): inicia assim que o 1º addon bom responde
                // (priorizando priorityBingeGroup do mesmo título e último provedor, ignorando dublagens estrangeiras),
                // enquanto addons lentos terminam em background!
                var progressiveBag = new System.Collections.Concurrent.ConcurrentBag<AddonStreamItem>();
                var firstPlayableTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool sameContentBinge = string.Equals(_lastBingeContentId, streamBaseId, StringComparison.OrdinalIgnoreCase);
                var preferredBinge = sameContentBinge ? (settings.LastStreamBingeGroup?.Trim() ?? string.Empty) : string.Empty;
                var preferredAddon = settings.LastStreamAddonName?.Trim() ?? string.Empty;
                var preferredHitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var fullFetchTask = _addons.FetchStreamsProgressiveAsync(
                    manifests, meta.Type, videoId, debridKeys,
                    chunk =>
                    {
                        foreach (var s in chunk) progressiveBag.Add(s);
                        if (chunk.Any(s => (s.IsDirectHttp || (s.HasTorrentReference && hasDebrid)) &&
                                           Nuvio.Tizen.Core.Streams.StreamEpisodeMatcher.EvaluateLanguageTier(s, settings.PreferredAudioLanguage) < 3))
                        {
                            firstPlayableTcs.TrySetResult(true);
                            bool matchedBinge = !string.IsNullOrEmpty(preferredBinge) && chunk.Any(s => string.Equals(s.BingeGroup?.Trim(), preferredBinge, StringComparison.OrdinalIgnoreCase));
                            bool matchedAddon = !string.IsNullOrEmpty(preferredAddon) && chunk.Any(s => string.Equals(s.AddonName, preferredAddon, StringComparison.OrdinalIgnoreCase));
                            if (matchedBinge || (string.IsNullOrEmpty(preferredBinge) && matchedAddon))
                            {
                                preferredHitTcs.TrySetResult(true);
                            }
                        }
                    }, ct);

                var winner = await Task.WhenAny(firstPlayableTcs.Task, fullFetchTask).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (winner == firstPlayableTcs.Task && !fullFetchTask.IsCompleted)
                {
                    bool hasPref = !string.IsNullOrEmpty(preferredBinge) || !string.IsNullOrEmpty(preferredAddon);
                    if (hasPref && !preferredHitTcs.Task.IsCompleted)
                    {
                        await Task.WhenAny(preferredHitTcs.Task, fullFetchTask, Task.Delay(700, ct)).ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.WhenAny(fullFetchTask, Task.Delay(250, ct)).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                }

                var initialList = fullFetchTask.IsCompletedSuccessfully ? fullFetchTask.Result : progressiveBag.ToList();
                var orderedNow = OrderStreamsWithRememberedPreference(initialList, episode, hasDebrid, settings, meta.Name, streamBaseId);
                if (orderedNow.Count == 0 && !fullFetchTask.IsCompleted)
                {
                    var allStreams = await fullFetchTask.ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    orderedNow = OrderStreamsWithRememberedPreference(allStreams, episode, hasDebrid, settings, meta.Name, streamBaseId);
                }
                var safeNow = BuildSafeFailoverCandidates(orderedNow, episode, meta.Name, settings.PreferredAudioLanguage);

                _currentStreams = orderedNow;
                _failoverCandidates = safeNow;
                _failoverIndex = 0;
                _failoverAttempts = 0;
                _isFailoverBatchActive = safeNow.Count > 1;

                // Continua coletando os addons restantes em background para o cache de sessão e menu de fontes do player
                _ = fullFetchTask.ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || ct.IsCancellationRequested) return;
                    if (t.Result.Count > 0) _streamSessionCache.Set(cacheKey, t.Result);
                    var fullOrdered = OrderStreamsWithRememberedPreference(t.Result, episode, hasDebrid, _store.Current.Settings, meta.Name, streamBaseId);
                    if (fullOrdered.Count > _currentStreams.Count)
                    {
                        _currentStreams = fullOrdered;
                        _failoverCandidates = BuildSafeFailoverCandidates(fullOrdered, episode, meta.Name, _store.Current.Settings.PreferredAudioLanguage);
                        UiThreadDispatcher.Post(() => _playerOverlay.UpdateStreamsInPlace(fullOrdered));
                    }
                }, TaskScheduler.Default);

                if (safeNow.Count > 0)
                {
                    await ResolveAndPlayStreamAsync(safeNow[0]).ConfigureAwait(false);
                    return;
                }

                HidePlayTransitionCurtain();
                UiThreadDispatcher.Post(() =>
                {
                    _streamPopup.OpenLoading(title);
                    _streamPopup.BindStreams(orderedNow, episode?.Season, episode?.Episode);
                });
                return;
            }

            // Modo manual com retorno progressivo por addon: mostra as fontes + status online/offline conforme cada addon responde!
            var manualBag = new System.Collections.Concurrent.ConcurrentBag<AddonStreamItem>();
            var statusBag = new System.Collections.Concurrent.ConcurrentBag<StremioAddonClient.AddonStreamFetchStatus>();
            var failedKeysSnapshot = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);
            UiThreadDispatcher.Post(() => _streamPopup.SetFailedStreamKeys(failedKeysSnapshot));

            var streams = await _addons.FetchStreamsProgressiveAsync(
                manifests, meta.Type, videoId, debridKeys,
                chunk =>
                {
                    if (ct.IsCancellationRequested) return;
                    foreach (var s in chunk) manualBag.Add(s);
                    var partialOrdered = OrderStreamsWithRememberedPreference(manualBag.ToList(), episode, hasDebrid, settings, meta.Name, streamBaseId);
                    _currentStreams = partialOrdered;
                    _failoverCandidates = BuildSafeFailoverCandidates(partialOrdered, episode, meta.Name, settings.PreferredAudioLanguage);
                    var snapStatuses = statusBag.ToList();
                    UiThreadDispatcher.Post(() =>
                    {
                        if (ct.IsCancellationRequested || !_streamPopup.IsOpen) return;
                        _streamPopup.SetAddonStatuses(snapStatuses);
                        _streamPopup.BindStreams(partialOrdered, episode?.Season, episode?.Episode);
                    });
                },
                ct,
                status =>
                {
                    if (ct.IsCancellationRequested) return;
                    statusBag.Add(status);
                    var snapStatuses = statusBag.ToList();
                    UiThreadDispatcher.Post(() =>
                    {
                        if (ct.IsCancellationRequested || !_streamPopup.IsOpen) return;
                        _streamPopup.SetAddonStatuses(snapStatuses);
                    });
                }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (streams.Count > 0) _streamSessionCache.Set(cacheKey, streams);

            var ordered = OrderStreamsWithRememberedPreference(streams, episode, hasDebrid, settings, meta.Name, streamBaseId);
            var safeOrdered = BuildSafeFailoverCandidates(ordered, episode, meta.Name, settings.PreferredAudioLanguage);
            _currentStreams = ordered;
            _failoverCandidates = safeOrdered;
            _failoverIndex = 0;
            _failoverAttempts = 0;
            _isFailoverBatchActive = safeOrdered.Count > 1;
            var finalStatuses = statusBag.ToList();
            var finalFailed = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);

            UiThreadDispatcher.Post(() =>
            {
                if (!_streamPopup.IsOpen) _streamPopup.OpenLoading(title);
                _streamPopup.SetFailedStreamKeys(finalFailed);
                _streamPopup.SetAddonStatuses(finalStatuses);
                _streamPopup.BindStreams(ordered, episode?.Season, episode?.Episode);
            });

            if (settings.DebridEnabled && hasDebrid && ordered.Count > 0)
            {
                _ = RunDebridCacheCheckAndPreResolveAsync(ordered, episode, settings, ct);
            }
        }
        catch (OperationCanceledException)
        {
            HidePlayTransitionCurtain();
        }
        catch (Exception ex)
        {
            HidePlayTransitionCurtain();
            UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus($"Erro ao buscar fontes: {ex.Message}"));
        }
    }

    private async Task RunDebridCacheCheckAndPreResolveAsync(
        IReadOnlyList<AddonStreamItem> streams,
        EpisodeItem? episode,
        AppUserSettings settings,
        CancellationToken ct)
    {
        try
        {
            var keys = _store.Current.DebridKeys;
            var working = streams.ToList();

            // 1. Batch cache check (TorBox / Premiumize) for raw infoHash/magnet streams (Android LocalDebridAvailabilityService parity)
            if (DirectDebridClient.SupportsBatchCacheCheck(keys, settings.PreferredDebridProvider))
            {
                var hashes = working
                    .Where(s => !s.IsDirectHttp && s.HasTorrentReference && s.DebridCacheVerified is null)
                    .Select(DirectDebridClient.ExtractNormalizedInfoHash)
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Select(h => h!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (hashes.Count > 0)
                {
                    var cachedMap = await _debrid.CheckCachedHashesAsync(hashes, keys, settings.PreferredDebridProvider, ct).ConfigureAwait(false);
                    if (cachedMap is not null && !ct.IsCancellationRequested)
                    {
                        bool changed = false;
                        for (int i = 0; i < working.Count; i++)
                        {
                            var st = working[i];
                            if (st.IsDirectHttp || !st.HasTorrentReference) continue;
                            var hash = DirectDebridClient.ExtractNormalizedInfoHash(st);
                            if (string.IsNullOrWhiteSpace(hash)) continue;

                            if (cachedMap.TryGetValue(hash!, out var hit))
                            {
                                working[i] = st with
                                {
                                    DebridCacheVerified = true,
                                    DebridCacheProvider = hit.ProviderName,
                                    VideoSize = st.VideoSize is > 0 ? st.VideoSize : hit.SizeBytes,
                                    Filename = !string.IsNullOrWhiteSpace(st.Filename) ? st.Filename : hit.Name
                                };
                                changed = true;
                            }
                            else
                            {
                                working[i] = st with { DebridCacheVerified = false };
                                changed = true;
                            }
                        }

                        if (changed)
                        {
                            _currentStreams = working;
                            UiThreadDispatcher.Post(() =>
                            {
                                if (!ct.IsCancellationRequested && _streamPopup.IsOpen)
                                {
                                    _streamPopup.BindStreams(working, episode?.Season, episode?.Episode, preserveFocus: true);
                                }
                            });
                        }
                    }
                }
            }

            // 2. Instant playback background pre-resolution (Android DirectDebridStreamPreparer parity)
            if (settings.DebridPreResolveLimit > 0 && !ct.IsCancellationRequested)
            {
                int prepared = await _debrid.PreResolveTopStreamsAsync(
                    working,
                    keys,
                    settings.PreferredDebridProvider,
                    settings.DebridPreResolveLimit,
                    episode?.Season,
                    episode?.Episode,
                    ct).ConfigureAwait(false);
                if (prepared > 0)
                {
                    NuvioDiagnosticsLog.Write("DEBRID", $"Pré-resolução instantânea pronta para {prepared} fonte(s)");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task ResolveAndPlayStreamAsync(AddonStreamItem stream)
    {
        if (_isEmulator && _currentMeta is not null)
        {
            UiThreadDispatcher.Post(() => LaunchEmulatorPreviewForSelection(_currentMeta, _currentEpisode, chosenStream: stream));
            return;
        }
        try
        {
            NuvioDiagnosticsLog.Write("PLAYER", $"Resolvendo fonte: {stream.AddonName} | {stream.Name} (direct={stream.IsDirectHttp}, torrent={stream.HasTorrentReference})");
            // Esmaecer para preto estilo Nuvio TV ao iniciar reprodução
            if (!_player.IsInPlaybackMode)
            {
                FadeToBlackForPlayback($"Iniciando {_activeStreamTitle}...");
            }

            // Lembrar última fonte escolhida + bingeGroup (persistido para priorizar mesmo provedor/bingeGroup no próximo episódio)
            var chosenAddon = stream.AddonName?.Trim() ?? string.Empty;
            var chosenQuality = ExtractQualityHint(stream);
            var chosenBinge = stream.BingeGroup?.Trim() ?? string.Empty;
            var activeContentId = _currentMeta is not null
                ? (!string.IsNullOrWhiteSpace(_currentMeta.ImdbId) ? _currentMeta.ImdbId! : _currentMeta.Id)
                : string.Empty;
            if (!string.IsNullOrEmpty(chosenBinge) && !string.IsNullOrEmpty(activeContentId))
            {
                _lastBingeContentId = activeContentId;
            }
            if (!string.IsNullOrEmpty(chosenAddon) || !string.IsNullOrEmpty(chosenBinge))
            {
                _store.Update(s => s with
                {
                    Settings = s.Settings with
                    {
                        LastStreamAddonName = chosenAddon,
                        LastStreamQualityHint = chosenQuality,
                        LastStreamBingeGroup = chosenBinge
                    }
                });
            }

            var allSubs = stream.Subtitles.Concat(_cachedSubtitles).Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
            var settings = _store.Current.Settings;
            var bestSub = SelectBestSubtitle(allSubs, settings.PreferredSubtitleLanguage);
            string finalUrl;

            if (stream.IsDirectHttp)
            {
                finalUrl = stream.Url!;
            }
            else if (stream.HasTorrentReference)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _streamPopup.SetResolvingStatus($"Resolvendo link Debrid ({stream.ClientResolveService ?? "auto"})...");
                    if (_player.IsInPlaybackMode)
                    {
                        _playerOverlay.SetLoadingStatusMessage($"Resolvendo Debrid ({stream.ClientResolveService ?? "auto"})...");
                    }
                });

                var keys = _store.Current.DebridKeys;
                var outcome = await _debrid.ResolveStreamAsync(
                    stream,
                    keys,
                    _currentEpisode?.Season,
                    _currentEpisode?.Episode,
                    preferredProvider: settings.PreferredDebridProvider,
                    enabled: settings.DebridEnabled).ConfigureAwait(false);

                if (!outcome.Success || string.IsNullOrWhiteSpace(outcome.Url))
                {
                    _failedStreamKeys[NuvioStreamPopupOverlay.BuildStreamFailureKey(stream)] = 1;
                    var err = $"Debrid falhou: {outcome.ErrorMessage ?? "sem URL"}";
                    if (await TryNextFailoverCandidateAsync(err).ConfigureAwait(false))
                    {
                        return;
                    }
                    HidePlayTransitionCurtain();
                    UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus(err));
                    return;
                }

                finalUrl = outcome.Url;
                UiThreadDispatcher.Post(() =>
                    _streamPopup.SetResolvingStatus($"Resolvido via {outcome.ProviderUsed ?? "Debrid"}. Iniciando player..."));
            }
            else
            {
                var err = "Este stream é P2P sem resolvedor Debrid configurado (ignorado nesta versão).";
                if (await TryNextFailoverCandidateAsync(err).ConfigureAwait(false))
                {
                    return;
                }
                HidePlayTransitionCurtain();
                UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus(err));
                return;
            }

            var contentId = !string.IsNullOrWhiteSpace(_currentMeta?.ImdbId)
                ? _currentMeta!.ImdbId!
                : (_currentMeta?.Id ?? _activeStreamTitle);
            var progKey = WatchProgressEntry.BuildProgressKey(contentId, _currentEpisode?.Season, _currentEpisode?.Episode);
            var existingProg = _store.Current.WatchProgress.FirstOrDefault(w =>
                string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase));
            long resumeMs = existingProg is { IsCompleted: false, PositionMs: > 10_000 } ? existingProg.PositionMs : 0;

            var videoId = _currentEpisode is not null
                ? (!string.IsNullOrWhiteSpace(_currentEpisode.Id) ? _currentEpisode.Id : $"{contentId}:{_currentEpisode.Season}:{_currentEpisode.Episode}")
                : contentId;

            bool needsProxy = settings.ForceLocalProxy || (stream.ProxyRequestHeaders is { Count: > 0 });

            var req = new StreamPlaybackRequest
            {
                Title = _currentMeta?.Name ?? _activeStreamTitle,
                EpisodeSubtitle = _currentEpisode is not null
                    ? $"S{_currentEpisode.Season:00}E{_currentEpisode.Episode:00} • {_currentEpisode.Title}"
                    : stream.AddonName,
                Overview = _currentEpisode?.Overview ?? _currentMeta?.Description,
                ReleaseYear = _currentMeta?.ReleaseInfo,
                Cast = _currentMeta?.Cast ?? new List<string>(),
                Url = finalUrl,
                SubtitleUrl = settings.PreferredSubtitleLanguage == "off" ? null : bestSub?.Url,
                AvailableSubtitles = allSubs,
                Headers = stream.ProxyRequestHeaders ?? new Dictionary<string, string>(),
                UseProxy = needsProxy,
                AllowProxyFallback = true,
                BackdropUrl = _currentMeta?.Background ?? _currentMeta?.Poster,
                LogoUrl = _currentMeta?.Logo,
                PosterUrl = _currentMeta?.Poster,
                ContentId = contentId,
                ContentType = _currentMeta?.Type ?? "movie",
                VideoId = videoId,
                Season = _currentEpisode?.Season,
                Episode = _currentEpisode?.Episode,
                ResumePositionMs = resumeMs,
                PreferredAudioLanguage = settings.PreferredAudioLanguage,
                PreferredSubtitleLanguage = settings.PreferredSubtitleLanguage,
                SubtitleFontSize = settings.SubtitleFontSize,
                SubtitleColorHex = settings.SubtitleColorHex,
                SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
                SubtitleBold = settings.SubtitleBold,
                SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
                SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
                SubtitleTextOpacity = settings.SubtitleTextOpacity,
                SubtitleBottomOffset = settings.SubtitleBottomOffset,
                PlaybackSpeed = settings.DefaultPlaybackSpeed,
                AspectModeIndex = settings.PreferredAspectModeIndex,
                StreamAddonName = stream.AddonName,
                StreamName = stream.Name,
                StreamDescription = stream.DisplayTitle,
                FileSizeBytes = stream.VideoSize,
                Certification = _currentMeta?.Certification,
                Genres = _currentMeta?.Genres ?? new List<string>(),
                CastMembers = _currentMeta?.CastMembers ?? new List<CastMemberItem>()
            };

            long gen = Interlocked.Increment(ref _playbackGeneration);
            ResetNextEpisodePreloadState();
            UiThreadDispatcher.Post(() =>
            {
                DismissSplashIfVisible();
                var nextKey = WatchProgressEntry.BuildProgressKey(req.ContentId ?? string.Empty, req.Season, req.Episode);
                if (string.Equals(nextKey, _markedCompletedProgressKey, StringComparison.OrdinalIgnoreCase))
                {
                    _markedCompletedProgressKey = null;
                }
                _activePlaybackRequest = req;
                SetStatusMessage($"Abrindo stream: {req.Title}...");
                _ = _player.PlayAsync(req);
            });

            var skipImdbId = contentId.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                ? contentId
                : (_currentMeta?.ImdbId is { Length: > 2 } mid && mid.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? mid : null);
            if (_currentEpisode?.Episode is > 0 && (!string.IsNullOrEmpty(skipImdbId) || !string.IsNullOrEmpty(contentId)))
            {
                _ = FetchAndApplyIntroSegmentAsync(
                    contentId,
                    skipImdbId,
                    _currentEpisode?.Season,
                    _currentEpisode?.Episode,
                    settings.AnimeSkipEnabled,
                    ResolveAnimeSkipClientId(settings),
                    gen,
                    req);
            }
            if (_nextEpisode is null && _currentRecommendations.Count == 0 && _currentMeta is not null)
            {
                _ = EnsurePostPlayRecommendationsAsync(_currentMeta, gen);
            }
        }
        catch (Exception ex)
        {
            if (await TryNextFailoverCandidateAsync(ex.Message).ConfigureAwait(false))
            {
                return;
            }
            HidePlayTransitionCurtain();
            UiThreadDispatcher.Post(() => _streamPopup.SetResolvingStatus($"Erro ao preparar reprodução: {ex.Message}"));
        }
    }

    private async Task FetchAndApplyIntroSegmentAsync(
        string? contentId,
        string? imdbId,
        int? season,
        int? episode,
        bool animeSkipEnabled,
        string? animeSkipClientId,
        long gen,
        StreamPlaybackRequest? targetReq = null)
    {
        try
        {
            var segments = await _tmdb.FetchSkipSegmentsAsync(
                contentId,
                imdbId,
                season,
                episode,
                animeSkipEnabled,
                animeSkipClientId).ConfigureAwait(false);
            if (segments.Count > 0 && Interlocked.Read(ref _playbackGeneration) == gen)
            {
                var idTag = !string.IsNullOrWhiteSpace(imdbId) ? imdbId : (contentId ?? "?");
                var summary = string.Join(", ", segments.Select(s => $"{s.Type}:{s.StartMs / 1000}s-{s.EndMs / 1000}s[{s.Provider}]"));
                NuvioDiagnosticsLog.Write("PLAYER", $"Skip segmentos carregados ({idTag} T{season}E{episode}): {summary}");
                UiThreadDispatcher.Post(() =>
                {
                    if (Interlocked.Read(ref _playbackGeneration) != gen) return;
                    if (targetReq is not null)
                    {
                        targetReq.SkipIntervals.Clear();
                        targetReq.SkipIntervals.AddRange(segments);
                    }
                    if (_player.IsInPlaybackMode)
                    {
                        _playerOverlay.SetSkipIntervals(segments);
                    }
                });
            }
        }
        catch
        {
            // Non-blocking optional feature.
        }
    }

    private void OnPlayerStartupFailed(StreamPlaybackRequest failedReq, string reason)
    {
        if (!string.IsNullOrWhiteSpace(failedReq.Url))
        {
            _failedStreamKeys[failedReq.Url.Trim()] = 1;
        }
        if (!_player.IsInPlaybackMode)
        {
            return;
        }
        if (!ReferenceEquals(failedReq, _activePlaybackRequest) &&
            !string.Equals(failedReq.Url, _activePlaybackRequest?.Url, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (await TryNextFailoverCandidateAsync(reason).ConfigureAwait(false))
            {
                return;
            }

            await _player.StopAsync().ConfigureAwait(false);
            var failedSnapshot = new HashSet<string>(_failedStreamKeys.Keys, StringComparer.OrdinalIgnoreCase);
            UiThreadDispatcher.Post(() =>
            {
                var errMsg = $"Todas as fontes testadas falharam ({Truncate(reason, 60)}). Escolha outra fonte.";
                if (_currentStreams.Count > 0 && !_streamPopup.IsOpen)
                {
                    _streamPopup.OpenLoading(_activeStreamTitle);
                    _streamPopup.SetFailedStreamKeys(failedSnapshot);
                    _streamPopup.BindStreams(_currentStreams, _currentEpisode?.Season, _currentEpisode?.Episode);
                }
                _streamPopup.SetResolvingStatus(errMsg);
                SetStatusMessage(errMsg);
            });
        });
    }

    private async Task<bool> TryNextFailoverCandidateAsync(string reason)
    {
        if (!_isFailoverBatchActive || _failoverAttempts >= 4 || _failoverIndex + 1 >= _failoverCandidates.Count)
        {
            return false;
        }

        _failoverAttempts++;
        _failoverIndex++;
        var nextCandidate = _failoverCandidates[_failoverIndex];

        UiThreadDispatcher.Post(() =>
        {
            var msg = $"Fonte falhou ({Truncate(reason, 36)}). Testando fonte {_failoverAttempts + 1}/5: {nextCandidate.AddonName}...";
            _streamPopup.SetResolvingStatus(msg);
            if (_player.IsInPlaybackMode)
            {
                _playerOverlay.SetLoadingStatusMessage(msg);
            }
        });

        await ResolveAndPlayStreamAsync(nextCandidate).ConfigureAwait(false);
        return true;
    }

    private void OnPlayerProgressCheckpoint(StreamPlaybackRequest req, long positionMs, long durationMs)
    {
        if (string.IsNullOrWhiteSpace(req.ContentId)) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var key = WatchProgressEntry.BuildProgressKey(req.ContentId, req.Season, req.Episode);

        bool isCompletedSnapshot = durationMs > 0 && positionMs >= durationMs * 0.90;
        // Match Nuvio Android hasMarkedCurrentEpisodeCompleted guard: once an episode/movie is marked
        // completed during this playback session (e.g., via Next Episode button), never let a late
        // StopAsync / stale checkpoint overwrite the 100% completed entry with a lower in-progress value.
        if (!isCompletedSnapshot &&
            string.Equals(key, _markedCompletedProgressKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        NextEpisodeResolution nextEpRes = default;
        if (isCompletedSnapshot && req.Season is > 0 && req.Episode is > 0 && _currentMeta is not null && _currentMeta.Videos.Count > 0)
        {
            var reqSeriesKey = WatchProgressEntry.NormalizeContentKey(req.ContentId);
            var metaSeriesKey = WatchProgressEntry.NormalizeContentKey(!string.IsNullOrWhiteSpace(_currentMeta.ImdbId) ? _currentMeta.ImdbId : _currentMeta.Id);
            var metaAltKey = WatchProgressEntry.NormalizeContentKey(_currentMeta.Id);
            if (string.Equals(reqSeriesKey, metaSeriesKey, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reqSeriesKey, metaAltKey, StringComparison.OrdinalIgnoreCase))
            {
                nextEpRes = _currentMeta.TryResolveNextAiredEpisode(req.Season.Value, req.Episode.Value, req.VideoId);
            }
        }

        var entry = new WatchProgressEntry
        {
            ProgressKey = key,
            ContentId = req.ContentId,
            ContentType = string.IsNullOrWhiteSpace(req.ContentType) ? "movie" : req.ContentType!,
            VideoId = string.IsNullOrWhiteSpace(req.VideoId) ? req.ContentId : req.VideoId!,
            Name = req.Title,
            Poster = req.PosterUrl ?? req.BackdropUrl,
            Backdrop = req.BackdropUrl,
            Logo = req.LogoUrl,
            Season = req.Season,
            Episode = req.Episode,
            EpisodeTitle = req.EpisodeSubtitle,
            PositionMs = positionMs,
            DurationMs = durationMs,
            LastWatchedMs = nowMs,
            NextUpVerifiedSeason = nextEpRes.HasKnownCatalog ? req.Season : null,
            NextUpVerifiedEpisode = nextEpRes.HasKnownCatalog ? req.Episode : null,
            HasNextAiredEpisode = nextEpRes.HasKnownCatalog ? nextEpRes.HasNextEpisode : null,
            NextAiredSeason = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextSeason : null,
            NextAiredEpisode = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisode : null,
            NextAiredVideoId = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextVideoId : null,
            NextAiredEpisodeTitle = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisodeTitle : null
        };

        WatchedItemEntry? completedItem = null;
        if (entry.IsCompleted)
        {
            _markedCompletedProgressKey = key;
            completedItem = new WatchedItemEntry
            {
                ContentId = entry.ContentId,
                ContentType = entry.ContentType,
                Title = entry.Name,
                Season = entry.Season,
                Episode = entry.Episode,
                WatchedAtMs = nowMs
            };
        }

        _store.UpdateDeferred(prev =>
        {
            var nextProg = prev.WatchProgress
                .Where(w => !string.Equals(w.ProgressKey, key, StringComparison.OrdinalIgnoreCase))
                .Prepend(entry)
                .Take(100)
                .ToList();

            var nextWatched = prev.WatchedItems;
            if (completedItem is not null &&
                !prev.WatchedItems.Any(w => w.ContentId == completedItem.ContentId && w.Season == completedItem.Season && w.Episode == completedItem.Episode))
            {
                nextWatched = prev.WatchedItems.Prepend(completedItem).ToList();
            }

            return prev with { WatchProgress = nextProg, WatchedItems = nextWatched };
        });

        if (_player.IsInPlaybackMode)
        {
            _homeDataDirtyFromPlayback = true;
        }
        else
        {
            UiThreadDispatcher.Post(() => PushHomeDataToUi(_loadedManifests.Count));
        }

        // Async cloud sync push when signed in
        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var s = await _supabase.PushWatchProgressAsync(state.ServerConfig, session, state.ActiveProfileId, entry).ConfigureAwait(false);
                    if (completedItem is not null)
                    {
                        s = await _supabase.PushWatchedItemAsync(state.ServerConfig, s, state.ActiveProfileId, completedItem).ConfigureAwait(false);
                    }
                    UpdateSessionIfRefreshed(s);
                }
                catch { /* keep local copy safely */ }
            });
        }
    }

    /// <summary>
    /// Marks the currently playing episode as 100% completed (PositionMs = DurationMs) and watched
    /// when advancing via the Next Episode screen, preventing late StopAsync checkpoints from
    /// reverting it back to in-progress (matching Nuvio Android markAsCompletedInternal).
    /// </summary>
    private void CompleteCurrentEpisodeProgress()
    {
        var req = _activePlaybackRequest;
        string? contentId = !string.IsNullOrWhiteSpace(req?.ContentId)
            ? req!.ContentId
            : (_currentMeta is not null ? (!string.IsNullOrWhiteSpace(_currentMeta.ImdbId) ? _currentMeta.ImdbId! : _currentMeta.Id) : null);
        if (string.IsNullOrWhiteSpace(contentId)) return;

        int? season = req?.Season ?? _currentEpisode?.Season;
        int? episode = req?.Episode ?? _currentEpisode?.Episode;
        var key = WatchProgressEntry.BuildProgressKey(contentId, season, episode);
        var altKey = _currentMeta is not null
            ? WatchProgressEntry.BuildProgressKey(_currentMeta.Id, season, episode)
            : key;

        var existingProg = _store.Current.WatchProgress.FirstOrDefault(w =>
            string.Equals(w.ProgressKey, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(w.ProgressKey, altKey, StringComparison.OrdinalIgnoreCase));

        long durationMs = _player.DurationMs > 1
            ? _player.DurationMs
            : (existingProg is { DurationMs: > 1 } ? existingProg.DurationMs : 1L);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Set guard BEFORE triggering playback switch/stop so stale checkpoints cannot downgrade it
        _markedCompletedProgressKey = key;

        var title = !string.IsNullOrWhiteSpace(req?.Title)
            ? req!.Title
            : (_currentMeta?.Name ?? contentId);
        NextEpisodeResolution nextEpRes = default;
        if (season is > 0 && episode is > 0 && _currentMeta is not null && _currentMeta.Videos.Count > 0)
        {
            nextEpRes = _currentMeta.TryResolveNextAiredEpisode(season.Value, episode.Value, req?.VideoId ?? _currentEpisode?.Id);
        }

        var entry = new WatchProgressEntry
        {
            ProgressKey = key,
            ContentId = contentId,
            ContentType = !string.IsNullOrWhiteSpace(req?.ContentType) ? req!.ContentType! : (_currentMeta?.Type ?? "series"),
            VideoId = !string.IsNullOrWhiteSpace(req?.VideoId)
                ? req!.VideoId!
                : (_currentEpisode is not null ? (!string.IsNullOrWhiteSpace(_currentEpisode.Id) ? _currentEpisode.Id : $"{contentId}:{season}:{episode}") : contentId),
            Name = title,
            Poster = req?.PosterUrl ?? existingProg?.Poster ?? _currentMeta?.Poster ?? _currentMeta?.Background,
            Backdrop = req?.BackdropUrl ?? existingProg?.Backdrop ?? _currentMeta?.Background,
            Logo = req?.LogoUrl ?? existingProg?.Logo ?? _currentMeta?.Logo,
            Season = season,
            Episode = episode,
            EpisodeTitle = req?.EpisodeSubtitle ?? _currentEpisode?.Title ?? existingProg?.EpisodeTitle,
            NextUpVerifiedSeason = nextEpRes.HasKnownCatalog ? season : null,
            NextUpVerifiedEpisode = nextEpRes.HasKnownCatalog ? episode : null,
            HasNextAiredEpisode = nextEpRes.HasKnownCatalog ? nextEpRes.HasNextEpisode : null,
            NextAiredSeason = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextSeason : null,
            NextAiredEpisode = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisode : null,
            NextAiredVideoId = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextVideoId : null,
            NextAiredEpisodeTitle = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisodeTitle : null,
            PositionMs = durationMs,
            DurationMs = durationMs,
            LastWatchedMs = nowMs
        };

        var completedItem = new WatchedItemEntry
        {
            ContentId = contentId,
            ContentType = entry.ContentType,
            Title = season is > 0 && episode is > 0 ? $"{title} — S{season:00}E{episode:00}" : title,
            Season = season,
            Episode = episode,
            WatchedAtMs = nowMs
        };

        _store.UpdateDeferred(prev =>
        {
            var nextProg = prev.WatchProgress
                .Where(w =>
                    !string.Equals(w.ProgressKey, key, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(w.ProgressKey, altKey, StringComparison.OrdinalIgnoreCase))
                .Prepend(entry)
                .Take(100)
                .ToList();

            var nextWatched = prev.WatchedItems.Any(w =>
                w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) &&
                w.Season == season && w.Episode == episode)
                ? prev.WatchedItems
                : prev.WatchedItems.Prepend(completedItem).ToList();

            return prev with { WatchProgress = nextProg, WatchedItems = nextWatched };
        });

        if (_player.IsInPlaybackMode)
        {
            _homeDataDirtyFromPlayback = true;
        }
        else
        {
            UiThreadDispatcher.Post(() => PushHomeDataToUi(_loadedManifests.Count));
        }

        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var s = await _supabase.PushWatchProgressAsync(state.ServerConfig, session, state.ActiveProfileId, entry).ConfigureAwait(false);
                    s = await _supabase.PushWatchedItemAsync(state.ServerConfig, s, state.ActiveProfileId, completedItem).ConfigureAwait(false);
                    UpdateSessionIfRefreshed(s);
                }
                catch { /* keep local copy safely */ }
            });
        }
    }

    private void OnPlayerPlaybackFinished(StreamPlaybackRequest req)
    {
        bool isSeries = _currentEpisode is not null ||
                        (_currentMeta?.Type.Equals("series", StringComparison.OrdinalIgnoreCase) == true);

        if (isSeries)
        {
            if (_nextEpisode is not null && _nextEpisode.IsReleased)
            {
                _playerOverlay.ShowNextEpisodePrompt();
            }
            else
            {
                // Último episódio lançado da série: retorna automaticamente para a tela de detalhes da série
                if (_currentMeta is not null) _activeScreen = ActiveScreen.Detail;
                _ = _player.StopAsync();
            }
            return;
        }

        // Filme finalizado: exibe os recomendados pós-reprodução (ou volta para detalhes se não houver)
        if (_currentRecommendations.Count > 0)
        {
            _playerOverlay.ShowPostPlayRecommendations(_currentRecommendations);
        }
        else
        {
            if (_currentMeta is not null) _activeScreen = ActiveScreen.Detail;
            _ = _player.StopAsync();
        }
    }

    private async Task OpenRecommendationAfterPlaybackAsync(CatalogItem item, bool playDirectMovie)
    {
        await _player.StopAsync().ConfigureAwait(false);
        if (playDirectMovie && item.Type.Equals("movie", StringComparison.OrdinalIgnoreCase))
        {
            await OpenDirectMovieStreamsAsync(item).ConfigureAwait(false);
        }
        else
        {
            await OpenDetailAsync(item).ConfigureAwait(false);
        }
    }

    private async Task SwitchToContinueWatchingFromPlayerAsync(WatchProgressEntry wp)
    {
        await _player.StopAsync().ConfigureAwait(false);
        await OpenFromContinueWatchingAsync(wp).ConfigureAwait(false);
    }

    private void OnInlineTrailerStateChanged(bool playing)
    {
        if (playing)
        {
            bool canShowInline = _activeScreen is ActiveScreen.Home or ActiveScreen.Movies or ActiveScreen.Series &&
                                 !_homeView.IsHeroCollapsed &&
                                 !_player.IsInPlaybackMode &&
                                 !_nuvioSidebar.IsOpen &&
                                 !_exitDialog.IsOpen &&
                                 !_streamPopup.IsOpen;
            if (!canShowInline)
            {
                StopInlineHeroTrailer();
                return;
            }

            _dashboardContainer.BackgroundColor = Color.Transparent;
            _root.BackgroundColor = Color.Transparent;
            _window.SetTransparency(true);
            _window.BackgroundColor = Color.Transparent;
            _windowTransparent = true;
            _homeView.SetInlineTrailerState(playing: true, loading: false);
            return;
        }

        StopInlineHeroTrailer();
    }

    private void StopInlineHeroTrailer(bool smoothCrossfade = false)
    {
        var prevCts = Interlocked.Exchange(ref _heroInlineTrailerCts, null);
        try { prevCts?.Cancel(); } catch { }

        void FinalizeStop()
        {
            _dashboardContainer.BackgroundColor = NuvioThemeTokens.Background;
            if (!_player.IsInPlaybackMode && _windowTransparent)
            {
                RestoreWindowOpaqueImmediate();
            }
            if (_player.IsInlineTrailerPlaying)
            {
                _ = _player.StopInlineTrailerAsync();
            }
        }

        if (smoothCrossfade &&
            _homeView.IsInlineTrailerActiveOrLoading &&
            _player.IsInlineTrailerPlaying &&
            _activeScreen is ActiveScreen.Home or ActiveScreen.Movies or ActiveScreen.Series)
        {
            _homeView.SetInlineTrailerState(playing: false, loading: false, onCoverRestored: FinalizeStop);
            return;
        }

        _homeView.SetInlineTrailerState(playing: false, loading: false);
        FinalizeStop();
    }

    private async Task PlayHeroTrailerAsync(CatalogItem item)
    {
        // Clique no botão enquanto o trailer inline está tocando/carregando -> para e restaura a capa
        if (_homeView.IsInlineTrailerActiveOrLoading || _player.IsInlineTrailerPlaying)
        {
            StopInlineHeroTrailer();
            return;
        }

        if (!_tmdb.IsConfigured)
        {
            SetStatusMessage("Configure a chave TMDB para reproduzir trailers no destaque.");
            return;
        }

        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _heroInlineTrailerCts, cts);
        try { prevCts?.Cancel(); } catch { }
        var ct = cts.Token;

        _homeView.SetInlineTrailerState(playing: false, loading: true);
        SetStatusMessage($"Carregando trailer no destaque: {item.Name}...");

        try
        {
            var stub = new MetaDetail
            {
                Id = item.Id,
                ImdbId = item.Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? item.Id : null,
                Type = item.Type,
                Name = item.Name,
                Poster = item.Poster,
                Background = item.Background,
                Logo = item.Logo,
                Description = item.Description,
                ReleaseInfo = item.ReleaseInfo,
                Certification = item.Certification,
                Genres = item.Genres
            };

            var enriched = await _tmdb.EnrichMetaAsync(stub, "pt-BR", ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            var candidates = new List<TrailerVideoItem>();
            if (enriched.Trailers.Count > 0)
            {
                candidates.AddRange(enriched.Trailers.Take(3));
            }
            else if (!string.IsNullOrWhiteSpace(enriched.TrailerKey))
            {
                candidates.Add(new TrailerVideoItem { Key = enriched.TrailerKey!, Name = enriched.TrailerName ?? "Trailer", Type = "Trailer", Language = "pt" });
            }

            if (candidates.Count == 0)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                        SetStatusMessage($"Nenhum trailer encontrado para {item.Name}.");
                    }
                });
                return;
            }

            if (_isEmulator)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                        SetStatusMessage($"Trailer inline pronto ({candidates[0].Name}) — reprodução de vídeo ativa apenas na TV Samsung.");
                    }
                });
                return;
            }

            var prefLang = _store.Current.Settings.PreferredAudioLanguage;
            if (string.IsNullOrWhiteSpace(prefLang) || prefLang == "orig") prefLang = "pt";

            YouTubeInnerTubeClient.ResolvedTrailerStream? resolved = null;
            TrailerVideoItem? chosen = null;
            foreach (var cand in candidates)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    resolved = await _youtube.ResolveTrailerAsync(
                        cand.Key,
                        preferredLanguage: prefLang,
                        knownVideoLanguage: cand.Language,
                        ct: ct).ConfigureAwait(false);
                    if (resolved is not null)
                    {
                        chosen = cand;
                        break;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch { /* try next candidate */ }
            }

            if (ct.IsCancellationRequested) return;

            if (resolved is null || chosen is null)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                        SetStatusMessage("Não foi possível carregar o trailer no destaque agora.");
                    }
                });
                return;
            }

            string trailerPlaybackUrl = resolved.PlaybackUrl;
            if (!string.IsNullOrWhiteSpace(resolved.FilteredHlsManifest))
            {
                try
                {
                    trailerPlaybackUrl = _proxy.RegisterInlineContent(
                        resolved.FilteredHlsManifest,
                        "application/vnd.nuvio.mpegurl; charset=utf-8",
                        "hero-trailer.m3u8");
                }
                catch
                {
                    trailerPlaybackUrl = resolved.PlaybackUrl;
                }
            }

            bool started = await _player.PlayInlineTrailerAsync(
                trailerPlaybackUrl,
                resolved.Headers,
                $"{item.Name} · {chosen.Name}",
                ct).ConfigureAwait(false);

            if (!started && !ct.IsCancellationRequested)
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _homeView.SetInlineTrailerState(playing: false, loading: false);
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly
        }
        catch
        {
            UiThreadDispatcher.Post(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    _homeView.SetInlineTrailerState(playing: false, loading: false);
                }
            });
        }
    }

    private async Task PlayTrailerAsync(MetaDetail meta, TrailerVideoItem selectedTrailer)
    {
        if (_isEmulator)
        {
            UiThreadDispatcher.Post(() => LaunchEmulatorPreviewForSelection(meta, ep: null, chosenStream: null, trailer: selectedTrailer));
            return;
        }

        var prefLang = _store.Current.Settings.PreferredAudioLanguage;
        if (string.IsNullOrWhiteSpace(prefLang) || prefLang == "orig") prefLang = "pt";

        UiThreadDispatcher.Post(() => SetStatusMessage($"Carregando trailer: {selectedTrailer.Name}..."));

        // Try selected trailer first, then up to 2 fallback candidates from TMDB if YouTube blocks the first one
        var candidates = new List<TrailerVideoItem> { selectedTrailer };
        foreach (var t in meta.Trailers)
        {
            if (!string.Equals(t.Key, selectedTrailer.Key, StringComparison.OrdinalIgnoreCase))
            {
                candidates.Add(t);
                if (candidates.Count >= 3) break;
            }
        }

        YouTubeInnerTubeClient.ResolvedTrailerStream? resolved = null;
        TrailerVideoItem? chosen = null;
        foreach (var cand in candidates)
        {
            try
            {
                resolved = await _youtube.ResolveTrailerAsync(
                    cand.Key,
                    preferredLanguage: prefLang,
                    knownVideoLanguage: cand.Language).ConfigureAwait(false);
                if (resolved is not null)
                {
                    chosen = cand;
                    break;
                }
            }
            catch
            {
                // Try next trailer candidate
            }
        }

        if (resolved is null || chosen is null)
        {
            UiThreadDispatcher.Post(() => SetStatusMessage("Não foi possível carregar o trailer via YouTube InnerTube agora."));
            return;
        }

        string trailerPlaybackUrl = resolved.PlaybackUrl;
        if (!string.IsNullOrWhiteSpace(resolved.FilteredHlsManifest))
        {
            try
            {
                trailerPlaybackUrl = _proxy.RegisterInlineContent(
                    resolved.FilteredHlsManifest,
                    "application/vnd.nuvio.mpegurl; charset=utf-8",
                    "trailer.m3u8");
            }
            catch
            {
                trailerPlaybackUrl = resolved.PlaybackUrl;
            }
        }

        string trailerStreamLabel = resolved.ResolvedHeight is > 0
            ? (resolved.IsHls ? $"HLS {resolved.ResolvedHeight}p" : $"MP4 {resolved.ResolvedHeight}p")
            : (resolved.IsHls ? "HLS HD" : "MP4");

        var settings = _store.Current.Settings;
        var req = new StreamPlaybackRequest
        {
            Title = !string.IsNullOrWhiteSpace(chosen.Name) ? chosen.Name : meta.Name,
            EpisodeSubtitle = "Trailer",
            Overview = meta.Description,
            ReleaseYear = meta.ReleaseInfo,
            Cast = meta.Cast,
            CastMembers = meta.CastMembers,
            Genres = meta.Genres,
            Certification = meta.Certification,
            IsTrailer = true,
            KnownAudioLanguage = resolved.AudioLanguageHint,
            Url = trailerPlaybackUrl,
            UseProxy = false,
            AllowProxyFallback = string.Equals(trailerPlaybackUrl, resolved.PlaybackUrl, StringComparison.Ordinal),
            Headers = resolved.Headers,
            AvailableSubtitles = resolved.Captions,
            BackdropUrl = meta.Background ?? chosen.ThumbnailUrl,
            LogoUrl = meta.Logo,
            PosterUrl = meta.Poster,
            PreferredAudioLanguage = prefLang,
            PreferredSubtitleLanguage = settings.PreferredSubtitleLanguage,
            SubtitleFontSize = settings.SubtitleFontSize,
            SubtitleColorHex = settings.SubtitleColorHex,
            SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
            SubtitleBold = settings.SubtitleBold,
            SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
            SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
            SubtitleTextOpacity = settings.SubtitleTextOpacity,
            SubtitleBottomOffset = settings.SubtitleBottomOffset,
            PlaybackSpeed = 1.0f,
            AspectModeIndex = settings.PreferredAspectModeIndex,
            StreamAddonName = "YouTube InnerTube",
            StreamName = trailerStreamLabel
        };

        _currentMeta = meta;
        _currentEpisode = null;
        _nextEpisode = null;
        _currentStreams = Array.Empty<AddonStreamItem>();
        _failoverCandidates = new List<AddonStreamItem>();
        _isFailoverBatchActive = false;
        ResetNextEpisodePreloadState();
        Interlocked.Increment(ref _playbackGeneration);

        UiThreadDispatcher.Post(() =>
        {
            DismissSplashIfVisible();
            _activePlaybackRequest = req;
            FadeToBlackForPlayback(string.Empty);
            SetStatusMessage($"Reproduzindo trailer ({trailerStreamLabel}): {req.Title}");
            _ = _player.PlayAsync(req);
        });
    }

    private async Task EnsurePostPlayRecommendationsAsync(MetaDetail meta, long gen)
    {
        if (!_tmdb.IsConfigured || _postPlayRecsFetchStarted) return;
        _postPlayRecsFetchStarted = true;
        try
        {
            var recs = await _tmdb.GetRecommendationsAsync(meta.Type, meta.Id, meta.ImdbId, "pt-BR").ConfigureAwait(false);
            if (recs.Count > 0 && Interlocked.Read(ref _playbackGeneration) == gen)
            {
                _currentRecommendations = recs;
            }
        }
        catch
        {
            // Optional feature.
        }
    }

    private static string BuildEpisodePreloadKey(MetaDetail meta, EpisodeItem ep) =>
        $"{(!string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId : meta.Id)}:S{ep.Season}:E{ep.Episode}";

    private void ResetNextEpisodePreloadState()
    {
        _preloadedNextEpKey = null;
        _preloadedNextReq = null;
        _preloadedNextStreams = Array.Empty<AddonStreamItem>();
        _preloadedNextSubs = new List<ExternalSubtitleItem>();
        _preloadNextEpStarted = false;
        _postPlayRecsFetchStarted = false;
    }

    private async Task PreloadNextEpisodeAsync(MetaDetail meta, EpisodeItem nextEp, long gen)
    {
        _preloadNextEpStarted = true;
        try
        {
            var manifests = await EnsureManifestsLoadedAsync(CancellationToken.None).ConfigureAwait(false);
            if (Interlocked.Read(ref _playbackGeneration) != gen) return;

            var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
            var videoId = !string.IsNullOrWhiteSpace(nextEp.Id)
                ? nextEp.Id
                : $"{contentId}:{nextEp.Season}:{nextEp.Episode}";

            var subtitleAddons = manifests.ToList();
            if (!subtitleAddons.Any(m => m.SupportsSubtitles(meta.Type)))
            {
                var openSub = await SafeFetchManifestAsync(OpenSubtitlesBaseUrl, CancellationToken.None).ConfigureAwait(false);
                if (openSub is not null) subtitleAddons.Add(openSub);
            }

            var streamsTask = _addons.FetchStreamsAsync(manifests, meta.Type, videoId, _store.Current.DebridKeys, CancellationToken.None);
            var subsTask = _addons.FetchSubtitlesAsync(subtitleAddons, meta.Type, videoId, CancellationToken.None);
            await Task.WhenAll(streamsTask, subsTask).ConfigureAwait(false);
            if (Interlocked.Read(ref _playbackGeneration) != gen) return;

            var streams = streamsTask.Result;
            var subs = subsTask.Result;
            var settings = _store.Current.Settings;
            var dk = _store.Current.DebridKeys;
            if (streams.Count > 0)
            {
                var nextCacheKey = StreamSearchSessionCache.BuildKey(meta.Type, videoId, manifests, dk);
                _streamSessionCache.Set(nextCacheKey, streams);
            }
            bool hasDebrid = !string.IsNullOrWhiteSpace(dk.RealDebridApiKey) ||
                             !string.IsNullOrWhiteSpace(dk.TorboxApiKey) ||
                             !string.IsNullOrWhiteSpace(dk.PremiumizeApiKey);
            var ordered = OrderStreamsWithRememberedPreference(streams, nextEp, hasDebrid, settings, meta.Name, contentId);
            var safeOrdered = BuildSafeFailoverCandidates(ordered, nextEp, meta.Name, settings.PreferredAudioLanguage);
            if (safeOrdered.Count == 0) return;

            AddonStreamItem? chosen = null;
            string? resolvedUrl = null;
            foreach (var cand in safeOrdered.Take(3))
            {
                if (Interlocked.Read(ref _playbackGeneration) != gen) return;
                if (cand.IsDirectHttp && !string.IsNullOrWhiteSpace(cand.Url))
                {
                    chosen = cand;
                    resolvedUrl = cand.Url;
                    break;
                }
                if (cand.HasTorrentReference)
                {
                    var outcome = await _debrid.ResolveStreamAsync(cand, _store.Current.DebridKeys, nextEp.Season, nextEp.Episode).ConfigureAwait(false);
                    if (outcome.Success && !string.IsNullOrWhiteSpace(outcome.Url))
                    {
                        chosen = cand;
                        resolvedUrl = outcome.Url;
                        break;
                    }
                }
            }

            if (chosen is null || string.IsNullOrWhiteSpace(resolvedUrl) || Interlocked.Read(ref _playbackGeneration) != gen)
            {
                return;
            }

            var allSubs = chosen.Subtitles.Concat(subs).Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
            var bestSub = SelectBestSubtitle(allSubs, settings.PreferredSubtitleLanguage);
            bool needsProxy = settings.ForceLocalProxy || (chosen.ProxyRequestHeaders is { Count: > 0 });

            var preReq = new StreamPlaybackRequest
            {
                Title = meta.Name,
                EpisodeSubtitle = $"S{nextEp.Season:00}E{nextEp.Episode:00} • {nextEp.Title}",
                Overview = nextEp.Overview ?? meta.Description,
                ReleaseYear = meta.ReleaseInfo,
                Cast = meta.Cast ?? new List<string>(),
                Url = resolvedUrl,
                SubtitleUrl = settings.PreferredSubtitleLanguage == "off" ? null : bestSub?.Url,
                AvailableSubtitles = allSubs,
                Headers = chosen.ProxyRequestHeaders ?? new Dictionary<string, string>(),
                UseProxy = needsProxy,
                AllowProxyFallback = true,
                BackdropUrl = meta.Background ?? meta.Poster,
                LogoUrl = meta.Logo,
                PosterUrl = meta.Poster,
                ContentId = contentId,
                ContentType = meta.Type,
                VideoId = videoId,
                Season = nextEp.Season,
                Episode = nextEp.Episode,
                ResumePositionMs = 0,
                PreferredAudioLanguage = settings.PreferredAudioLanguage,
                PreferredSubtitleLanguage = settings.PreferredSubtitleLanguage,
                SubtitleFontSize = settings.SubtitleFontSize,
                SubtitleColorHex = settings.SubtitleColorHex,
                SubtitleBackgroundAlpha = settings.SubtitleBackgroundAlpha,
                SubtitleBold = settings.SubtitleBold,
                SubtitleOutlineEnabled = settings.SubtitleOutlineEnabled,
                SubtitleOutlineColorHex = settings.SubtitleOutlineColorHex,
                SubtitleTextOpacity = settings.SubtitleTextOpacity,
                SubtitleBottomOffset = settings.SubtitleBottomOffset,
                PlaybackSpeed = settings.DefaultPlaybackSpeed,
                AspectModeIndex = settings.PreferredAspectModeIndex,
                StreamAddonName = chosen.AddonName,
                StreamName = chosen.Name,
                StreamDescription = chosen.DisplayTitle,
                FileSizeBytes = chosen.VideoSize,
                Certification = meta.Certification,
                Genres = meta.Genres,
                CastMembers = meta.CastMembers
            };

            _preloadedNextEpKey = BuildEpisodePreloadKey(meta, nextEp);
            _preloadedNextReq = preReq;
            _preloadedNextStreams = ordered;
            _preloadedNextSubs = subs;

            // Pré-aquece redirect + TLS + 256 KB iniciais da fonte escolhida do próximo episódio em background
            _ = _player.PrewarmStreamUrlAsync(resolvedUrl, chosen.ProxyRequestHeaders, CancellationToken.None);

            UiThreadDispatcher.Post(() =>
            {
                if (_player.IsInPlaybackMode && Interlocked.Read(ref _playbackGeneration) == gen)
                {
                    _playerOverlay.SetNextEpisodePreloaded(chosen.AddonName);
                }
            });
        }
        catch
        {
            // Non-blocking optimization; normal stream picker still works on click.
        }
    }

    private void LaunchPreloadedNextEpisode(EpisodeItem ep)
    {
        var req = _preloadedNextReq;
        var streams = _preloadedNextStreams;
        var subs = _preloadedNextSubs;
        if (req is null || _currentMeta is null) return;

        _currentEpisode = ep;
        _nextEpisode = FindNextEpisode(_currentMeta, ep);
        _currentStreams = streams;
        _failoverCandidates = streams.ToList();
        _failoverIndex = 0;
        _failoverAttempts = 0;
        _isFailoverBatchActive = _failoverCandidates.Count > 1;
        _cachedSubtitles = subs;
        _activeStreamTitle = $"{_currentMeta.Name} — S{ep.Season:00}E{ep.Episode:00}";
        ResetNextEpisodePreloadState();

        long gen = Interlocked.Increment(ref _playbackGeneration);
        _activePlaybackRequest = req;
        FadeToBlackForPlayback(string.Empty);
        SetStatusMessage($"Abrindo próximo episódio pré-carregado: {req.EpisodeSubtitle}...");
        _ = _player.PlayAsync(req);

        var skipContentId = _currentMeta.Id;
        var skipImdbId = !string.IsNullOrWhiteSpace(_currentMeta.ImdbId) && _currentMeta.ImdbId.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
            ? _currentMeta.ImdbId
            : (skipContentId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? skipContentId : null);
        var skipSettings = _store.Current.Settings;
        _ = FetchAndApplyIntroSegmentAsync(
            skipContentId,
            skipImdbId,
            ep.Season,
            ep.Episode,
            skipSettings.AnimeSkipEnabled,
            ResolveAnimeSkipClientId(skipSettings),
            gen,
            req);
        if (_nextEpisode is null && _currentRecommendations.Count == 0)
        {
            _ = EnsurePostPlayRecommendationsAsync(_currentMeta, gen);
        }
    }

    private void RestoreWindowOpaqueImmediate()
    {
        _root.BackgroundColor = NuvioThemeTokens.Background;
        _window.BackgroundColor = NuvioThemeTokens.Background;
        _window.SetTransparency(false);
        _window.BackgroundColor = NuvioThemeTokens.Background;
        _windowTransparent = false;
    }

    private void CancelExitShieldTimer()
    {
        try
        {
            _exitShieldTimer?.Stop();
            _exitShieldTimer?.Dispose();
        }
        catch { }
        _exitShieldTimer = null;
    }

    private void OnPlaybackExiting()
    {
        if (!_windowTransparent) return;

        CancelExitShieldTimer();
        _exitShield.Opacity = 1f;
        _exitShield.Show();
        _exitShield.RaiseToTop();
        _dashboardContainer.Opacity = 1f;
        _dashboardContainer.Show();
        RestoreWindowOpaqueImmediate();
    }

    private void OnPlayerPlaybackStarted()
    {
        if (!_player.IsInPlaybackMode) return;
        _root.BackgroundColor = Color.Transparent;
        _window.SetTransparency(true);
        _window.BackgroundColor = Color.Transparent;
        _windowTransparent = true;

        _lastScrobblePaused = false;
        var req = _activePlaybackRequest;
        if (req is not null && !req.IsTrailer)
        {
            _lastScrobblePlaybackKey = WatchProgressEntry.BuildProgressKey(req.ContentId ?? string.Empty, req.Season, req.Episode);
            double pct = _player.DurationMs > 0 ? (_player.LastPositionMs * 100.0 / _player.DurationMs) : 0.0;
            _ = SendTrackingScrobbleAsync("start", req, pct);
        }
    }

    private void OnPlaybackModeChanged(bool playing, string title)
    {
        if (playing)
        {
            DismissAmbientModeIfShowing();
            StopInlineHeroTrailer();
            CancelExitShieldTimer();
            _exitShield.Hide();

            var state = _store.Current;
            var contentId = !string.IsNullOrWhiteSpace(_currentMeta?.ImdbId) ? _currentMeta!.ImdbId! : (_currentMeta?.Id ?? string.Empty);
            var epWatched = _currentMeta is not null
                ? state.WatchedItems
                    .Where(w => w.Season is > 0 && w.Episode is > 0 &&
                        (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) || w.ContentId.Equals(_currentMeta.Id, StringComparison.OrdinalIgnoreCase)))
                    .Select(w => $"{_currentMeta.Id}:{w.Season}:{w.Episode}")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var req = _activePlaybackRequest ?? new StreamPlaybackRequest { Title = title };
            if (_streamPopup.IsOpen) _streamPopup.Close(notifyCaller: false);
            // Keep window opaque black while preparing/switching episodes so TV launcher NEVER leaks through
            // AND so OnPlayerPlaybackStarted performs a fresh false->true transparency transition on Samsung TV!
            _playerOverlay.EnterPlayback(req, _currentStreams, _currentMeta, _currentEpisode, _nextEpisode, epWatched, state.Settings, state.WatchProgress, state.WatchedItems);
            _dashboardContainer.Hide();
            HidePlayTransitionCurtainImmediate();
            FocusManager.Instance.ClearFocus();
            if (_windowTransparent)
            {
                _window.SetTransparency(false);
                _windowTransparent = false;
            }
            _window.BackgroundColor = Color.Black;
            _root.BackgroundColor = Color.Black;
        }
        else
        {
            HidePlayTransitionCurtainImmediate();
            var stoppedReq = _activePlaybackRequest;
            if (stoppedReq is not null && !stoppedReq.IsTrailer && !string.IsNullOrWhiteSpace(_lastScrobblePlaybackKey))
            {
                double pct = _player.DurationMs > 0 ? (_player.LastPositionMs * 100.0 / _player.DurationMs) : 0.0;
                _lastScrobblePlaybackKey = null;
                _ = SendTrackingScrobbleAsync("stop", stoppedReq, pct);
            }
            bool shouldDismissShield = _windowTransparent || _exitShield.Visibility;
            if (_windowTransparent)
            {
                CancelExitShieldTimer();
                _exitShield.Opacity = 1f;
                _exitShield.Show();
                _exitShield.RaiseToTop();
            }

            // Restore opaque window & dashboard BEFORE hiding player overlay
            _dashboardContainer.Opacity = 1f;
            _dashboardContainer.Show();
            RestoreWindowOpaqueImmediate();
            _playerOverlay.ExitPlayback();
            UpdateTopBarVisibilityForScreen();

            if (_activeScreen == ActiveScreen.Detail)
            {
                SetOnlyVisible(_detailView);
                BindDetailToCurrentMeta(preservePosition: true);
            }
            else if (_activeScreen == ActiveScreen.PersonDetail)
            {
                SetOnlyVisible(_personDetailView);
            }
            else if (_activeScreen == ActiveScreen.Search)
            {
                SetOnlyVisible(_searchView);
            }
            else if (_activeScreen is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies)
            {
                SetOnlyVisible(_homeView);
                if (_homeDataDirtyFromPlayback || _currentCatalogRows.Count > 0)
                {
                    PushHomeDataToUi(_loadedManifests.Count);
                }
            }

            var target = GetActiveResumeFocusView(_activeScreen) ?? _nuvioTopPill;
            FocusManager.Instance.SetCurrentFocusView(target);
            SetStatusMessage("Playback encerrado.");

            if (shouldDismissShield)
            {
                // Keep the solid opaque shield up briefly (~90ms) while Detail/Home renders its first frame
                // and the Tizen Wayland compositor commits the opaque alpha buffer, then fade out smoothly.
                CancelExitShieldTimer();
                var timer = new global::Tizen.NUI.Timer(90u);
                _exitShieldTimer = timer;
                timer.Tick += (_, _) =>
                {
                    if (ReferenceEquals(_exitShieldTimer, timer)) _exitShieldTimer = null;
                    try { timer.Stop(); timer.Dispose(); } catch { }
                    if (!_player.IsInPlaybackMode && _exitShield.Visibility)
                    {
                        UiAnimationHelper.FadeOutAndHide(_exitShield, 120);
                    }
                    return false;
                };
                timer.Start();
            }
        }
    }

    private void OnPlayerTelemetryUpdated(PlayerTelemetrySnapshot s)
    {
        _playerOverlay.UpdateTelemetry(s);
        _diagView.UpdateTelemetry(s);

        if (s.HasVideoStarted && _activePlaybackRequest is { IsTrailer: false } scrobbleReq && !string.IsNullOrWhiteSpace(_lastScrobblePlaybackKey))
        {
            bool nowPaused = string.Equals(s.State, "Paused", StringComparison.OrdinalIgnoreCase);
            bool nowPlaying = string.Equals(s.State, "Playing", StringComparison.OrdinalIgnoreCase);
            if (nowPaused && !_lastScrobblePaused)
            {
                _lastScrobblePaused = true;
                double pct = s.DurationMs > 0 ? (s.PositionMs * 100.0 / s.DurationMs) : 0.0;
                _ = SendTrackingScrobbleAsync("pause", scrobbleReq, pct);
            }
            else if (nowPlaying && _lastScrobblePaused)
            {
                _lastScrobblePaused = false;
                double pct = s.DurationMs > 0 ? (s.PositionMs * 100.0 / s.DurationMs) : 0.0;
                _ = SendTrackingScrobbleAsync("start", scrobbleReq, pct);
            }
        }

        // Pré-busca do próximo episódio nos últimos 3 minutos (cobre encerramentos/outros de anime + pre-warm do redirect/head/tail)
        if (_nextEpisode is not null &&
            _currentMeta is not null &&
            !_preloadNextEpStarted &&
            s.HasVideoStarted &&
            s.DurationMs > 240_000 &&
            (s.DurationMs - s.PositionMs) <= 180_000)
        {
            long gen = Interlocked.Read(ref _playbackGeneration);
            _ = PreloadNextEpisodeAsync(_currentMeta, _nextEpisode, gen);
        }
    }

    private static EpisodeItem? FindNextEpisode(MetaDetail meta, EpisodeItem? current)
    {
        if (current is null || meta.Videos.Count == 0) return null;
        var ordered = meta.Videos
            .Where(v => v.Season > 0)
            .OrderBy(v => v.Season)
            .ThenBy(v => v.Episode)
            .ToList();
        int idx = ordered.FindIndex(v => v.Season == current.Season && v.Episode == current.Episode);
        if (idx < 0 || idx + 1 >= ordered.Count) return null;
        var candidate = ordered[idx + 1];
        // Só oferece próximo episódio se ele realmente já foi lançado
        return candidate.IsReleased ? candidate : null;
    }

    private static ExternalSubtitleItem? SelectBestSubtitle(IEnumerable<ExternalSubtitleItem> subs, string preferredLang)
    {
        if (string.Equals(preferredLang, "off", StringComparison.OrdinalIgnoreCase)) return null;
        var list = subs.Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
        if (list.Count == 0) return null;

        bool prefersEn = preferredLang.Equals("en", StringComparison.OrdinalIgnoreCase);

        int LangScore(ExternalSubtitleItem s)
        {
            var tier = TrackLanguageHelper.ClassifyPortugueseCandidate(s.Lang, s.Label, s.Url);
            var norm = TrackLanguageHelper.NormalizeCode($"{s.Lang} {s.Label}");

            if (prefersEn)
            {
                if (norm == "en") return 10;
                return tier switch
                {
                    TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr => 5,
                    TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt => 4,
                    _ => 0
                };
            }

            return tier switch
            {
                TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr => 10,
                TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt => 8,
                TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable =>
                    string.Equals((s.Lang ?? string.Empty).Trim(), "po", StringComparison.OrdinalIgnoreCase) ? 6 : 5,
                _ => norm == "en" ? 2 : 0
            };
        }

        return list.OrderByDescending(LangScore).FirstOrDefault();
    }
}
