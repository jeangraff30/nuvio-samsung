using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Core.Utils;
using Nuvio.Tizen.Poc.Player;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Minimalist Video Player UI (v2.0.0) matching Photos 1–5:
/// - Clean bottom gradient scrim, eyebrow ("T1, E1 · Título" / "Trailer") + bold main title
/// - Minimalist circular frosted buttons on bottom-right above timeline: Legendas, Áudio, Fontes/Addons
/// - Floating frosted-glass NuvioPlayerPopover right above the 3 buttons (Photos 1 & 4)
/// - Full-width thin white timeline scrubber with elapsed + pause/play glyph and remaining time (-48:34)
/// - Minimalist pause state (clean Nuvio TV HUD stays visible — zero heavy pause wall)
/// - Expandable Nuvio TV Lower Tray (Photo 5):
///     • Informações (thumb, title, synopsis, badges, "Do início", "Ir para o programa", press Down -> Elenco & Atores!)
///     • Continue Assistindo (all user's Continue Watching shows/movies clickable inside the player)
///     • Episódios (for Series, quick season episode switching)
/// - Preserves Skip Intro, Next Episode Post-Play, Post-Play Recommendations, and opaque Loading Overlay.
/// </summary>
public sealed class PlayerOverlayView : View
{
    private enum TrayTab
    {
        None,
        Info,
        Cast,
        ContinueWatching,
        Episodes
    }

    private readonly TizenPlayerController _player;
    private readonly PosterImageCache _imageCache;
    private readonly string _iconsDir;

    // 0. Solid black letterbox/pillarbox bars masking transparent window margins on non-16:9 videos
    private readonly View _letterboxTop;
    private readonly View _letterboxBottom;
    private readonly View _letterboxLeft;
    private readonly View _letterboxRight;
    private string _lastLetterboxKey = string.Empty;

    // 1. Subtitles Layer (3 zonas simultâneas Top/Middle/Bottom + alinhamento Start/Center/End igual ao StyledSubtitleOverlay do NuvioTV Android)
    private readonly View _topSubtitleBox;
    private readonly TextLabel _topSubtitleLabel;
    private readonly View _midSubtitleBox;
    private readonly TextLabel _midSubtitleLabel;
    private readonly View _subtitleBox;
    private readonly TextLabel _subtitleLabel;
    private readonly LibassBandSlotPair _libassBand0;
    private readonly LibassBandSlotPair _libassBand1;
    private bool _hasLoggedFirstLibassFrame;
    private SubtitleRenderFrame _activeSubtitleFrame = SubtitleRenderFrame.Empty;
    private SubtitleStyleConfig _subStyle = new(38, "#FFFFFF", 0.0f, false, true, "#000000", 1.0f, 6, false);

    // 2. Top-Center Subtle OSD Pill & Mini Seek Overlay
    private readonly View _seekOverlay;
    private readonly TextLabel _seekDeltaLabel;
    private readonly View _seekMiniPlayed;
    private readonly TextLabel _seekMiniTimeLabel;
    private readonly global::Tizen.NUI.Timer _seekOverlayTimer;

    // 3. Main Nuvio TV Minimalist HUD
    private readonly View _hudContainer;
    private readonly View _hudScrim;
    private readonly View _mainBarGroup;
    private readonly TextLabel _eyebrowLabel;
    private readonly TextLabel _titleLabel;

    // 3 Circular Frosted Buttons above Timeline Right (Legendas, Áudio, Fontes/Addons)
    private readonly NuvioFocusableCard _videoOptionsBtn;
    private readonly NuvioFocusableCard _subtitlesBtn;
    private readonly ImageView _subtitlesIcon;
    private readonly NuvioFocusableCard _audioBtn;
    private readonly ImageView _audioIcon;
    private readonly NuvioFocusableCard _sourcesBtn;
    private readonly ImageView _sourcesIcon;

    // Full-Width Thin Nuvio TV Scrubber
    private readonly View _scrubberFocusView;
    private readonly View _scrubberTrack;
    private readonly View _scrubberBuffered;
    private readonly View _scrubberPlayed;
    private readonly View _scrubberThumb;
    private readonly TextLabel _elapsedTimeLabel;
    private readonly TextLabel _remainingTimeLabel;

    // Bottom Frosted Pills Row ("Informações", "Continue Assistindo", optional "Episódios")
    private readonly View _pillsRow;
    private readonly NuvioFocusableCard _infoPillBtn;
    private readonly TextLabel _infoPillLbl;
    private readonly NuvioFocusableCard _cwPillBtn;
    private readonly TextLabel _cwPillLbl;
    private readonly NuvioFocusableCard _episodesPillBtn;
    private readonly TextLabel _episodesPillLbl;

    // 4. Nuvio TV Lower Frosted Tray (Photo 5: Info / Cast / Continue Watching / Episodes)
    private readonly View _trayCard;
    private readonly View _trayContentHost;
    private readonly List<View> _trayFocusableItems = new();

    // 5. Floating Frosted Popover Menu (Photos 1 & 4)
    private readonly NuvioPlayerPopover _popover;

    // 6. Skip Intro Pill + Post-Play + Loading Overlay + Optional Debug Stats
    private readonly NuvioFocusableCard _skipBtn;
    private readonly TextLabel _skipBtnLabel;
    private readonly View _skipProgressFill;

    private readonly View _postPlayCard;
    private readonly ImageView[] _postPlayThumbSlices = new ImageView[4];
    private readonly View _postPlayPipBackdrop;
    private readonly ImageView _postPlayLogo;
    private readonly TextLabel _postPlaySeriesFallback;
    private readonly TextLabel _postPlayEpLabel;
    private readonly TextLabel _postPlayCountdownLabel;
    private readonly NuvioFocusableCard _postPlayPlayBtn;
    private readonly ImageView _postPlayRingIcon;
    private readonly NuvioFocusableCard _postPlayDismissBtn;
    private bool _postPlayDismissedForEpisode;
    private int _postPlayTotalSeconds = 12;

    private readonly PlayerPostPlayRecsOverlay _postPlayRecsOverlay;
    private readonly PlayerLoadingOverlay _loadingOverlay;
    private readonly PlayerDebugStatsOverlay _debugStatsOverlay;
    private readonly PlayerParentalGuideOverlay _parentalGuideOverlay;
    private readonly PlayerStillWatchingOverlay _stillWatchingOverlay;
    private readonly View _emulatorBackdrop;
    private readonly ImageView _emulatorBackdropImg;
    private readonly View _emulatorBadge;

    // Timers & state
    private readonly global::Tizen.NUI.Timer _hudTimer;
    private readonly global::Tizen.NUI.Timer _postPlayTimer;
    private readonly global::Tizen.NUI.Timer _scrubTickTimer;
    private readonly global::Tizen.NUI.Timer _scrubCommitTimer;

    private StreamPlaybackRequest? _activeRequest;
    private MetaDetail? _currentMeta;
    private EpisodeItem? _currentEpisode;
    private EpisodeItem? _nextEpisode;
    private IReadOnlyList<AddonStreamItem> _availableStreams = Array.Empty<AddonStreamItem>();
    private IReadOnlyList<WatchProgressEntry> _continueWatching = Array.Empty<WatchProgressEntry>();
    private IReadOnlyList<WatchedItemEntry> _watchedItems = Array.Empty<WatchedItemEntry>();
    private IReadOnlySet<string> _watchedEpisodeKeys = new HashSet<string>();
    private List<IntroSkipSegment> _skipIntervals = new();
    private IntroSkipSegment? _activeSkipInterval;
    private readonly HashSet<string> _dismissedSkipKeys = new(StringComparer.Ordinal);
    private long _skipShownElapsedMs;
    private long _lastSkipTriggeredTicks;
#pragma warning disable CS0414
    private bool _skipAutoHidden;
#pragma warning restore CS0414
    private string? _preloadedNextSourceLabel;

    private PlayerTelemetrySnapshot? _lastSnap;
    private bool _hudVisible;
    private TrayTab _trayTab = TrayTab.None;
    private View? _preferredTrayFocusItem;
    private bool _debugStatsVisible;
    private bool _autoNextEnabled = true;
    private bool _stillWatchingEnabled = true;
    private int _stillWatchingThreshold = 3;
    private bool _animeSkipAutoSkipIntro;
    private int _consecutiveAutoPlayCount;
    private long _lastInteractionTicks;
    private int _postPlaySecondsLeft;
    private View? _lastPopoverTriggerBtn;

    // Hybrid scrubbing: short tap = ±10s skip; hold >= 350ms = continuous 1x..5x shuttle (commit on OK/Play/Pause)
    private string _lastElapsedRendered = string.Empty;
    private string _lastRemainingRendered = string.Empty;
    private string _lastMiniDeltaRendered = string.Empty;
    private string _lastMiniTimeRendered = string.Empty;
    private long _lastScrubTouchTicks;
    private readonly ScrubShuttleController _shuttle = new();

    public bool IsSidePanelOpen => _popover.IsOpen;
    public bool IsHudVisible => _hudVisible;
    public bool IsScrubbing => _shuttle.IsActive;
    public bool IsShuttleScrubbing => _shuttle.IsShuttleActive;
    public bool IsLoadingVisible => _loadingOverlay.Visibility;
    public bool IsPauseOverlayVisible => false; // Minimalist Nuvio TV pause uses the clean HUD itself
    public bool IsNextEpisodeVisible => _postPlayCard.Visibility || _postPlayRecsOverlay.Visibility || _stillWatchingOverlay.IsOpen;

    public event Action<AddonStreamItem>? SwitchSourceRequested;
    public event Action<EpisodeItem>? PlayEpisodeRequested;
    public event Action<EpisodeItem>? PlayNextEpisodeRequested;
    public event Action<WatchProgressEntry>? SwitchContinueWatchingRequested;
    public event Action<CatalogItem>? PostPlayRecommendationPlayRequested;
    public event Action<CatalogItem>? PostPlayRecommendationDetailRequested;
    public event Action<SubtitleStyleConfig>? SubtitleConfigChanged;
    public event Action<float>? PlaybackSpeedChanged;
    public event Action<int>? AspectModeIndexChanged;
    public event Action? ReturnToDetailsRequested;

    public PlayerOverlayView(TizenPlayerController player, PosterImageCache imageCache)
    {
        _player = player;
        _imageCache = imageCache;
        _iconsDir = System.IO.Path.Combine(global::Tizen.Applications.Application.Current.DirectoryInfo.Resource, "icons");

        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        // ── 0A. Opaque Black Letterbox / Pillarbox Bars (mask transparent window outside video ROI) ──
        _letterboxTop = CreateLetterboxBar();
        _letterboxBottom = CreateLetterboxBar();
        _letterboxLeft = CreateLetterboxBar();
        _letterboxRight = CreateLetterboxBar();
        Add(_letterboxTop);
        Add(_letterboxBottom);
        Add(_letterboxLeft);
        Add(_letterboxRight);

        // ── 0B. Emulator-Only Cinema Backdrop (hidden on physical TVs!) ──
        _emulatorBackdrop = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = NuvioThemeTokens.FromHex("#0D1B2A")
        };
        _emulatorBackdrop.Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#1A3550")),
            (0.45f, NuvioThemeTokens.FromHex("#14283D")),
            (1.0f, NuvioThemeTokens.FromHex("#0B111A"))));
        _emulatorBackdropImg = new ImageView
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0.72f
        };
        _emulatorBackdrop.Add(_emulatorBackdropImg);
        _emulatorBackdrop.Hide();
        Add(_emulatorBackdrop);

        _emulatorBadge = new View
        {
            Position = new Position(48, 36),
            Size = new Size(340, 40),
            BackgroundColor = NuvioThemeTokens.FromHex("#1C1C1E", 0.82f),
            CornerRadius = NuvioThemeTokens.UniformRadius(20f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.24f)
        };
        _emulatorBadge.Add(new TextLabel
        {
            Size = new Size(340, 40),
            Text = L.T("player.emulator_badge"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15f,
            TextColor = NuvioThemeTokens.Info,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        _emulatorBadge.Hide();
        Add(_emulatorBadge);

        // ── 1. Subtitle Layers (libass native premultiplied RGBA dual-band ping-pong double-buffered + fallback 3 zonas TextLabel) ──
        _libassBand0 = new LibassBandSlotPair(this);
        _libassBand1 = new LibassBandSlotPair(this);

        (_topSubtitleBox, _topSubtitleLabel) = CreateSubtitleZone(VerticalAlignment.Top);
        (_midSubtitleBox, _midSubtitleLabel) = CreateSubtitleZone(VerticalAlignment.Center);
        (_subtitleBox, _subtitleLabel) = CreateSubtitleZone(VerticalAlignment.Bottom);
        Add(_topSubtitleBox);
        Add(_midSubtitleBox);
        Add(_subtitleBox);

        // ── 2. Debug Stats (optional via Info/Blue key) & Nuvio TV Parental Guide ──
        _debugStatsOverlay = new PlayerDebugStatsOverlay();
        Add(_debugStatsOverlay);

        _parentalGuideOverlay = new PlayerParentalGuideOverlay();
        Add(_parentalGuideOverlay);

        // ── 3. Mini Quick-Seek Pill (when HUD is hidden) ──
        _seekOverlay = new View
        {
            Position = new Position(610, 916),
            Size = new Size(700, 86),
            BackgroundColor = NuvioThemeTokens.FromHex("#1C1C1E", 0.88f),
            CornerRadius = NuvioThemeTokens.UniformRadius(24f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 0f
        };
        _seekDeltaLabel = new TextLabel
        {
            Position = new Position(26, 12),
            Size = new Size(220, 32),
            Text = "+10s",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = Color.White
        };
        NuvioUiComponents.ApplyFontWeight(_seekDeltaLabel, "bold");
        _seekOverlay.Add(_seekDeltaLabel);

        _seekMiniTimeLabel = new TextLabel
        {
            Position = new Position(260, 12),
            Size = new Size(414, 32),
            Text = "00:00 / 00:00",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.82f),
            HorizontalAlignment = HorizontalAlignment.End
        };
        _seekOverlay.Add(_seekMiniTimeLabel);

        var miniTrack = new View
        {
            Position = new Position(26, 56),
            Size = new Size(648, 7),
            BackgroundColor = new Color(1f, 1f, 1f, 0.24f),
            CornerRadius = NuvioThemeTokens.UniformRadius(3.5f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        _seekMiniPlayed = new View
        {
            Size = new Size(0, 7),
            BackgroundColor = Color.White,
            CornerRadius = NuvioThemeTokens.UniformRadius(3.5f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        miniTrack.Add(_seekMiniPlayed);
        _seekOverlay.Add(miniTrack);
        _seekOverlay.Hide();
        Add(_seekOverlay);

        // ── 5. Main Nuvio TV Minimalist HUD Container ──
        _hudContainer = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = Color.Transparent
        };

        _hudScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 620f, NuvioThemeTokens.ViewportWidth, 460f,
            (0.0f, Color.Transparent),
            (0.45f, NuvioThemeTokens.FromHex("#000000", 0.42f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.86f)));
        _hudContainer.Add(_hudScrim);

        // 5A. Main Bar Group (Eyebrow + Title + 3 Circular Buttons + Full-Width Thin Scrubber)
        _mainBarGroup = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = Color.Transparent
        };
        _hudContainer.Add(_mainBarGroup);

        _eyebrowLabel = new TextLabel
        {
            Position = new Position(76, 782),
            Size = new Size(1460, 32),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = new Color(1f, 1f, 1f, 0.90f),
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 5f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_eyebrowLabel, "semibold");
        _mainBarGroup.Add(_eyebrowLabel);

        _titleLabel = new TextLabel
        {
            Position = new Position(76, 816),
            Size = new Size(1460, 58),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 46f,
            TextColor = Color.White,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_titleLabel, "bold");
        _mainBarGroup.Add(_titleLabel);

        // 4 Circular Frosted Action Buttons (Video Speed/Aspect, Subtitles, Audio, Sources/Addons)
        (_videoOptionsBtn, _) = CreateNuvioCircleButton(1594f, 834f, "ic_player_aspect_ratio.svg", () =>
        {
            _lastPopoverTriggerBtn = _videoOptionsBtn;
            OpenPopover(NuvioPlayerPopover.PopoverMode.VideoOptions);
        });
        (_subtitlesBtn, _subtitlesIcon) = CreateNuvioCircleButton(1660f, 834f, "ic_player_subtitles.svg", () =>
        {
            _lastPopoverTriggerBtn = _subtitlesBtn;
            OpenPopover(NuvioPlayerPopover.PopoverMode.SubtitlesRoot);
        });
        (_audioBtn, _audioIcon) = CreateNuvioCircleButton(1726f, 834f, "ic_player_audio_filled.svg", () =>
        {
            _lastPopoverTriggerBtn = _audioBtn;
            OpenPopover(NuvioPlayerPopover.PopoverMode.Audio);
        });
        (_sourcesBtn, _sourcesIcon) = CreateNuvioCircleButton(1792f, 834f, "ic_player_source.svg", () =>
        {
            _lastPopoverTriggerBtn = _sourcesBtn;
            OpenPopover(NuvioPlayerPopover.PopoverMode.Sources);
        });
        _mainBarGroup.Add(_videoOptionsBtn);
        _mainBarGroup.Add(_subtitlesBtn);
        _mainBarGroup.Add(_audioBtn);
        _mainBarGroup.Add(_sourcesBtn);

        // Full-Width Thin Nuvio TV Scrubber
        _scrubberFocusView = new View
        {
            Position = new Position(76, 892),
            Size = new Size(1770, 32),
            BackgroundColor = Color.Transparent,
            Focusable = true,
            FocusableInTouch = true
        };
        _scrubberTrack = new View
        {
            Position = new Position(0, 12),
            Size = new Size(1770, 7),
            BackgroundColor = new Color(1f, 1f, 1f, 0.30f),
            CornerRadius = NuvioThemeTokens.UniformRadius(3.5f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        _scrubberBuffered = new View
        {
            Position = new Position(0, 0),
            Size = new Size(0, 7),
            BackgroundColor = new Color(1f, 1f, 1f, 0.45f),
            CornerRadius = NuvioThemeTokens.UniformRadius(3.5f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        _scrubberPlayed = new View
        {
            Position = new Position(0, 0),
            Size = new Size(0, 7),
            BackgroundColor = Color.White,
            CornerRadius = NuvioThemeTokens.UniformRadius(3.5f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        _scrubberTrack.Add(_scrubberBuffered);
        _scrubberTrack.Add(_scrubberPlayed);
        _scrubberFocusView.Add(_scrubberTrack);

        _scrubberThumb = new View
        {
            Position = new Position(0, 6),
            Size = new Size(18, 18),
            BackgroundColor = Color.White,
            CornerRadius = NuvioThemeTokens.UniformRadius(9f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        NuvioUiComponents.ApplyDepthShadow(_scrubberThumb, blurRadius: 10f, opacity: 0.65f, offsetY: 2f, extents: 1f);
        _scrubberFocusView.Add(_scrubberThumb);

        _scrubberFocusView.FocusGained += (_, _) =>
        {
            _scrubberTrack.SizeHeight = 10f;
            _scrubberTrack.PositionY = 10.5f;
            _scrubberBuffered.SizeHeight = 10f;
            _scrubberPlayed.SizeHeight = 10f;
            _scrubberThumb.Size = new Size(22, 22);
            _scrubberThumb.CornerRadius = NuvioThemeTokens.UniformRadius(11f);
            _scrubberThumb.PositionY = 4.5f;
            TouchInteraction();
        };
        _scrubberFocusView.FocusLost += (_, _) =>
        {
            _scrubberTrack.SizeHeight = 7f;
            _scrubberTrack.PositionY = 12f;
            _scrubberBuffered.SizeHeight = 7f;
            _scrubberPlayed.SizeHeight = 7f;
            _scrubberThumb.Size = new Size(18, 18);
            _scrubberThumb.CornerRadius = NuvioThemeTokens.UniformRadius(9f);
            _scrubberThumb.PositionY = 6f;
            CommitScrubIfActive(resumePlayback: _shuttle.WasPlayingBeforeScrub);
        };
        _scrubberFocusView.KeyEvent += OnScrubberKeyEvent;
        _mainBarGroup.Add(_scrubberFocusView);

        _elapsedTimeLabel = new TextLabel
        {
            Position = new Position(76, 926),
            Size = new Size(560, 28),
            Text = "00:00  ▶",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.92f),
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 1f), 4f)
        };
        NuvioUiComponents.ApplyFontWeight(_elapsedTimeLabel, "semibold");
        _mainBarGroup.Add(_elapsedTimeLabel);

        _remainingTimeLabel = new TextLabel
        {
            Position = new Position(1600, 926),
            Size = new Size(246, 28),
            Text = "-00:00",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.92f),
            HorizontalAlignment = HorizontalAlignment.End,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 1f), 4f)
        };
        NuvioUiComponents.ApplyFontWeight(_remainingTimeLabel, "semibold");
        _mainBarGroup.Add(_remainingTimeLabel);

        // 5B. Bottom Frosted Pills Row (Photos 2, 3, 5: Informações | Continue Assistindo | Episódios [series])
        _pillsRow = new View
        {
            Position = new Position(76, 976),
            Size = new Size(1768, 56),
            BackgroundColor = Color.Transparent
        };
        (_infoPillBtn, _infoPillLbl) = CreateNuvioBottomPill(0f, 188f, L.T("player.info"));
        (_cwPillBtn, _cwPillLbl) = CreateNuvioBottomPill(208f, 268f, L.T("player.continue_watching"));
        (_episodesPillBtn, _episodesPillLbl) = CreateNuvioBottomPill(496f, 168f, L.T("player.episodes"));

        _infoPillBtn.FocusGained += (_, _) => { TouchInteraction(); OpenTray(TrayTab.Info); };
        _infoPillBtn.Activated += (_, _) => { TouchInteraction(); OpenTray(TrayTab.Info, focusTrayContent: true); };
        _cwPillBtn.FocusGained += (_, _) => { TouchInteraction(); OpenTray(TrayTab.ContinueWatching); };
        _cwPillBtn.Activated += (_, _) => { TouchInteraction(); OpenTray(TrayTab.ContinueWatching, focusTrayContent: true); };
        _episodesPillBtn.FocusGained += (_, _) => { TouchInteraction(); OpenTray(TrayTab.Episodes); };
        _episodesPillBtn.Activated += (_, _) => { TouchInteraction(); OpenTray(TrayTab.Episodes, focusTrayContent: true); };

        _pillsRow.Add(_infoPillBtn);
        _pillsRow.Add(_cwPillBtn);
        _pillsRow.Add(_episodesPillBtn);
        _hudContainer.Add(_pillsRow);

        // 5C. Expandable Lower Frosted Tray Card (Universal Liquid Glass matching Home Sidebar)
        _trayCard = NuvioUiComponents.CreateFrostedGlassPanel(
            76f, 738f, 1768f, 286f,
            cornerRadius: NuvioUiComponents.GlassPanelCornerRadius,
            pivotPoint: Position.PivotPointCenter);
        _trayContentHost = new View
        {
            Position = new Position(0, 0),
            Size = new Size(1768, 286),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        _trayCard.Add(_trayContentHost);
        _trayCard.Hide();
        _hudContainer.Add(_trayCard);

        WireBaseHudFocus();

        _hudContainer.Hide();
        Add(_hudContainer);

        // ── 6. Floating Nuvio TV Popover Menu (Photos 1 & 4) ──
        _popover = new NuvioPlayerPopover();
        _popover.Closed += () =>
        {
            TouchInteraction();
            var restore = _lastPopoverTriggerBtn ?? _subtitlesBtn;
            if (_hudVisible) FocusManager.Instance.SetCurrentFocusView(restore);
        };
        _popover.SourceSelected += stream =>
        {
            SwitchSourceRequested?.Invoke(stream);
            HideHud();
        };
        _popover.StyleChanged += cfg =>
        {
            ApplySubtitleStyle(cfg);
            SubtitleConfigChanged?.Invoke(cfg);
        };
        _popover.PlaybackSpeedSelected += rate => PlaybackSpeedChanged?.Invoke(rate);
        _popover.AspectModeSelected += idx => AspectModeIndexChanged?.Invoke(idx);
        _popover.InteractionTouched += TouchInteraction;
        Add(_popover);

        // ── 7. Skip Intro / Recap / Outro Pill (Nuvio TV pure-white pill, no bottom countdown bar) ──
        _skipBtn = new NuvioFocusableCard(
            width: 242f, height: 60f,
            normalBackground: new Color(1f, 1f, 1f, 0.94f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 30f, focusedScale: 1.05f, borderless: true, enableDepthShadow: false)
        {
            Position = new Position(1602, 946)
        };
        _skipProgressFill = new View { Size = new Size(0, 0) };
        _skipProgressFill.Hide();
        _skipBtnLabel = new TextLabel
        {
            Size = new Size(242, 60),
            Text = L.T("player.skip_intro"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = NuvioThemeTokens.FromHex("#1C1C1E"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_skipBtnLabel, "bold");
        _skipBtn.Add(_skipBtnLabel);
        _skipBtn.FocusGained += (_, _) => _skipBtnLabel.TextColor = Color.Black;
        _skipBtn.FocusLost += (_, _) => _skipBtnLabel.TextColor = NuvioThemeTokens.FromHex("#1C1C1E");
        _skipBtn.Activated += (_, _) => TryActivateSkipIntro();
        _skipBtn.Hide();
        Add(_skipBtn);

        // ── 8. Next Episode Post-Play Fullscreen Nuvio TV Overlay (PiP ao vivo + anel circular de contagem) ──
        _postPlayCard = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent
        };

        // 4 faixas recortadas em volta do retângulo PiP (1236, 52, 608, 342) para deixar o vídeo real
        // do episódio/créditos aparecer ao vivo dentro do PiP no canto superior direito!
        const float pipX = 1236f, pipY = 52f, pipW = 608f, pipH = 342f;
        var sliceRects = new (float X, float Y, float W, float H)[]
        {
            (0f, 0f, NuvioThemeTokens.ViewportWidth, pipY),
            (0f, pipY, pipX, pipH),
            (pipX + pipW, pipY, NuvioThemeTokens.ViewportWidth - (pipX + pipW), pipH),
            (0f, pipY + pipH, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - (pipY + pipH))
        };
        for (int s = 0; s < 4; s++)
        {
            var r = sliceRects[s];
            var clipHost = new View
            {
                Position = new Position(r.X, r.Y),
                Size = new Size(r.W, r.H),
                BackgroundColor = Color.Black,
                ClippingMode = ClippingModeType.ClipToBoundingBox
            };
            var sliceImg = new ImageView
            {
                Position = new Position(-r.X, -r.Y),
                Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
                FittingMode = FittingModeType.ScaleToFill
            };
            clipHost.Add(sliceImg);
            _postPlayCard.Add(clipHost);
            _postPlayThumbSlices[s] = sliceImg;
        }

        // Scrims suaves fora da área do PiP para legibilidade cinematográfica no canto inferior esquerdo
        _postPlayCard.Add(PlayerVisualHelper.CreateHorizontalGradient(
            0f, 0f, 1120f, NuvioThemeTokens.ViewportHeight,
            (0.0f, new Color(0f, 0f, 0f, 0.74f)),
            (0.55f, new Color(0f, 0f, 0f, 0.34f)),
            (1.0f, Color.Transparent)));
        _postPlayCard.Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 520f, NuvioThemeTokens.ViewportWidth, 560f,
            (0.0f, Color.Transparent),
            (0.65f, new Color(0f, 0f, 0f, 0.56f)),
            (1.0f, new Color(0f, 0f, 0f, 0.88f))));

        // Canto superior esquerdo: "Continue assistindo"
        var continueHdr = new TextLabel
        {
            Position = new Position(76, 54),
            Size = new Size(520, 42),
            Text = "Continue assistindo",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 28f,
            TextColor = Color.White
        };
        NuvioUiComponents.ApplyFontWeight(continueHdr, "semibold");
        _postPlayCard.Add(continueHdr);

        // Canto superior direito: moldura transparente do PiP (vídeo ao vivo passa direto por trás;
        // fundo preto aparece automaticamente se o episódio já terminou para nunca vazar o launcher da TV)
        var pipFrame = new View
        {
            Position = new Position(pipX, pipY),
            Size = new Size(pipW, pipH),
            BackgroundColor = Color.Transparent,
            CornerRadius = NuvioThemeTokens.UniformRadius(16f),
            BorderlineWidth = 2f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.24f),
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        _postPlayPipBackdrop = new View
        {
            Position = new Position(0, 0),
            Size = new Size(pipW, pipH),
            BackgroundColor = Color.Black
        };
        _postPlayPipBackdrop.Hide();
        pipFrame.Add(_postPlayPipBackdrop);
        _postPlayCard.Add(pipFrame);

        _postPlayCountdownLabel = new TextLabel
        {
            Position = new Position(pipX, pipY + pipH + 12f),
            Size = new Size(pipW, 32),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            HorizontalAlignment = HorizontalAlignment.End
        };
        _postPlayCard.Add(_postPlayCountdownLabel);

        // Canto inferior esquerdo: Logo da série (ou título fallback), T{s}, E{e} · Título, e Pílula Branca com anel circular
        _postPlayLogo = new ImageView
        {
            Position = new Position(76, 706),
            Size = new Size(440, 148),
            FittingMode = FittingModeType.ShrinkToFit
        };
        _postPlayCard.Add(_postPlayLogo);

        _postPlaySeriesFallback = new TextLabel
        {
            Position = new Position(76, 744),
            Size = new Size(760, 108),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 48f,
            TextColor = Color.White,
            MultiLine = true,
            Ellipsis = true,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        NuvioUiComponents.ApplyFontWeight(_postPlaySeriesFallback, "bold");
        _postPlaySeriesFallback.Hide();
        _postPlayCard.Add(_postPlaySeriesFallback);

        _postPlayEpLabel = new TextLabel
        {
            Position = new Position(76, 868),
            Size = new Size(880, 38),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = new Color(1f, 1f, 1f, 0.90f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_postPlayEpLabel, "medium");
        _postPlayCard.Add(_postPlayEpLabel);

        _postPlayPlayBtn = new NuvioFocusableCard(
            width: 318f, height: 64f,
            normalBackground: NuvioThemeTokens.FromHex("#F2F2F7", 0.95f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 32f, focusedScale: 1.05f, borderless: true)
        {
            Position = new Position(76, 922)
        };
        _postPlayRingIcon = new ImageView
        {
            Position = new Position(18, 12),
            Size = new Size(40, 40),
            FittingMode = FittingModeType.ScaleToFill
        };
        _postPlayPlayBtn.Add(_postPlayRingIcon);
        var playNextLbl = new TextLabel
        {
            Position = new Position(68, 0),
            Size = new Size(234, 64),
            Text = L.T("player.next_episode"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = NuvioThemeTokens.FromHex("#1C1C1E"),
            HorizontalAlignment = HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(playNextLbl, "bold");
        _postPlayPlayBtn.Add(playNextLbl);
        _postPlayPlayBtn.Activated += (_, _) => TriggerPlayNextEpisode();
        _postPlayCard.Add(_postPlayPlayBtn);

        _postPlayDismissBtn = new NuvioFocusableCard(
            width: 180f, height: 64f,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.78f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 32f, focusedScale: 1.04f, borderless: true)
        {
            Position = new Position(412, 922)
        };
        UiAnimationHelper.TryApplyBackgroundBlur(_postPlayDismissBtn, 38f);
        var dismissLbl = new TextLabel
        {
            Size = new Size(180, 64),
            Text = L.T("common.cancel"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.88f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(dismissLbl, "bold");
        _postPlayDismissBtn.Add(dismissLbl);
        _postPlayDismissBtn.FocusGained += (_, _) => dismissLbl.TextColor = Color.Black;
        _postPlayDismissBtn.FocusLost += (_, _) => dismissLbl.TextColor = new Color(1f, 1f, 1f, 0.88f);
        _postPlayDismissBtn.Activated += (_, _) => DismissPostPlay();
        _postPlayCard.Add(_postPlayDismissBtn);

        _postPlayPlayBtn.RightFocusableView = _postPlayDismissBtn;
        _postPlayDismissBtn.LeftFocusableView = _postPlayPlayBtn;
        _postPlayCard.Hide();
        Add(_postPlayCard);

        // ── 8B. "Ainda está assistindo?" Modal (Liquid Glass estilo NuvioExitDialogOverlay + timer 60s) ──
        _stillWatchingOverlay = new PlayerStillWatchingOverlay();
        _stillWatchingOverlay.ContinueRequested += () =>
        {
            _consecutiveAutoPlayCount = 0;
            TriggerPlayNextEpisode(fromAutoPlay: false);
        };
        _stillWatchingOverlay.ExitRequested += () =>
        {
            _consecutiveAutoPlayCount = 0;
            ReturnToDetailsRequested?.Invoke();
        };
        Add(_stillWatchingOverlay);

        // ── 9. Post-Play Movie Recommendations & Opaque Loading Overlay ──
        _postPlayRecsOverlay = new PlayerPostPlayRecsOverlay(_imageCache);
        _postPlayRecsOverlay.PlayRecommendationRequested += item => PostPlayRecommendationPlayRequested?.Invoke(item);
        _postPlayRecsOverlay.OpenDetailRequested += item => PostPlayRecommendationDetailRequested?.Invoke(item);
        _postPlayRecsOverlay.CloseRequested += () => ReturnToDetailsRequested?.Invoke();
        Add(_postPlayRecsOverlay);

        _loadingOverlay = new PlayerLoadingOverlay(_imageCache);
        Add(_loadingOverlay);

        // ── 10. Timers & Player Signals ──
        _seekOverlayTimer = new global::Tizen.NUI.Timer(1500u);
        _seekOverlayTimer.Tick += (_, _) => { _seekOverlay.Hide(); _seekOverlayTimer.Stop(); return false; };

        _scrubTickTimer = new global::Tizen.NUI.Timer(33u);
        _scrubTickTimer.Tick += (_, _) => OnScrubTick();

        _scrubCommitTimer = new global::Tizen.NUI.Timer(240u);
        _scrubCommitTimer.Tick += (_, _) =>
        {
            _scrubCommitTimer.Stop();
            CommitScrubIfActive(resumePlayback: false);
            return false;
        };

        _hudTimer = new global::Tizen.NUI.Timer(1000u);
        _hudTimer.Tick += (_, _) =>
        {
            if (!_hudVisible || _popover.IsOpen || _trayTab != TrayTab.None || _player.IsPaused || _shuttle.IsActive)
            {
                return true;
            }
            if (Environment.TickCount64 - _lastInteractionTicks >= 4500)
            {
                HideHud();
                return false;
            }
            return true;
        };

        _postPlayTimer = new global::Tizen.NUI.Timer(1000u);
        _postPlayTimer.Tick += (_, _) =>
        {
            if (!_postPlayCard.Visibility) { _postPlayTimer.Stop(); return false; }
            if (_player.IsPlaying) _postPlayPipBackdrop.Hide();
            else _postPlayPipBackdrop.Show();
            _postPlaySecondsLeft--;
            if (_postPlaySecondsLeft <= 0)
            {
                _postPlayTimer.Stop();
                UpdatePostPlayRingIcon(0, _postPlayTotalSeconds);
                TriggerPlayNextEpisode(fromAutoPlay: true);
                return false;
            }
            UpdatePostPlayRingIcon(_postPlaySecondsLeft, _postPlayTotalSeconds);
            _postPlayCountdownLabel.Text = !string.IsNullOrWhiteSpace(_preloadedNextSourceLabel)
                ? $"⚡ Pronto ({_preloadedNextSourceLabel}) · {_postPlaySecondsLeft}s"
                : $"Próximo episódio em {_postPlaySecondsLeft}s";
            return true;
        };

        _player.SubtitleFrameChanged += OnSubtitleFrameChanged;
        _player.LibassFrameRendered += OnLibassFrameRendered;
        // Não exibir pílula OSD superior na troca de áudio/legenda automática
        _player.ManualPauseChanged += isPaused =>
        {
            if (isPaused) ShowHud();
            else TouchInteraction();
        };

        // Prevent unused-event warning while preserving public API compatibility
        _ = PlaybackSpeedChanged;
        _ = AspectModeIndexChanged;

        Hide();
    }

    public void EnterPlayback(
        StreamPlaybackRequest request,
        IReadOnlyList<AddonStreamItem> streams,
        MetaDetail? meta,
        EpisodeItem? currentEp,
        EpisodeItem? nextEp,
        IReadOnlySet<string> watchedEpKeys,
        AppUserSettings settings,
        IReadOnlyList<WatchProgressEntry>? continueWatching = null,
        IReadOnlyList<WatchedItemEntry>? watchedItems = null)
    {
        ResetScrubState();
        _activeRequest = request;
        _availableStreams = streams;
        _currentMeta = meta;
        _currentEpisode = currentEp;
        _nextEpisode = nextEp;
        _watchedEpisodeKeys = watchedEpKeys;
        if (!string.IsNullOrWhiteSpace(nextEp?.Thumbnail))
        {
            _imageCache.Preload(nextEp.Thumbnail, isBackdrop: true, maxWidthHint: 1920, upgradeSmallTmdb: true);
        }
        if (!string.IsNullOrWhiteSpace(meta?.Background))
        {
            _imageCache.Preload(meta.Background, isBackdrop: true, maxWidthHint: 1920, upgradeSmallTmdb: true);
        }
        _continueWatching = continueWatching ?? Array.Empty<WatchProgressEntry>();
        _watchedItems = watchedItems ?? Array.Empty<WatchedItemEntry>();
        _autoNextEnabled = settings.AutoNextEpisode;
        _stillWatchingEnabled = settings.StillWatchingEnabled;
        _stillWatchingThreshold = Math.Max(1, settings.StillWatchingThreshold);
        _animeSkipAutoSkipIntro = settings.AnimeSkipAutoSkipIntro;
        _skipIntervals = request.SkipIntervals.Count > 0
            ? request.SkipIntervals.ToList()
            : (request.IntroSegment is not null ? new List<IntroSkipSegment> { request.IntroSegment } : new List<IntroSkipSegment>());
        _dismissedSkipKeys.Clear();
        _activeSkipInterval = null;
        _skipAutoHidden = false;
        _preloadedNextSourceLabel = null;
        _postPlayDismissedForEpisode = false;
        _debugStatsVisible = false;
        _debugStatsOverlay.Hide();

        // Nuvio TV clean default subtitle style (transparent bg if user hasn't darkened it explicitly)
        ApplySubtitleStyle(new SubtitleStyleConfig(
            settings.SubtitleFontSize > 0 ? settings.SubtitleFontSize : 38,
            string.IsNullOrWhiteSpace(settings.SubtitleColorHex) ? "#FFFFFF" : settings.SubtitleColorHex,
            settings.SubtitleBackgroundAlpha >= 0.71f ? 0.0f : settings.SubtitleBackgroundAlpha,
            settings.SubtitleBold,
            settings.SubtitleOutlineEnabled,
            settings.SubtitleOutlineColorHex,
            settings.SubtitleTextOpacity,
            settings.SubtitleBottomOffset));

        // Populate Nuvio TV Eyebrow + Bold Title (Photos 1, 2, 3, 4)
        if (request.IsTrailer)
        {
            _eyebrowLabel.Text = "Trailer";
            _titleLabel.Text = request.Title;
        }
        else if (currentEp is not null)
        {
            var epTitle = string.IsNullOrWhiteSpace(currentEp.Title) ? $"Episódio {currentEp.Episode}" : currentEp.Title;
            _eyebrowLabel.Text = $"T{currentEp.Season}, E{currentEp.Episode} · {epTitle}";
            _titleLabel.Text = request.Title;
        }
        else
        {
            var yearOrGenre = request.Genres.Count > 0
                ? string.Join(" · ", request.Genres.Take(2))
                : (!string.IsNullOrWhiteSpace(request.ReleaseYear) ? $"Filme · {request.ReleaseYear}" : "Filme");
            _eyebrowLabel.Text = yearOrGenre;
            _titleLabel.Text = request.Title;
        }

        bool hasSeriesEpisodes = meta is not null && meta.Videos.Count > 0 && !request.IsTrailer;
        if (hasSeriesEpisodes) _episodesPillBtn.Show();
        else _episodesPillBtn.Hide();

        // Hide Sources button when playing a standalone trailer with no addon list
        if (streams.Count > 0) _sourcesBtn.Show();
        else _sourcesBtn.Hide();

        WireBaseHudFocus();

        _popover.Close(notifyCaller: false);
        CloseTray(restoreScrubberFocus: false);
        _postPlayTimer.Stop();
        _postPlayCard.Hide();
        for (int i = 0; i < _postPlayThumbSlices.Length; i++) _imageCache.ReleaseFrom(_postPlayThumbSlices[i]);
        _imageCache.ReleaseFrom(_postPlayLogo);
        _postPlayRecsOverlay.Hide();
        _stillWatchingOverlay.HideImmediate();
        _parentalGuideOverlay.ResetForNewPlayback();
        _skipBtn.Hide();
        _seekOverlay.Hide();
        _hudContainer.Hide();
        _hudVisible = false;
        _player.SetHudVisibleHint(false);
        FocusManager.Instance.ClearFocus();

        _loadingOverlay.ShowForRequest(request);
        HideLetterboxBars();
        Show();
        RaiseToTop();
    }

    public void EnterEmulatorPreviewUi(
        StreamPlaybackRequest request,
        IReadOnlyList<AddonStreamItem> streams,
        MetaDetail meta,
        EpisodeItem? currentEp,
        EpisodeItem? nextEp,
        IReadOnlySet<string> watchedEpKeys,
        AppUserSettings settings,
        IReadOnlyList<WatchProgressEntry> continueWatching,
        IReadOnlyList<WatchedItemEntry>? watchedItems = null)
    {
        EnterPlayback(request, streams, meta, currentEp, nextEp, watchedEpKeys, settings, continueWatching, watchedItems);
        _loadingOverlay.Hide();
        _emulatorBackdrop.Show();
        _emulatorBadge.Show();
        _emulatorBackdropImg.ResourceUrl = string.Empty;
        if (!string.IsNullOrWhiteSpace(request.BackdropUrl))
        {
            _imageCache.LoadInto(_emulatorBackdropImg, request.BackdropUrl, isBackdrop: true, desiredWidth: 1280, desiredHeight: 720);
        }
        ShowHud();
        UpdateTelemetry(_player.BuildTelemetrySnapshot());
    }

    public void ExitPlayback()
    {
        ResetScrubState();
        HideLetterboxBars();
        _emulatorBackdrop.Hide();
        _emulatorBadge.Hide();
        _hudTimer.Stop();
        _postPlayTimer.Stop();
        _seekOverlayTimer.Stop();

        _popover.Close(notifyCaller: false);
        CloseTray(restoreScrubberFocus: false);
        _hudContainer.Hide();
        _hudVisible = false;
        _player.SetHudVisibleHint(false);
        _skipBtn.Hide();
        _postPlayCard.Hide();
        _postPlayRecsOverlay.Hide();
        _stillWatchingOverlay.HideImmediate();
        _parentalGuideOverlay.ResetForNewPlayback();
        _loadingOverlay.Hide();
        _debugStatsOverlay.Hide();
        _activeSubtitleFrame = SubtitleRenderFrame.Empty;
        ClearLibassLayer();
        _topSubtitleBox.Hide();
        _midSubtitleBox.Hide();
        _subtitleBox.Hide();
        _seekOverlay.Hide();
        Hide();
    }

    public void SetLoadingStatusMessage(string msg) => _loadingOverlay.SetStatus(msg);

    public void SetParentalGuideDescriptors(IReadOnlyList<string>? descriptors) =>
        _parentalGuideOverlay.SetExternalDescriptors(descriptors);

    public void SetSkipIntervals(List<IntroSkipSegment> segments)
    {
        _skipIntervals = segments ?? new List<IntroSkipSegment>();
        if (_lastSnap is not null)
        {
            UpdateSkipIntervalVisibility(_lastSnap);
        }
    }

    public bool TryActivateSkipIntro()
    {
        // Evita disparo duplo (botão focado + Window.KeyEvent no mesmo OK) que causaria Pause logo após pular
        if (Environment.TickCount64 - _lastSkipTriggeredTicks < 500)
        {
            return true;
        }

        var seg = _activeSkipInterval;
        if (seg is null || !_skipBtn.Visibility) return false;

        _lastSkipTriggeredTicks = Environment.TickCount64;
        _activeSkipInterval = null;
        _dismissedSkipKeys.Add($"{seg.Type}:{seg.StartMs}");
        NuvioDiagnosticsLog.Write("PLAYER", $"Skip acionado: {seg.Label} -> {seg.EndMs}ms");

        // NEVER call _skipBtn.Hide() synchronously inside its own KeyEvent handler (causes DALi focus crash).
        // Move/clear focus first on the next UI tick, then hide and seek safely.
        UiThreadDispatcher.Post(() =>
        {
            try
            {
                if (ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), _skipBtn))
                {
                    if (_hudVisible && _scrubberFocusView.Visibility)
                    {
                        FocusManager.Instance.SetCurrentFocusView(_scrubberFocusView);
                    }
                    else
                    {
                        FocusManager.Instance.ClearFocus();
                    }
                }
                _skipBtn.Hide();
                _player.SeekToMs(seg.EndMs);
            }
            catch (Exception ex)
            {
                NuvioDiagnosticsLog.Write("PLAYER", $"Erro no skip: {ex.Message}");
            }
        });
        return true;
    }

    public void SetNextEpisodePreloaded(string? sourceLabel)
    {
        _preloadedNextSourceLabel = sourceLabel;
    }

    public void ShowHud()
    {
        if (_loadingOverlay.Visibility || _postPlayRecsOverlay.Visibility) return;
        _hudVisible = true;
        _player.SetHudVisibleHint(true);
        _hudContainer.Show();
        if (_trayTab == TrayTab.None)
        {
            _mainBarGroup.Show();
            _pillsRow.PositionY = 976f;
            _trayCard.Hide();
        }
        RepositionSubtitleBox();
        TouchInteraction();

        if (!_popover.IsOpen && _trayTab == TrayTab.None)
        {
            FocusManager.Instance.SetCurrentFocusView(_scrubberFocusView);
        }
        _hudTimer.Start();
    }

    public void HideHud()
    {
        CommitScrubIfActive(resumePlayback: _shuttle.WasPlayingBeforeScrub);
        _popover.Close(notifyCaller: false);
        CloseTray(restoreScrubberFocus: false);
        _hudVisible = false;
        _player.SetHudVisibleHint(false);
        _hudContainer.Hide();
        _hudTimer.Stop();
        if (!_postPlayCard.Visibility && !_postPlayRecsOverlay.Visibility && !_stillWatchingOverlay.IsOpen)
        {
            FocusManager.Instance.ClearFocus();
        }
        RepositionSubtitleBox();
    }

    public void TouchInteraction()
    {
        _lastInteractionTicks = Environment.TickCount64;
        if (_hudVisible && !_hudTimer.IsRunning())
        {
            _hudTimer.Start();
        }
    }

    public void DismissPauseOverlayToHud() => ShowHud();

    public void ToggleStreamInfoOverlay()
    {
        _debugStatsVisible = !_debugStatsVisible;
        if (_debugStatsVisible) _debugStatsOverlay.Show();
        else _debugStatsOverlay.Hide();
    }

    public void OpenSubtitlesShortcut()
    {
        ShowHud();
        _lastPopoverTriggerBtn = _subtitlesBtn;
        OpenPopover(NuvioPlayerPopover.PopoverMode.SubtitlesRoot);
    }

    public void OpenAudioShortcut()
    {
        ShowHud();
        _lastPopoverTriggerBtn = _audioBtn;
        OpenPopover(NuvioPlayerPopover.PopoverMode.Audio);
    }

    public void HandleQuickSeekFeedback(int deltaMs)
    {
        if (_hudVisible)
        {
            TouchInteraction();
            return;
        }
        int sec = deltaMs / 1000;
        _seekDeltaLabel.Text = sec >= 0 ? $"+{sec}s" : $"{sec}s";
        long pos = Math.Max(0, _player.LastPositionMs);
        long dur = Math.Max(0, _player.DurationMs);
        _seekMiniTimeLabel.Text = $"{FormatTime(pos)} / {FormatTime(dur)}";
        if (dur > 0)
        {
            _seekMiniPlayed.SizeWidth = (float)(648.0 * Math.Clamp((double)pos / dur, 0.0, 1.0));
        }
        _seekOverlay.Show();
        _seekOverlayTimer.Stop();
        _seekOverlayTimer.Start();
    }

    public void HandleSeekKeyDown(int dir, int tapStepMs = 10_000)
    {
        if (dir == 0 || _loadingOverlay.Visibility || _postPlayRecsOverlay.Visibility) return;
        TouchInteraction();

        long now = Environment.TickCount64;
        long curPos = Math.Max(0L, _player.LastPositionMs);
        long dur = Math.Max(0L, _player.DurationMs);
        bool isPlaying = _player.IsPlaying;

        var outcome = _shuttle.HandlePress(dir, curPos, dur, isPlaying, now, tapStepMs);
        if (outcome == ScrubPressOutcome.Ignored)
        {
            return;
        }

        _scrubCommitTimer.Stop();

        if (outcome == ScrubPressOutcome.ShuttleEntered)
        {
            EnterShuttleVisualMode();
        }
        else if (outcome == ScrubPressOutcome.ShuttleStepped && !_hudVisible)
        {
            ShowHud();
        }

        RenderCurrentScrubFeedback();

        if (!_scrubTickTimer.IsRunning())
        {
            _scrubTickTimer.Start();
        }
    }

    public void HandleSeekKeyUp()
    {
        if (!_shuttle.IsActive) return;
        bool shouldArmTapCommit = _shuttle.HandleKeyUp();
        if (shouldArmTapCommit)
        {
            _scrubTickTimer.Stop();
            _scrubCommitTimer.Stop();
            _scrubCommitTimer.Start();
        }
    }

    private void EnterShuttleVisualMode()
    {
        _scrubCommitTimer.Stop();
        _seekOverlay.Hide();
        _seekOverlayTimer.Stop();

        if (_player.IsPlaying)
        {
            _player.Pause();
        }

        if (!_hudVisible)
        {
            ShowHud();
        }
        else
        {
            FocusManager.Instance.SetCurrentFocusView(_scrubberFocusView);
        }
    }

    public void CommitScrub(bool resumePlayback = true) => CommitScrubIfActive(resumePlayback);

    public bool HandleBackKey()
    {
        // While video is loading, Back must ALWAYS immediately cancel loading & exit the player!
        if (_loadingOverlay.Visibility)
        {
            return false;
        }
        if (_shuttle.IsActive)
        {
            CancelScrub();
            return true;
        }
        if (_popover.HandleBack())
        {
            return true;
        }
        if (_trayTab != TrayTab.None)
        {
            if (_trayTab == TrayTab.Cast)
            {
                OpenTray(TrayTab.Info, focusTrayContent: true);
                return true;
            }
            CloseTray(restoreScrubberFocus: true);
            return true;
        }
        if (_stillWatchingOverlay.IsOpen)
        {
            _consecutiveAutoPlayCount = 0;
            _stillWatchingOverlay.Close(notifyExit: true);
            return true;
        }
        if (_postPlayCard.Visibility)
        {
            DismissPostPlay();
            return true;
        }
        if (_postPlayRecsOverlay.Visibility)
        {
            _postPlayRecsOverlay.Hide();
            return false;
        }
        if (_hudVisible && !_player.IsPaused)
        {
            HideHud();
            return true;
        }
        return false;
    }

    public void UpdateTelemetry(PlayerTelemetrySnapshot snap)
    {
        _lastSnap = snap;

        if (_loadingOverlay.Visibility)
        {
            _loadingOverlay.UpdateFromSnapshot(snap);
        }

        if (_debugStatsVisible)
        {
            _debugStatsOverlay.UpdateStats(snap);
        }

        UpdateLetterboxBars(snap);

        // Update Nuvio TV timeline & timestamps when HUD is visible (without overriding active scrub)
        if (_hudVisible && !_shuttle.IsActive)
        {
            long pos = Math.Max(0, snap.PositionMs);
            long dur = Math.Max(0, snap.DurationMs);
            RenderScrubberVisual(pos, dur, snap.BufferedPositionMs, scrubDeltaMs: null, scrubDir: 0, speedLabel: null);
        }
        else if (_hudVisible && _shuttle.IsActive && snap.DurationMs > 0)
        {
            double bufFrac = Math.Clamp((double)snap.BufferedPositionMs / snap.DurationMs, 0.0, 1.0);
            _scrubberBuffered.SizeWidth = (float)(1770.0 * bufFrac);
        }

        if (snap.HasVideoStarted)
        {
            _parentalGuideOverlay.ShowOnceForMeta(_currentMeta);
        }

        UpdateSkipIntervalVisibility(snap);
        UpdatePostPlayCountdownVisibility(snap);
    }

    public void ShowNextEpisodePrompt()
    {
        if (_nextEpisode is null) return;
        ShowPostPlayCard(_nextEpisode, countdownSec: _autoNextEnabled ? 8 : 15);
    }

    public void ShowPostPlayRecommendations(List<CatalogItem> recs)
    {
        if (recs.Count == 0) return;
        HideHud();
        _postPlayRecsOverlay.Open(recs);
    }

    private void OpenPopover(NuvioPlayerPopover.PopoverMode mode)
    {
        if (_trayTab != TrayTab.None) CloseTray(restoreScrubberFocus: false);
        var activeKey = $"{_activeRequest?.StreamAddonName}|{_activeRequest?.StreamName}|{_activeRequest?.Url}";
        _popover.BindContext(_player, _lastSnap, _availableStreams, activeKey, _subStyle);
        switch (mode)
        {
            case NuvioPlayerPopover.PopoverMode.SubtitlesRoot: _popover.OpenSubtitles(); break;
            case NuvioPlayerPopover.PopoverMode.Audio: _popover.OpenAudio(); break;
            case NuvioPlayerPopover.PopoverMode.Sources: _popover.OpenSources(); break;
            case NuvioPlayerPopover.PopoverMode.VideoOptions: _popover.OpenVideoOptions(); break;
        }
        TouchInteraction();
    }

    private void OpenTray(TrayTab tab, bool focusTrayContent = false)
    {
        _popover.Close(notifyCaller: false);
        _trayTab = tab;
        _mainBarGroup.Hide();

        float trayH = tab == TrayTab.Info ? 220f : 256f;
        float trayY = 1024f - trayH;
        _trayCard.PositionY = trayY;
        _trayCard.SizeHeight = trayH;
        _trayContentHost.SizeHeight = trayH;
        _pillsRow.PositionY = trayY - 74f;

        _trayCard.Show();
        RepositionSubtitleBox();
        HighlightActivePill(tab);

        ClearTrayContent();
        switch (tab)
        {
            case TrayTab.Info:
                BuildInfoTrayContent();
                break;
            case TrayTab.Cast:
                BuildCastTrayContent();
                break;
            case TrayTab.ContinueWatching:
                BuildContinueWatchingTrayContent();
                break;
            case TrayTab.Episodes:
                BuildEpisodesTrayContent();
                break;
        }

        // Bind pill Down -> preferred item (e.g. current episode) or first tray focusable item
        var targetTrayItem = _preferredTrayFocusItem ?? (_trayFocusableItems.Count > 0 ? _trayFocusableItems[0] : null);
        _infoPillBtn.DownFocusableView = targetTrayItem;
        _cwPillBtn.DownFocusableView = targetTrayItem;
        _episodesPillBtn.DownFocusableView = targetTrayItem;

        if (focusTrayContent && targetTrayItem is not null)
        {
            FocusManager.Instance.SetCurrentFocusView(targetTrayItem);
        }
    }

    private void CloseTray(bool restoreScrubberFocus)
    {
        _trayTab = TrayTab.None;
        _trayCard.Hide();
        ClearTrayContent();
        _pillsRow.PositionY = 976f;
        _mainBarGroup.Show();
        HighlightActivePill(TrayTab.None);
        RepositionSubtitleBox();

        _infoPillBtn.DownFocusableView = null;
        _cwPillBtn.DownFocusableView = null;
        _episodesPillBtn.DownFocusableView = null;

        if (restoreScrubberFocus && _hudVisible)
        {
            FocusManager.Instance.SetCurrentFocusView(_scrubberFocusView);
        }
    }

    // ── Tray Tab 1A: Informações (Exact Photo 5!) ──
    private void BuildInfoTrayContent()
    {
        var req = _activeRequest;
        var ep = _currentEpisode;
        var meta = _currentMeta;

        var thumbUrl = ep?.Thumbnail ?? req?.BackdropUrl ?? req?.PosterUrl;
        var thumb = new ImageView
        {
            Position = new Position(26, 36),
            Size = new Size(250, 144),
            FittingMode = FittingModeType.ScaleToFill
        };
        NuvioUiComponents.ApplyRoundedCorners(thumb, 18f);
        if (!string.IsNullOrWhiteSpace(thumbUrl))
        {
            _imageCache.LoadInto(thumb, thumbUrl, isBackdrop: true, desiredWidth: 250, desiredHeight: 144);
        }
        _trayContentHost.Add(thumb);

        var titleText = ep is not null && !string.IsNullOrWhiteSpace(ep.Title)
            ? ep.Title
            : (req?.Title ?? string.Empty);
        var titleLbl = new TextLabel
        {
            Position = new Position(300, 24),
            Size = new Size(1020, 36),
            Text = titleText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 27f,
            TextColor = Color.White,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        _trayContentHost.Add(titleLbl);

        var overview = !string.IsNullOrWhiteSpace(ep?.Overview)
            ? ep!.Overview!
            : (!string.IsNullOrWhiteSpace(req?.Overview) ? req!.Overview! : "Sem sinopse disponível para este título.");
        var overviewLbl = new TextLabel
        {
            Position = new Position(300, 64),
            Size = new Size(1010, 86),
            Text = overview,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.86f),
            MultiLine = true,
            Ellipsis = true
        };
        _trayContentHost.Add(overviewLbl);

        // Compact metadata line: Genre · T2, E5 · 24 min  [idade]  ★ 8.7 (sem 4K/HD/5.1/CC)
        var metaParts = new List<string>();
        var genres = req?.Genres is { Count: > 0 } ? req.Genres : (meta?.Genres ?? new List<string>());
        if (genres.Count > 0) metaParts.Add(genres[0]);
        if (ep is not null) metaParts.Add($"T{ep.Season}, E{ep.Episode}");
        else if (!string.IsNullOrWhiteSpace(req?.ReleaseYear)) metaParts.Add(req!.ReleaseYear!);
        long durMin = _player.DurationMs > 0 ? Math.Max(1, _player.DurationMs / 60_000) : (ep?.RuntimeMinutes ?? 0);
        if (durMin > 0) metaParts.Add($"{durMin} min");

        var metaStr = string.Join(" · ", metaParts);
        float metaTextW = Math.Min(560f, Math.Max(80f, NuvioUiComponents.EstimateBoldTextWidth(metaStr, 19f) + 6f));
        var metaLbl = new TextLabel
        {
            Position = new Position(300, 162),
            Size = new Size(metaTextW, 30),
            Text = metaStr,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.82f),
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(metaLbl, "bold");
        _trayContentHost.Add(metaLbl);

        float badgeX = 300f + metaTextW + 12f;
        var cert = req?.Certification ?? meta?.Certification;
        if (!string.IsNullOrWhiteSpace(cert))
        {
            var ageBadge = NuvioUiComponents.CreateAgeRatingBadge(cert!, badgeX, 165f, height: 24f);
            _trayContentHost.Add(ageBadge);
            badgeX += ageBadge.SizeWidth + 12f;
        }

        var epRating = !string.IsNullOrWhiteSpace(ep?.Rating) ? ep!.Rating : meta?.ImdbRating;
        if (!string.IsNullOrWhiteSpace(epRating))
        {
            var ratingLbl = new TextLabel
            {
                Position = new Position(badgeX, 162),
                Size = new Size(120, 30),
                Text = $"★ {epRating}",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 19f,
                TextColor = new Color(1f, 1f, 1f, 0.90f),
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(ratingLbl, "bold");
            _trayContentHost.Add(ratingLbl);
        }

        // Right-side stacked frosted action buttons (compact layout without cast button)
        var fromStartBtn = CreateTrayActionButton(1366f, 36f, 366f, 64f, L.T("player.from_beginning"), "ic_nuvio_play.svg", () =>
        {
            _player.SeekToMs(0);
            if (_player.IsPaused) _player.Resume();
            HideHud();
        });
        var goToShowBtn = CreateTrayActionButton(1366f, 118f, 366f, 64f, L.T("player.go_to_show"), "ic_nuvio_info.svg", () =>
        {
            ReturnToDetailsRequested?.Invoke();
        });

        fromStartBtn.UpFocusableView = _infoPillBtn;
        fromStartBtn.DownFocusableView = goToShowBtn;
        goToShowBtn.UpFocusableView = fromStartBtn;

        _trayFocusableItems.Add(fromStartBtn);
        _trayFocusableItems.Add(goToShowBtn);
        _trayContentHost.Add(fromStartBtn);
        _trayContentHost.Add(goToShowBtn);
    }

    // ── Tray Tab 1B: Elenco e Atores (when pressing Down from Informações!) ──
    private void BuildCastTrayContent()
    {
        var hdr = new TextLabel
        {
            Position = new Position(30, 18),
            Size = new Size(800, 32),
            Text = "Elenco e Atores   (▲ Voltar para Informações)",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.80f)
        };
        NuvioUiComponents.ApplyFontWeight(hdr, "semibold");
        _trayContentHost.Add(hdr);

        var members = _activeRequest?.CastMembers is { Count: > 0 }
            ? _activeRequest.CastMembers
            : (_currentMeta?.CastMembers is { Count: > 0 }
                ? _currentMeta.CastMembers
                : (_activeRequest?.Cast ?? _currentMeta?.Cast ?? new List<string>())
                    .Select(n => new CastMemberItem { Name = n, Character = string.Empty })
                    .ToList());

        var row = new NuvioScrollRow(1768f, 224f, itemWidth: 176f, gap: 24f, paddingLeft: 30f, paddingTop: 6f)
        {
            Position = new Position(0, 56)
        };
        _trayContentHost.Add(row);

        foreach (var m in members.Take(14))
        {
            var card = new NuvioFocusableCard(
                width: 176f, height: 204f,
                normalBackground: Color.Transparent,
                focusedBackground: new Color(1f, 1f, 1f, 0.14f),
                focusRingColor: Color.Transparent,
                cornerRadius: 22f, focusedScale: 1.06f, borderless: true);

            var avatarHolder = new View
            {
                Position = new Position(28, 8),
                Size = new Size(120, 120),
                BackgroundColor = NuvioThemeTokens.Surface,
                CornerRadius = NuvioThemeTokens.UniformRadius(60f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute
            };
            if (!string.IsNullOrWhiteSpace(m.ProfileUrl))
            {
                var img = new ImageView
                {
                    Size = new Size(120, 120),
                    FittingMode = FittingModeType.ScaleToFill
                };
                NuvioUiComponents.ApplyRoundedCorners(img, 60f);
                _imageCache.LoadInto(img, m.ProfileUrl, isBackdrop: false, desiredWidth: 120, desiredHeight: 120);
                avatarHolder.Add(img);
            }
            else
            {
                var initials = string.IsNullOrWhiteSpace(m.Name) ? "?" : m.Name[..1].ToUpperInvariant();
                avatarHolder.Add(new TextLabel
                {
                    Size = new Size(120, 120),
                    Text = initials,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 40f,
                    TextColor = Color.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            card.Add(avatarHolder);

            card.Add(new TextLabel
            {
                Position = new Position(6, 136),
                Size = new Size(164, 28),
                Text = m.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                Ellipsis = true
            });
            if (!string.IsNullOrWhiteSpace(m.Character))
            {
                card.Add(new TextLabel
                {
                    Position = new Position(6, 164),
                    Size = new Size(164, 24),
                    Text = m.Character,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 15f,
                    TextColor = new Color(1f, 1f, 1f, 0.64f),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Ellipsis = true
                });
            }

            card.KeyEvent += (_, e) =>
            {
                if (e.Key.State == Key.StateType.Down && e.Key.KeyPressedName == "Up")
                {
                    OpenTray(TrayTab.Info, focusTrayContent: true);
                    return true;
                }
                return false;
            };
            card.FocusGained += (_, _) => TouchInteraction();
            row.AddItem(card);
            _trayFocusableItems.Add(card);
        }
    }

    // ── Tray Tab 2: Continue Assistindo (All user's Continue Watching shows/movies!) ──
    private void BuildContinueWatchingTrayContent()
    {
        var items = WatchProgressEntry.DeduplicateForContinueWatching(_continueWatching, maxCount: 20, watchedItems: _watchedItems);

        if (items.Count == 0)
        {
            _trayContentHost.Add(new TextLabel
            {
                Position = new Position(36, 110),
                Size = new Size(1696, 48),
                Text = "Nenhuma outra série ou filme em Continue Assistindo.",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 23f,
                TextColor = new Color(1f, 1f, 1f, 0.72f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        var row = new NuvioScrollRow(1768f, 232f, itemWidth: 344f, gap: 22f, paddingLeft: 28f, paddingTop: 14f, clipToBounds: true)
        {
            Position = new Position(0, 12)
        };
        _trayContentHost.Add(row);

        foreach (var wp in items)
        {
            var captured = wp;
            var card = new NuvioFocusableCard(
                width: 344f, height: 194f,
                normalBackground: Color.Black,
                focusedBackground: Color.Black,
                focusRingColor: Color.Transparent,
                cornerRadius: 20f, focusedScale: 1.07f, borderless: true, enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(card, 20f);

            var img = new ImageView
            {
                Size = new Size(344, 194),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(img, 20f);
            var art = wp.Backdrop ?? wp.Poster;
            if (!string.IsNullOrWhiteSpace(art))
            {
                _imageCache.LoadInto(img, art, isBackdrop: true, desiredWidth: 344, desiredHeight: 194);
            }
            card.Add(img);

            card.Add(PlayerVisualHelper.CreateVerticalGradient(
                0f, 84f, 344f, 110f,
                NuvioThemeTokens.BottomRadius(20f),
                (0.0f, Color.Transparent),
                (1.0f, Color.Black)));

            var nameLbl = new TextLabel
            {
                Position = new Position(16, 126),
                Size = new Size(312, 30),
                Text = wp.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = Color.White,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(nameLbl, "bold");
            card.Add(nameLbl);

            long remMin = wp.DurationMs > wp.PositionMs ? Math.Max(1, (wp.DurationMs - wp.PositionMs) / 60_000) : 0;
            var subText = wp.Season is > 0 && wp.Episode is > 0
                ? (remMin > 0 ? $"▶  T{wp.Season}, E{wp.Episode} · {remMin} min" : $"▶  T{wp.Season}, E{wp.Episode}")
                : (remMin > 0 ? $"▶  {remMin} min restantes" : "▶  Continuar");
            card.Add(new TextLabel
            {
                Position = new Position(16, 158),
                Size = new Size(312, 24),
                Text = subText,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 16f,
                TextColor = new Color(1f, 1f, 1f, 0.84f),
                Ellipsis = true
            });

            card.UpFocusableView = _cwPillBtn;
            card.FocusGained += (_, _) => TouchInteraction();
            card.Activated += (_, _) =>
            {
                HideHud();
                SwitchContinueWatchingRequested?.Invoke(captured);
            };
            row.AddItem(card);
            _trayFocusableItems.Add(card);
        }
    }

    // ── Tray Tab 3: Episódios (Current Season horizontal cards for Series) ──
    private void BuildEpisodesTrayContent()
    {
        if (_currentMeta is null || _currentMeta.Videos.Count == 0) return;
        int season = _currentEpisode?.Season ?? _currentMeta.Videos.Select(v => v.Season).DefaultIfEmpty(1).Min();
        var eps = _currentMeta.Videos.Where(v => v.Season == season).OrderBy(v => v.Episode).ToList();

        var row = new NuvioScrollRow(1768f, 232f, itemWidth: 344f, gap: 22f, paddingLeft: 28f, paddingTop: 14f, clipToBounds: true)
        {
            Position = new Position(0, 12)
        };
        _trayContentHost.Add(row);

        int currentIndex = -1;
        View? currentCard = null;

        for (int i = 0; i < eps.Count; i++)
        {
            var ep = eps[i];
            var captured = ep;
            bool isCurrent = _currentEpisode is not null && ep.Season == _currentEpisode.Season && ep.Episode == _currentEpisode.Episode;
            bool isWatched = _watchedEpisodeKeys.Contains($"{_currentMeta.Id}:{ep.Season}:{ep.Episode}");

            var card = new NuvioFocusableCard(
                width: 344f, height: 194f,
                normalBackground: Color.Black,
                focusedBackground: Color.Black,
                focusRingColor: Color.Transparent,
                cornerRadius: 20f, focusedScale: 1.07f, borderless: true, enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(card, 20f);

            var img = new ImageView
            {
                Size = new Size(344, 194),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(img, 20f);
            var thumb = ep.Thumbnail ?? _currentMeta.Background ?? _currentMeta.Poster;
            if (!string.IsNullOrWhiteSpace(thumb))
            {
                _imageCache.LoadInto(img, thumb, isBackdrop: true, desiredWidth: 344, desiredHeight: 194);
            }
            card.Add(img);

            card.Add(PlayerVisualHelper.CreateVerticalGradient(
                0f, 84f, 344f, 110f,
                NuvioThemeTokens.BottomRadius(20f),
                (0.0f, Color.Transparent),
                (1.0f, Color.Black)));

            var statusPrefix = isCurrent ? "● Assistindo · " : (isWatched ? "✓ " : string.Empty);
            var titleLbl = new TextLabel
            {
                Position = new Position(16, 126),
                Size = new Size(312, 30),
                Text = $"{statusPrefix}E{ep.Episode} · {(string.IsNullOrWhiteSpace(ep.Title) ? $"Episódio {ep.Episode}" : ep.Title)}",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = Color.White,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
            card.Add(titleLbl);

            card.Add(new TextLabel
            {
                Position = new Position(16, 158),
                Size = new Size(312, 24),
                Text = $"Temporada {ep.Season}" + (ep.RuntimeMinutes is > 0 ? $" · {ep.RuntimeMinutes} min" : string.Empty),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 16f,
                TextColor = isCurrent ? NuvioThemeTokens.Info : new Color(1f, 1f, 1f, 0.78f),
                Ellipsis = true
            });

            card.UpFocusableView = _episodesPillBtn;
            card.FocusGained += (_, _) => TouchInteraction();
            card.Activated += (_, _) =>
            {
                HideHud();
                PlayEpisodeRequested?.Invoke(captured);
            };
            row.AddItem(card);
            _trayFocusableItems.Add(card);

            if (isCurrent)
            {
                currentIndex = i;
                currentCard = card;
            }
        }

        if (currentIndex >= 0 && currentCard is not null)
        {
            row.ScrollToIndex(currentIndex, animate: false);
            _preferredTrayFocusItem = currentCard;
        }
    }

    private void WireBaseHudFocus()
    {
        bool showSources = _sourcesBtn.Visibility;
        bool showEps = _episodesPillBtn.Visibility;

        _videoOptionsBtn.RightFocusableView = _subtitlesBtn;
        _subtitlesBtn.LeftFocusableView = _videoOptionsBtn;
        _subtitlesBtn.RightFocusableView = _audioBtn;
        _audioBtn.LeftFocusableView = _subtitlesBtn;
        _audioBtn.RightFocusableView = showSources ? _sourcesBtn : _audioBtn;
        _sourcesBtn.LeftFocusableView = _audioBtn;

        _videoOptionsBtn.DownFocusableView = _scrubberFocusView;
        _subtitlesBtn.DownFocusableView = _scrubberFocusView;
        _audioBtn.DownFocusableView = _scrubberFocusView;
        _sourcesBtn.DownFocusableView = _scrubberFocusView;

        _scrubberFocusView.UpFocusableView = _subtitlesBtn;
        _scrubberFocusView.DownFocusableView = _infoPillBtn;

        _infoPillBtn.UpFocusableView = _scrubberFocusView;
        _infoPillBtn.RightFocusableView = _cwPillBtn;
        _cwPillBtn.UpFocusableView = _scrubberFocusView;
        _cwPillBtn.LeftFocusableView = _infoPillBtn;
        _cwPillBtn.RightFocusableView = showEps ? _episodesPillBtn : _cwPillBtn;
        _episodesPillBtn.UpFocusableView = _scrubberFocusView;
        _episodesPillBtn.LeftFocusableView = _cwPillBtn;

        // Pressing Up from any pill closes the expanded tray smoothly back to the scrubber
        bool OnPillUp(object s, KeyEventArgs e)
        {
            if (e.Key.State == Key.StateType.Down && e.Key.KeyPressedName == "Up" && _trayTab != TrayTab.None)
            {
                CloseTray(restoreScrubberFocus: true);
                return true;
            }
            return false;
        }
        _infoPillBtn.KeyEvent -= OnPillUp;
        _cwPillBtn.KeyEvent -= OnPillUp;
        _episodesPillBtn.KeyEvent -= OnPillUp;
        _infoPillBtn.KeyEvent += OnPillUp;
        _cwPillBtn.KeyEvent += OnPillUp;
        _episodesPillBtn.KeyEvent += OnPillUp;
    }

    private bool OnScrubTick()
    {
        if (!_shuttle.IsActive)
        {
            _scrubTickTimer.Stop();
            return false;
        }

        long now = Environment.TickCount64;
        long dur = Math.Max(0L, _player.DurationMs);
        var (stillActive, justEnteredShuttle, hitBoundary) = _shuttle.AdvanceTick(now, dur);
        if (!stillActive)
        {
            _scrubTickTimer.Stop();
            return false;
        }

        if (justEnteredShuttle)
        {
            EnterShuttleVisualMode();
        }

        if (!_shuttle.IsShuttleActive)
        {
            return true;
        }

        if (now - _lastScrubTouchTicks >= 500)
        {
            _lastScrubTouchTicks = now;
            TouchInteraction();
        }

        RenderCurrentScrubFeedback();

        if (hitBoundary)
        {
            CommitScrubIfActive(resumePlayback: _shuttle.WasPlayingBeforeScrub);
            return false;
        }

        return true;
    }

    private void RenderCurrentScrubFeedback()
    {
        long targetPos = (long)Math.Round(_shuttle.TargetMs);
        long dur = Math.Max(0L, _player.DurationMs);
        long deltaMs = targetPos - _shuttle.OriginMs;

        if (_hudVisible || _shuttle.IsShuttleActive)
        {
            RenderScrubberVisual(targetPos, dur, _lastSnap?.BufferedPositionMs ?? 0L, deltaMs, _shuttle.Direction, _shuttle.SpeedLabel);
            return;
        }

        // Toque rápido com HUD oculto: atualiza a pílula discreta de salto (±10s, ±20s...)
        int deltaSec = (int)Math.Round(deltaMs / 1000.0);
        string deltaStr = deltaSec >= 0 ? $"+{deltaSec}s" : $"{deltaSec}s";
        string timeStr = $"{FormatTime(targetPos)} / {FormatTime(dur)}";
        if (!string.Equals(_lastMiniDeltaRendered, deltaStr, StringComparison.Ordinal))
        {
            _lastMiniDeltaRendered = deltaStr;
            _seekDeltaLabel.Text = deltaStr;
        }
        if (!string.Equals(_lastMiniTimeRendered, timeStr, StringComparison.Ordinal))
        {
            _lastMiniTimeRendered = timeStr;
            _seekMiniTimeLabel.Text = timeStr;
        }
        if (dur > 0)
        {
            _seekMiniPlayed.SizeWidth = (float)(648.0 * Math.Clamp((double)targetPos / dur, 0.0, 1.0));
        }
        if (!_seekOverlay.Visibility) _seekOverlay.Show();
        _seekOverlayTimer.Stop();
        _seekOverlayTimer.Start();
    }

    private void RenderScrubberVisual(long pos, long dur, long bufferedPos, long? scrubDeltaMs, int scrubDir, string? speedLabel)
    {
        long rem = Math.Max(0L, dur - pos);

        string elapsedText;
        if (scrubDeltaMs is { } delta)
        {
            string arrow = (scrubDir != 0 ? scrubDir : (delta >= 0 ? 1 : -1)) >= 0 ? "⏩" : "⏪";
            string sign = delta >= 0 ? "+" : "-";
            string deltaFmt = FormatTime(Math.Abs(delta));
            elapsedText = string.IsNullOrEmpty(speedLabel)
                ? $"{FormatTime(pos)}  {arrow} {sign}{deltaFmt}"
                : $"{FormatTime(pos)}  {arrow} {speedLabel}  {sign}{deltaFmt}";
        }
        else
        {
            string glyph = _player.IsPaused ? "❚❚" : "▶";
            elapsedText = $"{FormatTime(pos)}  {glyph}";
        }
        if (!string.Equals(_lastElapsedRendered, elapsedText, StringComparison.Ordinal))
        {
            _lastElapsedRendered = elapsedText;
            _elapsedTimeLabel.Text = elapsedText;
        }

        string remainingText = dur > 0 ? $"-{FormatTime(rem)}" : "--:--";
        if (!string.Equals(_lastRemainingRendered, remainingText, StringComparison.Ordinal))
        {
            _lastRemainingRendered = remainingText;
            _remainingTimeLabel.Text = remainingText;
        }

        if (dur > 0)
        {
            double frac = Math.Clamp((double)pos / dur, 0.0, 1.0);
            double bufFrac = Math.Clamp((double)bufferedPos / dur, 0.0, 1.0);
            float playedW = (float)(1770.0 * frac);
            _scrubberPlayed.SizeWidth = playedW;
            _scrubberBuffered.SizeWidth = (float)(1770.0 * bufFrac);
            _scrubberThumb.PositionX = Math.Clamp(playedW - (_scrubberThumb.SizeWidth / 2f), 0f, 1770f - _scrubberThumb.SizeWidth);
        }
    }

    private void CommitScrubIfActive(bool resumePlayback = true)
    {
        if (!_shuttle.IsActive) return;
        bool wasShuttle = _shuttle.IsShuttleActive;
        long targetPos = (long)Math.Round(_shuttle.TargetMs);
        ResetScrubState();
        // Só solicita retomada automática se estava no modo shuttle (pausado durante corrida)
        _player.SeekToMs(targetPos, resumeAfterSeek: wasShuttle && resumePlayback);
        long dur = Math.Max(0L, _player.DurationMs);
        if (_hudVisible)
        {
            RenderScrubberVisual(targetPos, dur, _lastSnap?.BufferedPositionMs ?? 0L, null, 0, null);
        }
        TouchInteraction();
    }

    private void CancelScrub()
    {
        if (!_shuttle.IsActive) return;
        long originPos = _shuttle.OriginMs;
        bool shouldResume = _shuttle.IsShuttleActive && _shuttle.WasPlayingBeforeScrub;
        long dur = Math.Max(0L, _player.DurationMs);
        ResetScrubState();
        _seekOverlay.Hide();
        if (_hudVisible)
        {
            RenderScrubberVisual(originPos, dur, _lastSnap?.BufferedPositionMs ?? 0L, null, 0, null);
        }
        if (shouldResume)
        {
            _player.Resume();
        }
        TouchInteraction();
    }

    private void ResetScrubState()
    {
        _scrubTickTimer.Stop();
        _scrubCommitTimer.Stop();
        _shuttle.Reset();
    }

    private bool OnScrubberKeyEvent(object source, KeyEventArgs e)
    {
        var k = e.Key.KeyPressedName;

        if (k is "Left" or "Right")
        {
            if (e.Key.State == Key.StateType.Down)
            {
                HandleSeekKeyDown(k == "Right" ? 1 : -1);
                return true;
            }
            if (e.Key.State == Key.StateType.Up)
            {
                HandleSeekKeyUp();
                return true;
            }
            return false;
        }

        if (e.Key.State != Key.StateType.Down) return false;
        TouchInteraction();

        if (k is "Return" or "KP_Enter" or "Enter" or "Select")
        {
            if (_shuttle.IsActive)
            {
                CommitScrubIfActive(resumePlayback: true);
                return true;
            }
            _player.TogglePlayPause();
            return true;
        }
        return false;
    }

    private (View Box, TextLabel Label) CreateSubtitleZone(VerticalAlignment defaultVAlign)
    {
        var box = new View
        {
            Position = new Position(160, 700),
            Size = new Size(1600, 120),
            BackgroundColor = Color.Transparent,
            CornerRadius = NuvioThemeTokens.UniformRadius(14f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        var label = new TextLabel
        {
            Position = new Position(28, 10),
            Size = new Size(1544, 100),
            Text = string.Empty,
            EnableMarkup = true,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = _subStyle.FontSize,
            TextColor = Color.White,
            MultiLine = true,
            Ellipsis = false,
            LineWrapMode = LineWrapMode.Word,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = defaultVAlign,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f)
        };
        NuvioUiComponents.ApplyFontWeight(label, _subStyle.Bold ? "bold" : "semibold");
        box.Add(label);
        box.Hide();
        return (box, label);
    }

    private void OnSubtitleFrameChanged(SubtitleRenderFrame frame)
    {
        _activeSubtitleFrame = frame ?? SubtitleRenderFrame.Empty;
        RepositionSubtitleBox();
    }

    private void OnLibassFrameRendered(LibassFrameResult frame)
    {
        if (!frame.Changed) return;
        if (!frame.HasImage || (frame.Band0 is null && frame.Band1 is null))
        {
            _libassBand0.HideTransient();
            _libassBand1.HideTransient();
            return;
        }

        try
        {
            // Cast explícito para float: evita divisão inteira (1920 / 1280 == 1 em vez de 1.5f!)
            float scaleX = (float)NuvioThemeTokens.ViewportWidth / Math.Max(1, frame.CanvasWidth);
            float scaleY = (float)NuvioThemeTokens.ViewportHeight / Math.Max(1, frame.CanvasHeight);

            if (frame.Band0 is { } b0 && b0.ByteCount > 0 && b0.Width > 0 && b0.Height > 0)
            {
                if (!_libassBand0.Present(b0, scaleX, scaleY, ComputeLibassBandTargetY))
                {
                    _libassBand0.HideTransient();
                }
            }
            else
            {
                _libassBand0.HideTransient();
            }

            if (frame.Band1 is { } b1 && b1.ByteCount > 0 && b1.Width > 0 && b1.Height > 0)
            {
                if (!_libassBand1.Present(b1, scaleX, scaleY, ComputeLibassBandTargetY))
                {
                    _libassBand1.HideTransient();
                }
            }
            else
            {
                _libassBand1.HideTransient();
            }

            if (!_hasLoggedFirstLibassFrame && frame.Band0 is { } firstB0)
            {
                _hasLoggedFirstLibassFrame = true;
                int bands = frame.Band1 is not null ? 2 : 1;
                NuvioDiagnosticsLog.Write("SUB", $"libass frame exibido ({bands} banda(s), canvas={frame.CanvasWidth}x{frame.CanvasHeight}): {firstB0.Width}x{firstB0.Height} em ({firstB0.X},{firstB0.Y})");
            }
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SUB", $"Erro ao exibir frame libass no NUI: {ex.GetType().Name}: {ex.Message}");
            ClearLibassLayer();
        }
    }

    private float ComputeLibassBandTargetY(float baseY, float baseH)
    {
        bool shouldLiftForControls = _hudVisible || _trayTab != TrayTab.None;
        float safeBottomY = _trayTab != TrayTab.None ? 616f : 748f;
        if (shouldLiftForControls && baseY >= 560f && baseY + baseH > safeBottomY)
        {
            return Math.Max(420f, safeBottomY - baseH);
        }
        return baseY;
    }

    private void UpdateLibassPosition()
    {
        _libassBand0.RefreshPosition(ComputeLibassBandTargetY);
        _libassBand1.RefreshPosition(ComputeLibassBandTargetY);
    }

    private void ClearLibassLayer()
    {
        _hasLoggedFirstLibassFrame = false;
        _libassBand0.ClearAndDisposeAll();
        _libassBand1.ClearAndDisposeAll();
    }

    /// <summary>
    /// Ping-pong double-buffered ImageView pair for flicker-free DALi GPU texture swaps at 24–30 FPS.
    /// Keeps the current frame visible while staging the next PixelData on the inactive ImageView,
    /// swaps atomically when ResourceReady, and defers PixelData disposal by 6 frames (~200ms)
    /// so Samsung's triple-buffered Wayland/DALi render thread never reads a disposed texture.
    /// </summary>
    private sealed class LibassBandSlotPair
    {
        private const int RetireQueueDepth = 6;
        private const int MinRetireQueueDepth = 2;
        private const long MaxRetireQueueBytes = 12L * 1024 * 1024; // limita fila de descarte a 12 MB em frames full-screen
        private readonly ImageView[] _views = new ImageView[2];
        private readonly ImageUrl?[] _urls = new ImageUrl?[2];
        private readonly PixelData?[] _datas = new PixelData?[2];
        private readonly int[] _slotBytes = new int[2];
        private readonly Queue<(ImageUrl Url, PixelData Data, int Bytes)> _retireQueue = new();
        private long _retireBytes;

        private int _activeIndex = -1;
        private int _pendingIndex = -1;
        private int _swapGen;
        private bool _isVisible;
        private float _baseX;
        private float _baseY;
        private float _baseW;
        private float _baseH;

        public LibassBandSlotPair(View parent)
        {
            for (int i = 0; i < 2; i++)
            {
                int slotIdx = i;
                var iv = new ImageView
                {
                    Position = new Position(0, 0),
                    Size = new Size(0, 0),
                    BackgroundColor = Color.Transparent,
                    FittingMode = FittingModeType.ScaleToFill,
                    SynchronousLoading = true,
                    PreMultipliedAlpha = true
                };
                iv.Hide();
                iv.ResourceReady += (_, _) => OnSlotResourceReady(slotIdx);
                parent.Add(iv);
                _views[i] = iv;
            }
        }

        public bool Present(
            LibassBandResult band,
            float scaleX,
            float scaleY,
            Func<float, float, float> computeTargetY)
        {
            int expectedBytes = band.Width * band.Height * 4;
            if (expectedBytes <= 0 || band.ByteCount < expectedBytes || band.RgbaBytes.Length < expectedBytes)
            {
                return false;
            }

            using var pb = new PixelBuffer((uint)band.Width, (uint)band.Height, PixelFormat.RGBA8888);
            IntPtr dstPtr = pb.GetBuffer();
            if (dstPtr == IntPtr.Zero) return false;

            System.Runtime.InteropServices.Marshal.Copy(band.RgbaBytes, 0, dstPtr, expectedBytes);
            var nextPixelData = PixelBuffer.Convert(pb);
            var nextImageUrl = nextPixelData.GenerateUrl();

            int stagingIdx = _activeIndex == 0 ? 1 : 0;
            var stagingView = _views[stagingIdx];

            // Retire previous texture owned by staging slot into byte-bounded ring (never dispose immediately!)
            if (_urls[stagingIdx] is { } oldUrl && _datas[stagingIdx] is { } oldData)
            {
                int oldBytes = _slotBytes[stagingIdx];
                _retireQueue.Enqueue((oldUrl, oldData, oldBytes));
                _retireBytes += oldBytes;
            }
            _urls[stagingIdx] = nextImageUrl;
            _datas[stagingIdx] = nextPixelData;
            _slotBytes[stagingIdx] = expectedBytes;

            bool isNativeScale = MathF.Abs(scaleX - 1f) < 0.001f && MathF.Abs(scaleY - 1f) < 0.001f;
            if (isNativeScale)
            {
                _baseX = band.X;
                _baseY = band.Y;
                _baseW = band.Width;
                _baseH = band.Height;
            }
            else
            {
                float x0 = MathF.Round(band.X * scaleX);
                float y0 = MathF.Round(band.Y * scaleY);
                float x1 = MathF.Round((band.X + band.Width) * scaleX);
                float y1 = MathF.Round((band.Y + band.Height) * scaleY);
                _baseX = x0;
                _baseY = y0;
                _baseW = MathF.Max(1f, x1 - x0);
                _baseH = MathF.Max(1f, y1 - y0);
            }
            float targetY = computeTargetY(_baseY, _baseH);

            // Posição e tamanho configurados ANTES do swap enquanto o slot ativo permanece 100% visível (Opacity=1).
            // Mantém o slot staging no scene graph (Show + Opacity=0) para o DALi carregar a textura sem culling!
            stagingView.Opacity = 0f;
            stagingView.Position = new Position(_baseX, targetY);
            stagingView.Size = new Size(_baseW, _baseH);
            stagingView.Show();

            int gen = ++_swapGen;
            _isVisible = true;
            _pendingIndex = stagingIdx;

            // ImageMap explícito garante PremultipliedAlpha=true em CADA troca de visual no DALi
            // (evita double-premultiplication de alpha em bordas/máscaras semi-transparentes e fontes finas!)
            using var visualMap = new PropertyMap();
            using var pvType = new PropertyValue((int)Visual.Type.Image);
            using var pvUrl = new PropertyValue(nextImageUrl.ToString());
            using var pvFit = new PropertyValue((int)FittingModeType.ScaleToFill);
            using var pvSample = new PropertyValue((int)SamplingModeType.Linear);
            using var pvSync = new PropertyValue(true);
            using var pvPremul = new PropertyValue(true);
            visualMap.Add(Visual.Property.Type, pvType);
            visualMap.Add(ImageVisualProperty.URL, pvUrl);
            visualMap.Add(ImageVisualProperty.FittingMode, pvFit);
            visualMap.Add(ImageVisualProperty.SamplingMode, pvSample);
            visualMap.Add(ImageVisualProperty.SynchronousLoading, pvSync);
            visualMap.Add(Visual.Property.PremultipliedAlpha, pvPremul);
            stagingView.Image = visualMap;
            stagingView.PreMultipliedAlpha = true;

            if (_pendingIndex == stagingIdx && _swapGen == gen && stagingView.IsResourceReady())
            {
                CommitSwap(stagingIdx);
            }

            DrainRetireQueue(RetireQueueDepth);
            return true;
        }

        private void OnSlotResourceReady(int slotIdx)
        {
            if (!_isVisible || _pendingIndex != slotIdx) return;
            CommitSwap(slotIdx);
        }

        private void CommitSwap(int nextIdx)
        {
            int prevIdx = _activeIndex;
            _pendingIndex = -1;
            _activeIndex = nextIdx;
            _views[nextIdx].Opacity = 1f;
            _views[nextIdx].Show();
            if (prevIdx >= 0 && prevIdx != nextIdx)
            {
                _views[prevIdx].Opacity = 0f;
            }
        }

        public void RefreshPosition(Func<float, float, float> computeTargetY)
        {
            if (!_isVisible) return;
            float targetY = computeTargetY(_baseY, _baseH);
            if (_activeIndex >= 0)
            {
                _views[_activeIndex].Position = new Position(_baseX, targetY);
            }
            if (_pendingIndex >= 0 && _pendingIndex != _activeIndex)
            {
                _views[_pendingIndex].Position = new Position(_baseX, targetY);
            }
        }

        public void HideTransient()
        {
            _swapGen++;
            _pendingIndex = -1;
            _isVisible = false;
            _views[0].Opacity = 0f;
            _views[1].Opacity = 0f;
            _views[0].Hide();
            _views[1].Hide();
        }

        public void ClearAndDisposeAll()
        {
            _swapGen++;
            _pendingIndex = -1;
            _activeIndex = -1;
            _isVisible = false;
            for (int i = 0; i < 2; i++)
            {
                _views[i].Opacity = 0f;
                _views[i].ResourceUrl = string.Empty;
                _views[i].Hide();
                if (_urls[i] is { } u && _datas[i] is { } d)
                {
                    int b = _slotBytes[i];
                    _retireQueue.Enqueue((u, d, b));
                    _retireBytes += b;
                }
                _urls[i] = null;
                _datas[i] = null;
                _slotBytes[i] = 0;
            }
            DrainRetireQueue(0);
        }

        private void DrainRetireQueue(int keepCount)
        {
            while (_retireQueue.Count > keepCount ||
                   (keepCount > 0 && _retireQueue.Count > MinRetireQueueDepth && _retireBytes > MaxRetireQueueBytes))
            {
                var (u, d, b) = _retireQueue.Dequeue();
                _retireBytes = Math.Max(0, _retireBytes - b);
                try { u.Dispose(); } catch { }
                try { d.Dispose(); } catch { }
            }
        }
    }

    private void ApplySubtitleStyle(SubtitleStyleConfig cfg)
    {
        _subStyle = cfg;
        _player.FilterSdhSubtitles = cfg.FilterSdh;
        ApplyStyleToSubtitleZone(_topSubtitleBox, _topSubtitleLabel, cfg);
        ApplyStyleToSubtitleZone(_midSubtitleBox, _midSubtitleLabel, cfg);
        ApplyStyleToSubtitleZone(_subtitleBox, _subtitleLabel, cfg);
        RepositionSubtitleBox();
    }

    private static void ApplyStyleToSubtitleZone(View box, TextLabel label, SubtitleStyleConfig cfg)
    {
        label.FontFamily = cfg.FontFamilyKey switch
        {
            "serif" => "Georgia",
            "mono" => "DejaVu Sans Mono",
            _ => NuvioThemeTokens.PrimaryFontFamily
        };
        label.PixelSize = Math.Clamp(cfg.FontSize, 24, 56);
        label.Ellipsis = false;
        label.MultiLine = true;
        label.LineWrapMode = LineWrapMode.Word;
        label.EnableMarkup = true;
        NuvioUiComponents.ApplyFontWeight(label, cfg.Bold ? "bold" : "semibold");
        label.TextColor = NuvioThemeTokens.FromHex(cfg.ColorHex, Math.Clamp(cfg.TextOpacity, 0.4f, 1.0f));
        box.BackgroundColor = cfg.BackgroundAlpha > 0.05f
            ? new Color(0f, 0f, 0f, Math.Clamp(cfg.BackgroundAlpha, 0f, 0.9f))
            : Color.Transparent;
        float strength = Math.Clamp(cfg.ShadowStrength, 0f, 2.0f);
        label.TextShadow = cfg.OutlineEnabled && strength > 0.05f
            ? new TextShadow(NuvioThemeTokens.FromHex(cfg.OutlineColorHex), new Vector2(0f, 2f * strength), 6f * strength)
            : new TextShadow(Color.Transparent, new Vector2(0f, 0f), 0f);
    }

    private void RepositionSubtitleBox()
    {
        UpdateLibassPosition();
        if (_activeSubtitleFrame.IsEmpty)
        {
            _topSubtitleLabel.Text = string.Empty;
            _midSubtitleLabel.Text = string.Empty;
            _subtitleLabel.Text = string.Empty;
            _topSubtitleBox.Hide();
            _midSubtitleBox.Hide();
            _subtitleBox.Hide();
            return;
        }

        RenderSubtitleZone(SubtitleVerticalPosition.Top, _topSubtitleBox, _topSubtitleLabel);
        RenderSubtitleZone(SubtitleVerticalPosition.Middle, _midSubtitleBox, _midSubtitleLabel);
        RenderSubtitleZone(SubtitleVerticalPosition.Bottom, _subtitleBox, _subtitleLabel);
    }

    private void RenderSubtitleZone(SubtitleVerticalPosition zone, View box, TextLabel label)
    {
        var zoneBlocks = _activeSubtitleFrame.Blocks
            .Where(b => b.Vertical == zone && !string.IsNullOrWhiteSpace(b.PlainText))
            .ToList();

        if (zoneBlocks.Count == 0)
        {
            label.Text = string.Empty;
            box.Hide();
            return;
        }

        var plainText = string.Join("\n", zoneBlocks.Select(b => b.PlainText));
        var markupText = string.Join("\n", zoneBlocks.Select(b => b.MarkupText));
        var hAlign = zoneBlocks[0].Horizontal;

        label.Text = markupText;
        label.HorizontalAlignment = hAlign switch
        {
            SubtitleHorizontalPosition.Start => HorizontalAlignment.Begin,
            SubtitleHorizontalPosition.End => HorizontalAlignment.End,
            _ => HorizontalAlignment.Center
        };

        const float sideInset = 96f; // 5% de 1920px igual ao StyledSubtitleOverlay.kt
        const float topInset = 86f;  // 8% de 1080px igual ao StyledSubtitleOverlay.kt
        const float maxTextWidth = 1544f;
        const float padX = 28f;
        const float padY = 12f;
        float fontPx = Math.Clamp(_subStyle.FontSize, 24, 56);
        float lineHeight = fontPx * 1.38f;

        int estimatedLines = 1;
        float longestLinePx = 280f;
        var rawLines = plainText.Split('\n');
        int totalLines = 0;
        foreach (var rawLine in rawLines)
        {
            float lineWidth = rawLine.Length * fontPx * 0.56f;
            if (lineWidth > longestLinePx) longestLinePx = lineWidth;
            int wrapped = Math.Max(1, (int)Math.Ceiling(lineWidth / maxTextWidth));
            totalLines += wrapped;
        }
        estimatedLines = Math.Clamp(totalLines, 1, 6);

        bool hasBg = _subStyle.BackgroundAlpha > 0.05f;
        float boxWidth = hasBg
            ? Math.Clamp(longestLinePx + padX * 2f + 32f, 360f, maxTextWidth + padX * 2f)
            : (maxTextWidth + padX * 2f);
        float labelWidth = boxWidth - padX * 2f;
        float naturalHeight = 0f;
        try
        {
            naturalHeight = label.GetHeightForWidth(labelWidth);
        }
        catch
        {
            naturalHeight = 0f;
        }

        float contentHeight = Math.Max(naturalHeight, estimatedLines * lineHeight + 10f);
        float labelHeight = Math.Clamp(contentHeight + 16f, lineHeight + 16f, 440f);
        float boxHeight = labelHeight + padY * 2f;

        float posX = hAlign switch
        {
            SubtitleHorizontalPosition.Start => sideInset,
            SubtitleHorizontalPosition.End => NuvioThemeTokens.ViewportWidth - sideInset - boxWidth,
            _ => (NuvioThemeTokens.ViewportWidth - boxWidth) / 2f
        };

        float bottomBaselineY = _trayTab != TrayTab.None
            ? 616f
            : (_hudVisible ? 748f : Math.Clamp(1026f - _subStyle.BottomOffset * 6f, 820f, 1044f));

        float posY = zone switch
        {
            SubtitleVerticalPosition.Top => topInset,
            SubtitleVerticalPosition.Middle => Math.Max(topInset, (NuvioThemeTokens.ViewportHeight - boxHeight) / 2f),
            _ => Math.Max(topInset, bottomBaselineY - boxHeight)
        };

        box.SizeWidth = boxWidth;
        box.SizeHeight = boxHeight;
        box.PositionX = posX;
        box.PositionY = posY;

        label.PositionX = padX;
        label.PositionY = padY;
        label.SizeWidth = labelWidth;
        label.SizeHeight = labelHeight;
        label.VerticalAlignment = hasBg
            ? VerticalAlignment.Center
            : (zone == SubtitleVerticalPosition.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom);

        box.Show();
    }

    private void UpdateSkipIntervalVisibility(PlayerTelemetrySnapshot snap)
    {
        if (_skipIntervals.Count == 0 || !snap.HasVideoStarted || _popover.IsOpen || _trayTab != TrayTab.None)
        {
            _skipBtn.Hide();
            return;
        }

        long pos = snap.PositionMs;
        var match = _skipIntervals.FirstOrDefault(seg =>
            pos >= seg.StartMs && pos < seg.EndMs - 1500 &&
            !_dismissedSkipKeys.Contains($"{seg.Type}:{seg.StartMs}"));

        if (match is null)
        {
            _activeSkipInterval = null;
            _skipAutoHidden = false;
            _skipBtn.Hide();
            return;
        }

        if (!ReferenceEquals(_activeSkipInterval, match))
        {
            _activeSkipInterval = match;
            _skipShownElapsedMs = Environment.TickCount64;
            _skipAutoHidden = false;
            _skipBtnLabel.Text = match.Label;

            bool isIntroSeg = match.Type.Equals("intro", StringComparison.OrdinalIgnoreCase) ||
                              match.Type.Equals("op", StringComparison.OrdinalIgnoreCase) ||
                              match.Type.Equals("mixed-op", StringComparison.OrdinalIgnoreCase);
            if (_animeSkipAutoSkipIntro && isIntroSeg && match.EndMs > pos + 1500)
            {
                _dismissedSkipKeys.Add($"{match.Type}:{match.StartMs}");
                _activeSkipInterval = null;
                _skipBtn.Hide();
                _player.SeekToMs(match.EndMs);
                return;
            }
        }

        _skipBtn.PositionY = _hudVisible ? 756f : 946f;
        if (!_skipBtn.Visibility)
        {
            _skipBtn.Show();
            _skipBtn.RaiseToTop();
        }
    }

    public void UpdateStreamsInPlace(IReadOnlyList<AddonStreamItem> streams)
    {
        _availableStreams = streams;
        var activeKey = _activeRequest is not null
            ? $"{_activeRequest.StreamAddonName}|{_activeRequest.StreamName}|{_activeRequest.Url}"
            : string.Empty;
        _popover.BindContext(_player, _lastSnap, _availableStreams, activeKey, _subStyle);
    }

    private void UpdatePostPlayCountdownVisibility(PlayerTelemetrySnapshot snap)
    {
        if (_nextEpisode is null || !snap.HasVideoStarted || snap.DurationMs < 120_000) return;
        if (_postPlayDismissedForEpisode || _postPlayCard.Visibility || _popover.IsOpen || _trayTab != TrayTab.None) return;

        bool shouldShow = false;
        var outroSeg = _skipIntervals.FirstOrDefault(s =>
            !string.IsNullOrWhiteSpace(s.Type) &&
            (s.Type.Equals("outro", StringComparison.OrdinalIgnoreCase) ||
             s.Type.Equals("ed", StringComparison.OrdinalIgnoreCase) ||
             s.Type.Equals("mixed-ed", StringComparison.OrdinalIgnoreCase)) &&
            s.StartMs < snap.DurationMs &&
            (snap.DurationMs - s.EndMs) <= 20_000);
        if (outroSeg is not null)
        {
            shouldShow = snap.PositionMs >= outroSeg.StartMs;
        }
        else
        {
            long remaining = snap.DurationMs - snap.PositionMs;
            double progress = snap.DurationMs > 0 ? (double)snap.PositionMs / snap.DurationMs : 0.0;
            shouldShow = (remaining > 0 && remaining <= 30_000) || progress >= 0.97;
        }

        if (shouldShow)
        {
            ShowPostPlayCard(_nextEpisode, countdownSec: _autoNextEnabled ? 12 : 20);
        }
    }

    private void ShowPostPlayCard(EpisodeItem nextEp, int countdownSec)
    {
        _postPlayTotalSeconds = Math.Max(1, countdownSec);
        _postPlaySecondsLeft = _postPlayTotalSeconds;
        _postPlayEpLabel.Text = $"T{nextEp.Season}, E{nextEp.Episode} · {(string.IsNullOrWhiteSpace(nextEp.Title) ? $"Episódio {nextEp.Episode}" : nextEp.Title)}";
        _postPlayCountdownLabel.Text = !string.IsNullOrWhiteSpace(_preloadedNextSourceLabel)
            ? $"⚡ Pronto ({_preloadedNextSourceLabel}) · {_postPlaySecondsLeft}s"
            : $"Próximo episódio em {_postPlaySecondsLeft}s";
        if (_player.IsPlaying) _postPlayPipBackdrop.Hide();
        else _postPlayPipBackdrop.Show();
        UpdatePostPlayRingIcon(_postPlaySecondsLeft, _postPlayTotalSeconds);

        var fallbackBg = _currentMeta?.Background ?? _currentMeta?.Poster;
        var art = !string.IsNullOrWhiteSpace(nextEp.Thumbnail) ? nextEp.Thumbnail : fallbackBg;
        var lowResFallback = !string.IsNullOrWhiteSpace(nextEp.Thumbnail) && !string.IsNullOrWhiteSpace(_currentMeta?.Background)
            ? _currentMeta.Background
            : null;
        if (!string.IsNullOrWhiteSpace(art))
        {
            for (int i = 0; i < _postPlayThumbSlices.Length; i++)
            {
                _imageCache.LoadInto(
                    _postPlayThumbSlices[i],
                    art,
                    isBackdrop: true,
                    desiredWidth: 1920,
                    desiredHeight: 1080,
                    clearBeforeLoad: true,
                    fadeInOnLoad: true,
                    upgradeSmallTmdb: true,
                    lowResFallbackUrl: lowResFallback,
                    minNativeWidth: 720);
            }
        }

        var logoUrl = _currentMeta?.Logo ?? _activeRequest?.LogoUrl;
        if (!string.IsNullOrWhiteSpace(logoUrl))
        {
            _postPlaySeriesFallback.Hide();
            _postPlayLogo.Show();
            _imageCache.LoadInto(_postPlayLogo, logoUrl, isBackdrop: false, desiredWidth: 440, desiredHeight: 148, clearBeforeLoad: true);
        }
        else
        {
            _postPlayLogo.Hide();
            _postPlaySeriesFallback.Text = (_currentMeta?.Name ?? _activeRequest?.Title ?? string.Empty).ToUpperInvariant();
            _postPlaySeriesFallback.Show();
        }

        HideHud();
        _postPlayCard.Show();
        _postPlayCard.RaiseToTop();
        FocusManager.Instance.SetCurrentFocusView(_postPlayPlayBtn);
        _postPlayTimer.Start();
    }

    private void UpdatePostPlayRingIcon(int secondsLeft, int totalSeconds)
    {
        try
        {
            double frac = totalSeconds > 0 ? Math.Clamp((double)secondsLeft / totalSeconds, 0.0, 1.0) : 0.0;
            int step = (int)Math.Round(frac * 24.0);
            var svgPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nuvio_pp_ring_{step}.svg");
            if (!System.IO.File.Exists(svgPath))
            {
                const double r = 16.0;
                double circ = 2.0 * Math.PI * r;
                double dash = circ * (step / 24.0);
                double gap = Math.Max(0.0, circ - dash);
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                string dashStr = dash.ToString("F2", inv);
                string gapStr = gap.ToString("F2", inv);
                string svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='40' height='40' viewBox='0 0 40 40'>" +
                             $"<circle cx='20' cy='20' r='16' fill='none' stroke='#1C1C1E' stroke-opacity='0.18' stroke-width='3.2'/>" +
                             (step > 0
                                 ? $"<circle cx='20' cy='20' r='16' fill='none' stroke='#1C1C1E' stroke-width='3.2' stroke-linecap='round' stroke-dasharray='{dashStr} {gapStr}' transform='rotate(-90 20 20)'/>"
                                 : string.Empty) +
                             "<path d='M16.5 13.5 L26.5 20 L16.5 26.5 Z' fill='#1C1C1E'/>" +
                             "</svg>";
                System.IO.File.WriteAllText(svgPath, svg);
            }
            _postPlayRingIcon.ResourceUrl = svgPath;
        }
        catch { /* ignore ring render fallback */ }
    }

    private void DismissPostPlay()
    {
        _postPlayDismissedForEpisode = true;
        _postPlayTimer.Stop();
        _postPlayCard.Hide();
    }

    private void TriggerPlayNextEpisode(bool fromAutoPlay = false)
    {
        _postPlayTimer.Stop();
        _postPlayCard.Hide();
        if (_nextEpisode is null) return;

        if (fromAutoPlay)
        {
            _consecutiveAutoPlayCount++;
            if (_stillWatchingEnabled && _consecutiveAutoPlayCount >= _stillWatchingThreshold)
            {
                if (!_player.IsPaused) _player.TogglePlayPause();
                HideHud();
                var nextSummary = $"T{_nextEpisode.Season:00}E{_nextEpisode.Episode:00}" +
                                  (!string.IsNullOrWhiteSpace(_nextEpisode.Title) ? $" · {_nextEpisode.Title}" : string.Empty);
                _stillWatchingOverlay.Open(nextSummary, countdownSeconds: 60);
                return;
            }
        }
        else
        {
            _consecutiveAutoPlayCount = 0;
        }

        if (PlayNextEpisodeRequested is not null)
        {
            PlayNextEpisodeRequested.Invoke(_nextEpisode);
        }
        else
        {
            PlayEpisodeRequested?.Invoke(_nextEpisode);
        }
    }

    private void HighlightActivePill(TrayTab tab)
    {
        // Subtle elevated fill on the active pill when tray content below is focused
        var normal = NuvioThemeTokens.FromHex("#2C2C2E", 0.78f);
        var active = NuvioThemeTokens.FromHex("#3A3A3C", 0.94f);
        _infoPillBtn.SetNormalBackground(tab is TrayTab.Info or TrayTab.Cast ? active : normal);
        _cwPillBtn.SetNormalBackground(tab == TrayTab.ContinueWatching ? active : normal);
        _episodesPillBtn.SetNormalBackground(tab == TrayTab.Episodes ? active : normal);
    }

    private void ClearTrayContent()
    {
        foreach (var v in _trayFocusableItems) v.Focusable = false;
        _trayFocusableItems.Clear();
        _preferredTrayFocusItem = null;
        while (_trayContentHost.ChildCount > 0)
        {
            var c = _trayContentHost.GetChildAt(0);
            _trayContentHost.Remove(c);
            c.Dispose();
        }
    }

    private (NuvioFocusableCard Card, ImageView Icon) CreateNuvioCircleButton(float x, float y, string iconFile, Action onActivated)
    {
        var card = new NuvioFocusableCard(
            width: 52f, height: 52f,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.78f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 26f, focusedScale: 1.12f, borderless: true, enableDepthShadow: true)
        {
            Position = new Position(x, y)
        };
        UiAnimationHelper.TryApplyBackgroundBlur(card, 38f);

        var icon = new ImageView
        {
            Position = new Position(13, 13),
            Size = new Size(26, 26),
            ResourceUrl = System.IO.Path.Combine(_iconsDir, iconFile),
            Color = Color.White
        };
        card.Add(icon);
        card.FocusGained += (_, _) => { icon.Color = Color.Black; TouchInteraction(); };
        card.FocusLost += (_, _) => { icon.Color = Color.White; };
        card.Activated += (_, _) => { TouchInteraction(); onActivated(); };
        return (card, icon);
    }

    private static (NuvioFocusableCard Card, TextLabel Label) CreateNuvioBottomPill(float x, float w, string text)
    {
        var card = new NuvioFocusableCard(
            width: w, height: 50f,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.78f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 25f, focusedScale: 1.05f, borderless: true, enableDepthShadow: true)
        {
            Position = new Position(x, 0)
        };
        UiAnimationHelper.TryApplyBackgroundBlur(card, 38f);

        var lbl = new TextLabel
        {
            Size = new Size(w, 50f),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        card.Add(lbl);
        card.FocusGained += (_, _) => lbl.TextColor = Color.Black;
        card.FocusLost += (_, _) => lbl.TextColor = Color.White;
        return (card, lbl);
    }

    private NuvioFocusableCard CreateTrayActionButton(float x, float y, float w, float h, string text, string iconFile, Action onActivated)
    {
        var card = new NuvioFocusableCard(
            width: w, height: h,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.78f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: h / 2f, focusedScale: 1.04f, borderless: true)
        {
            Position = new Position(x, y)
        };
        UiAnimationHelper.TryApplyBackgroundBlur(card, 38f);

        const float iconSize = 22f;
        const float gap = 10f;
        float maxTextW = Math.Max(40f, w - 36f - iconSize - gap);
        float textW = Math.Min(maxTextW, Math.Max(40f, NuvioUiComponents.EstimateBoldTextWidth(text, 21f) + 6f));
        float startX = Math.Max(18f, (w - (iconSize + gap + textW)) / 2f);

        var icon = NuvioUiComponents.CreateMonochromeIcon(iconFile, startX, (h - iconSize) / 2f, iconSize, Color.White);
        card.Add(icon);

        var lbl = new TextLabel
        {
            Position = new Position(startX + iconSize + gap, 0),
            Size = new Size(textW, h),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        card.Add(lbl);

        card.FocusGained += (_, _) => { icon.Color = Color.Black; lbl.TextColor = Color.Black; TouchInteraction(); };
        card.FocusLost += (_, _) => { icon.Color = Color.White; lbl.TextColor = Color.White; };
        card.Activated += (_, _) => { TouchInteraction(); onActivated(); };
        return card;
    }

    private static View CreateTechChip(string text, ref float x, float y, Color? filledColor = null, Color? textColor = null)
    {
        float w = Math.Max(42f, text.Length * 11f + 16f);
        var chip = new View
        {
            Position = new Position(x, y),
            Size = new Size(w, 26f),
            BackgroundColor = filledColor ?? Color.Transparent,
            CornerRadius = NuvioThemeTokens.UniformRadius(5f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = filledColor is null ? 1.4f : 0f,
            BorderlineColor = filledColor is null ? new Color(1f, 1f, 1f, 0.72f) : Color.Transparent
        };
        var lbl = new TextLabel
        {
            Size = new Size(w, 26f),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 13f,
            TextColor = textColor ?? Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        chip.Add(lbl);
        x += w + 8f;
        return chip;
    }

    private static View CreateLetterboxBar()
    {
        var bar = new View
        {
            Position = new Position(0, 0),
            Size = new Size(0, 0),
            BackgroundColor = Color.Black,
            Focusable = false,
            Sensitive = false
        };
        bar.Hide();
        return bar;
    }

    private void HideAllLetterboxViews()
    {
        _letterboxTop.Hide();
        _letterboxBottom.Hide();
        _letterboxLeft.Hide();
        _letterboxRight.Hide();
    }

    private void HideLetterboxBars()
    {
        _lastLetterboxKey = string.Empty;
        HideAllLetterboxViews();
    }

    private void ApplyLetterboxMargins(float rawBarH, float rawBarW, bool keepEdgeGuard = true)
    {
        const float screenW = NuvioThemeTokens.ViewportWidth;
        const float screenH = NuvioThemeTokens.ViewportHeight;
        // Borda preta mínima de 3px nos 4 cantos evita qualquer fresta de arredondamento
        // do scaler de hardware da TV Samsung (ex.: interface da TV vazando na borda em telas 4K)
        const float edgeGuard = 3f;

        if (rawBarH >= 0.5f)
        {
            // +3px de sobreposição interna evita fresta transparente de subpixel na borda do vídeo
            float barH = MathF.Min(screenH / 2f, MathF.Ceiling(rawBarH) + 3f);
            _letterboxTop.Position = new Position(0, 0);
            _letterboxTop.Size = new Size(screenW, barH);
            _letterboxTop.Show();

            _letterboxBottom.Position = new Position(0, screenH - barH);
            _letterboxBottom.Size = new Size(screenW, barH);
            _letterboxBottom.Show();
        }
        else if (keepEdgeGuard)
        {
            _letterboxTop.Position = new Position(0, 0);
            _letterboxTop.Size = new Size(screenW, edgeGuard);
            _letterboxTop.Show();

            _letterboxBottom.Position = new Position(0, screenH - edgeGuard);
            _letterboxBottom.Size = new Size(screenW, edgeGuard);
            _letterboxBottom.Show();
        }
        else
        {
            _letterboxTop.Hide();
            _letterboxBottom.Hide();
        }

        if (rawBarW >= 0.5f)
        {
            float barW = MathF.Min(screenW / 2f, MathF.Ceiling(rawBarW) + 3f);
            _letterboxLeft.Position = new Position(0, 0);
            _letterboxLeft.Size = new Size(barW, screenH);
            _letterboxLeft.Show();

            _letterboxRight.Position = new Position(screenW - barW, 0);
            _letterboxRight.Size = new Size(barW, screenH);
            _letterboxRight.Show();
        }
        else if (keepEdgeGuard)
        {
            _letterboxLeft.Position = new Position(0, 0);
            _letterboxLeft.Size = new Size(edgeGuard, screenH);
            _letterboxLeft.Show();

            _letterboxRight.Position = new Position(screenW - edgeGuard, 0);
            _letterboxRight.Size = new Size(edgeGuard, screenH);
            _letterboxRight.Show();
        }
        else
        {
            _letterboxLeft.Hide();
            _letterboxRight.Hide();
        }
    }

    private void UpdateLetterboxBars(PlayerTelemetrySnapshot snap)
    {
        // Prepara as barras assim que a resolução chegar (_loadingOverlay fica acima durante o carregamento)
        if (_player.IsEmulatorPreview || _emulatorBackdrop.Visibility)
        {
            if (_lastLetterboxKey.Length != 0) HideLetterboxBars();
            return;
        }

        var key = $"{snap.Resolution}|{snap.AspectModeIndex}|{(snap.EffectiveNeedsLetterboxMask ? 1 : 0)}";
        if (string.Equals(key, _lastLetterboxKey, StringComparison.Ordinal))
        {
            return;
        }
        _lastLetterboxKey = key;

        // Usa o modo REAL aplicado no hardware da TV: se Crop/Zoom caiu em fallback LetterBox,
        // as tarjas pretas permanecem ativas e a interface da TV NUNCA vaza nas bordas!
        if (!snap.EffectiveNeedsLetterboxMask)
        {
            ApplyLetterboxMargins(0f, 0f, keepEdgeGuard: true);
            return;
        }

        if (string.IsNullOrWhiteSpace(snap.Resolution) || !TryParseResolution(snap.Resolution, out int videoW, out int videoH))
        {
            ApplyLetterboxMargins(0f, 0f, keepEdgeGuard: true);
            return;
        }

        var margins = Nuvio.Tizen.Core.Utils.PlayerAspectPlanner.ComputeLetterboxMargins(
            videoW,
            videoH,
            NuvioThemeTokens.ViewportWidth,
            NuvioThemeTokens.ViewportHeight,
            effectiveHasLetterbox: true);
        ApplyLetterboxMargins(margins.TopBottomPx, margins.LeftRightPx, keepEdgeGuard: true);
    }

    private static bool TryParseResolution(string resolution, out int width, out int height)
    {
        width = 0;
        height = 0;
        int sep = resolution.IndexOf('x');
        if (sep <= 0) sep = resolution.IndexOf('X');
        if (sep <= 0 || sep >= resolution.Length - 1) return false;
        return int.TryParse(resolution[..sep], out width) &&
               int.TryParse(resolution[(sep + 1)..], out height) &&
               width > 0 && height > 0;
    }

    private static string FormatTime(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}