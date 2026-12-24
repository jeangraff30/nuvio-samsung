using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Core.Server;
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
public sealed partial class PocMainShell : IDisposable
{
    private const string CinemetaBaseUrl = "https://v3-cinemeta.strem.io";
    private const string OpenSubtitlesBaseUrl = "https://opensubtitles-v3.strem.io";

    private enum ActiveScreen
    {
        Home,
        Series,
        Movies,
        Discover,
        Collections,
        Search,
        Library,
        Addons,
        Account,
        Settings,
        Diagnostics,
        SeeAll,
        Detail,
        PersonDetail
    }

    private readonly Window _window;
    private readonly TizenPlayerController _player;
    private readonly LocalStreamProxy _proxy;
    private readonly LocalStateStore _store;
    private readonly NuvioSupabaseClient _supabase;
    private readonly StremioAddonClient _addons;
    private readonly DirectDebridClient _debrid;
    private readonly TmdbMetadataClient _tmdb;
    private readonly YouTubeInnerTubeClient _youtube;
    private readonly PosterImageCache _imageCache;
    private readonly TraktClient _trakt;
    private readonly SimklClient _simkl;
    private readonly ParentalGuideClient _parentalGuide = new();
    private readonly LanControlServer _lanServer;
    private readonly string _tizenVersion;
    private readonly bool _isEmulator;

    private readonly View _root;
    private readonly View _dashboardContainer;
    private readonly View _workspace;

    private readonly View _nuvioTopPillContainer;
    private readonly NuvioFocusableCard _nuvioTopPill;
    private readonly View _nuvioTopPillIconBg;
    private readonly ImageView _nuvioTopPillIcon;
    private readonly TextLabel _nuvioTopPillLabel;
    private readonly NuvioSidebarOverlay _nuvioSidebar;
    private readonly NuvioExitDialogOverlay _exitDialog;
    private readonly NuvioStreamPopupOverlay _streamPopup;
    private readonly NuvioActionMenuOverlay _actionMenu;
    private readonly ProfilePickerOverlay _profilePicker;
    private readonly WelcomeLoginChoiceOverlay _welcomeLogin;
    private readonly TrackingAuthModalOverlay _trackingAuthModal;
    private CancellationTokenSource? _trackingAuthCts;
    private bool _lastScrobblePaused;
    private string? _lastScrobblePlaybackKey;
    private bool _homeDataDirtyFromPlayback;
    private string _lastSearchRecsSignature = string.Empty;

    private readonly HomeCatalogView _homeView;
    private readonly SearchView _searchView;
    private readonly DiscoverView _discoverView;
    private readonly CollectionsView _collectionsView;
    private readonly LibraryView _libraryView;
    private readonly AddonsManagerView _addonsManagerView;
    private readonly AccountAddonsView _accountView;
    private readonly SettingsView _settingsView;
    private readonly DiagnosticsView _diagView;
    private readonly CatalogSeeAllView _seeAllView;
    private readonly DetailView _detailView;
    private readonly PersonDetailView _personDetailView;
    private readonly PosterOptionsOverlay _posterOptions;
    private readonly PlayerOverlayView _playerOverlay;
    private readonly AmbientModeOverlay _ambientOverlay;
    private readonly AmbientIdleGuard _ambientIdleGuard = new(Environment.TickCount64);
    private readonly global::Tizen.NUI.Timer _ambientIdleTimer;
    private readonly View _playTransitionCurtain;
    private readonly View _playTransitionSpinner;
    private Animation? _playTransitionAnim;
    private Animation? _playTransitionSpinnerAnim;
    private readonly View _exitShield;
    private readonly View _splashOverlay;
    private readonly LottieAnimationView? _lottieView;
    private bool _waitingFirstLoginWall;
    private bool _splashLottieFinished;
    private int _firstLoginWallPreloadStarted;

    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly List<RemoteKeyRecord> _recentKeys = new();

    private List<AddonManifest> _loadedManifests = new();
    private List<CatalogRowData> _currentCatalogRows = new();
    private readonly List<(AddonManifest Manifest, AddonCatalogDescriptor Catalog, string CustomTitle)> _pendingHomeCatalogs = new();
    private readonly object _pendingHomeCatalogsLock = new();
    private int _loadingMoreHomeCatalogs;
    private int _homeRefreshGen;
    private (string CacheKey, DateTimeOffset CachedAt, List<CatalogRowData> Rows)? _homeRecommendationsCache;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CatalogItem> _enrichedHomeItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _rowEnrichGate = new(5, 5);
    private CancellationTokenSource? _catalogCts;
    private CancellationTokenSource? _homeEnrichCts;
    private CancellationTokenSource? _detailCts;
    private CancellationTokenSource? _detailPrefetchCts;
    private readonly object _inFlightPrefetchSync = new();
    private string? _inFlightPrefetchKey;
    private Task<List<AddonStreamItem>>? _inFlightPrefetchTask;
    private CancellationTokenSource? _personCts;
    private CancellationTokenSource? _discoverCts;
    private CancellationTokenSource? _collectionCts;
    private CancellationTokenSource? _streamCts;
    private CancellationTokenSource? _heroInlineTrailerCts;
    private CancellationTokenSource? _searchCts;
    private readonly Dictionary<string, (List<CatalogItem> Movies, List<CatalogItem> Series)> _searchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset CachedAt, MetaDetail Meta)> _detailMetaCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly StreamSearchSessionCache _streamSessionCache = new(TimeSpan.FromMinutes(10), maxEntries: 32);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _failedStreamKeys = new(StringComparer.OrdinalIgnoreCase);
    private string _lastBingeContentId = string.Empty;
    private CancellationTokenSource? _tvLoginPollCts;

    private DeviceLoginSession? _pendingTvLogin;
    private string? _tvLoginStatus;
    private MetaDetail? _currentMeta;
    private EpisodeItem? _currentEpisode;
    private EpisodeItem? _nextEpisode;
    private IReadOnlyList<AddonStreamItem> _currentStreams = Array.Empty<AddonStreamItem>();
    private List<AddonStreamItem> _failoverCandidates = new();
    private int _failoverIndex;
    private int _failoverAttempts;
    private bool _isFailoverBatchActive;
    private List<ExternalSubtitleItem> _cachedSubtitles = new();
    private StreamPlaybackRequest? _activePlaybackRequest;
    private string? _markedCompletedProgressKey;
    private string _activeStreamTitle = string.Empty;
    private long _playbackGeneration;
    private bool _collectionsInitialLoaded;
    private bool _startupGateHandled;
    private bool _splashDismissing;
    private global::Tizen.NUI.Timer? _splashSafetyTimer;
    private global::Tizen.NUI.Timer? _dashboardFocusTimer;
    private global::Tizen.NUI.Timer? _exitShieldTimer;
    private bool _windowTransparent;

    // Next-Episode Background Preload (v1.2.0)
    private string? _preloadedNextEpKey;
    private StreamPlaybackRequest? _preloadedNextReq;
    private IReadOnlyList<AddonStreamItem> _preloadedNextStreams = Array.Empty<AddonStreamItem>();
    private List<ExternalSubtitleItem> _preloadedNextSubs = new();
    private bool _preloadNextEpStarted;

    // Post-Play Movie / Series-Finale Recommendations (v1.2.0)
    private List<CatalogItem> _currentRecommendations = new();
    private bool _postPlayRecsFetchStarted;

    private long _lastMediaToggleTicks;

    private ActiveScreen _activeScreen = ActiveScreen.Home;
    private ActiveScreen _originBeforeSeeAll = ActiveScreen.Home;
    private ActiveScreen _originBeforeDetail = ActiveScreen.Home;
    private View? _focusBeforeSidebar;
    private View? _focusBeforeDetail;
    private View? _focusBeforePerson;
    private View? _focusBeforeExitDialog;
    private string _lastActionMessage = "Pronto. Carregando catálogos...";

    public event Action? ExitAppRequested;
    private int _disposed;

    public bool BlurEnabled => false;
    public string LastActionMessage => _lastActionMessage;
    public IReadOnlyList<RemoteKeyRecord> RecentKeys => _recentKeys;

    public bool HasActivePlayerOverlay =>
        _playerOverlay.IsHudVisible ||
        _playerOverlay.IsSidePanelOpen ||
        _playerOverlay.IsNextEpisodeVisible ||
        _playerOverlay.IsPauseOverlayVisible ||
        _playerOverlay.IsLoadingVisible;

    public bool IsPauseOverlayVisible => _playerOverlay.IsPauseOverlayVisible;
    public bool TryTriggerVisibleSkipIntro() => _playerOverlay.TryActivateSkipIntro();

    public void DismissPauseOverlayToHud() => _playerOverlay.DismissPauseOverlayToHud();
    public void ToggleStreamInfoOverlay() => _playerOverlay.ToggleStreamInfoOverlay();
    public void OpenSubtitlesShortcut() => _playerOverlay.OpenSubtitlesShortcut();
    public void OpenAudioShortcut() => _playerOverlay.OpenAudioShortcut();

    public PocMainShell(
        Window window,
        TizenPlayerController player,
        LocalStreamProxy proxy,
        LocalStateStore store,
        NuvioSupabaseClient supabase,
        StremioAddonClient addons,
        DirectDebridClient debrid,
        TmdbMetadataClient tmdb,
        YouTubeInnerTubeClient youtube,
        PosterImageCache imageCache,
        LanControlServer lanServer,
        string tizenVersion,
        bool isEmulator = false)
    {
        _window = window;
        _player = player;
        _proxy = proxy;
        _store = store;
        _supabase = supabase;
        _addons = addons;
        _debrid = debrid;
        _tmdb = tmdb;
        _youtube = youtube;
        _imageCache = imageCache;
        _lanServer = lanServer;
        _tizenVersion = tizenVersion;
        _isEmulator = isEmulator;

        var trackingHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _trakt = new TraktClient(trackingHttp, NuvioBuildConfig.TraktClientId, NuvioBuildConfig.TraktClientSecret);
        _simkl = new SimklClient(trackingHttp, NuvioBuildConfig.SimklClientId, NuvioBuildConfig.SimklClientSecret);

        L.SetLanguage(_store.Current.Settings.AppLanguage);
        NuvioThemeTokens.ApplyAccentTheme(_store.Current.Settings.AccentTheme);

        var resDir = global::Tizen.Applications.Application.Current.DirectoryInfo.Resource;

        _window.SetTransparency(false);
        _window.BackgroundColor = NuvioThemeTokens.SlateBackground;
        _root = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = NuvioThemeTokens.SlateBackground
        };
        _window.GetDefaultLayer().Add(_root);

        _dashboardContainer = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = NuvioThemeTokens.SlateBackground
        };
        _root.Add(_dashboardContainer);

        // 1. Secondary Workspace (1920x1004 below the floating top-left Nuvio TV pill)
        _workspace = new View
        {
            Position = new Position(0, 76),
            Size = new Size(NuvioThemeTokens.ViewportWidth, 1004f),
            BackgroundColor = Color.Transparent
        };

        // Pre-construct overlays so all event lambdas see non-null readonly references (Z-order controlled by .Add order)
        _nuvioSidebar = new NuvioSidebarOverlay();
        _exitDialog = new NuvioExitDialogOverlay();
        _streamPopup = new NuvioStreamPopupOverlay();
        _actionMenu = new NuvioActionMenuOverlay();
        (_splashOverlay, _lottieView) = BuildSplashOverlay(resDir);
        _posterOptions = new PosterOptionsOverlay();
        _profilePicker = new ProfilePickerOverlay(resDir, _imageCache);
        _welcomeLogin = new WelcomeLoginChoiceOverlay(resDir, _imageCache);

        // 2. Full-Bleed Nuvio TV Home & Detail (1920x1080 edge-to-edge behind floating pill & sidebar)
        _homeView = new HomeCatalogView(_imageCache);
        _homeView.ItemActivated += item => _ = OpenDetailAsync(item);
        _homeView.ItemLongPressed += item => OpenPosterOptionsForCatalogItem(item, null);
        _homeView.HeroPlayRequested += item =>
        {
            if (item.Type.Equals("movie", StringComparison.OrdinalIgnoreCase))
                _ = OpenDirectMovieStreamsAsync(item);
            else
                _ = OpenDetailAsync(item);
        };
        _homeView.HeroTrailerRequested += item => _ = PlayHeroTrailerAsync(item);
        _homeView.InlineTrailerCancelRequested += smooth => StopInlineHeroTrailer(smooth);
        _homeView.HeroToggleLibraryRequested += item => _ = ToggleLibraryForCatalogItemAsync(item);
        _homeView.ContinueWatchingFocused += TriggerContinueWatchingPrefetch;
        _homeView.ContinueWatchingActivated += wp => _ = OpenFromContinueWatchingAsync(wp);
        _homeView.ContinueWatchingLongPressed += wp => OpenPosterOptionsForContinueWatching(wp);
        _homeView.SeeAllRequested += row => OpenSeeAll(row);
        _homeView.LoadMoreRequested += row => _ = LoadMoreForRowAsync(row);
        _homeView.RowEnrichmentRequested += row => _ = EnrichCatalogRowOnDemandAsync(row);
        _homeView.LoadMoreCatalogsRequested += () => _ = LoadNextHomeCatalogBatchAsync();
        _homeView.OpenSidebarRequested += OpenNuvioSidebar;
        _homeView.HeroCollapsedChanged += OnHomeHeroCollapsedChanged;
        _dashboardContainer.Add(_homeView);
        _dashboardContainer.Add(_workspace);

        // 3. Floating Nuvio TV Top-Left Pill matching Photo 4: external monochrome chevron + borderless glass pill
        _nuvioTopPillContainer = new View
        {
            Position = new Position(42, 26),
            Size = new Size(320, 54),
            BackgroundColor = Color.Transparent
        };
        _nuvioTopPillContainer.Add(NuvioUiComponents.CreateMonochromeIcon("ic_nuvio_chevron_left.svg", 0f, 17f, 20f, new Color(1f, 1f, 1f, 0.86f)));
        _nuvioTopPill = new NuvioFocusableCard(
            width: 164f,
            height: 52f,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.78f),
            focusedBackground: NuvioThemeTokens.Accent,
            focusRingColor: Color.Transparent,
            cornerRadius: 26f,
            focusedScale: 1.05f,
            borderless: true,
            enableDepthShadow: true)
        {
            Position = new Position(26, 1)
        };
        // 60 FPS: frosted translucent charcoal pill without per-frame FBO blur pass
        _nuvioTopPillIconBg = new View
        {
            Position = new Position(8, 8),
            Size = new Size(36, 36),
            BackgroundColor = new Color(1f, 1f, 1f, 0.16f),
            CornerRadius = NuvioThemeTokens.UniformRadius(18f)
        };
        _nuvioTopPillIcon = NuvioUiComponents.CreateMonochromeIcon("ic_nav_home.svg", 7f, 7f, 22f, Color.White);
        _nuvioTopPillIconBg.Add(_nuvioTopPillIcon);
        _nuvioTopPill.Add(_nuvioTopPillIconBg);
        _nuvioTopPillLabel = new TextLabel
        {
            Position = new Position(54, 0),
            Size = new Size(92, 52),
            Text = "Início",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = false
        };
        NuvioUiComponents.ApplyFontWeight(_nuvioTopPillLabel, "bold");
        _nuvioTopPill.Add(_nuvioTopPillLabel);
        _nuvioTopPill.FocusGained += (_, _) =>
        {
            _nuvioTopPillIconBg.BackgroundColor = new Color(0f, 0f, 0f, 0.08f);
            _nuvioTopPillIcon.Color = Color.Black;
            _nuvioTopPillLabel.TextColor = Color.Black;
        };
        _nuvioTopPill.FocusLost += (_, _) =>
        {
            _nuvioTopPillIconBg.BackgroundColor = new Color(1f, 1f, 1f, 0.16f);
            _nuvioTopPillIcon.Color = Color.White;
            _nuvioTopPillLabel.TextColor = Color.White;
        };
        _nuvioTopPill.Activated += (_, _) => OpenNuvioSidebar();
        _nuvioTopPill.KeyEvent += (_, e) =>
        {
            if (e.Key.State == Key.StateType.Down &&
                string.Equals(e.Key.KeyPressedName, "Left", StringComparison.OrdinalIgnoreCase))
            {
                OpenNuvioSidebar();
                return true;
            }
            return false;
        };
        _nuvioTopPillContainer.Add(_nuvioTopPill);
        _dashboardContainer.Add(_nuvioTopPillContainer);
        _homeView.BindTopPillTarget(_nuvioTopPill);

        var initialLanState = _lanServer.GetStateSnapshot();
        _searchView = new SearchView(_imageCache, initialLanState);
        _searchView.BindTopExitView(_nuvioTopPill);
        _searchView.SearchRequested += q => _ = ExecuteSearchAsync(q);
        _searchView.ItemActivated += item => _ = OpenDetailAsync(item);
        _searchView.ItemLongPressed += item => OpenPosterOptionsForCatalogItem(item, null);

        _discoverView = new DiscoverView(_imageCache);
        _discoverView.BindTopExitView(_nuvioTopPill);
        _discoverView.DiscoverRequested += (type, genreId, year, sortBy, page) =>
            _ = LoadDiscoverAsync(type, genreId, year, sortBy, page);
        _discoverView.ItemActivated += item => _ = OpenDetailAsync(item);
        _discoverView.ItemLongPressed += item => OpenPosterOptionsForCatalogItem(item, null);

        _collectionsView = new CollectionsView(_imageCache);
        _collectionsView.BindTopExitView(_nuvioTopPill);
        _collectionsView.TmdbCollectionSelected += (id, name) => _ = LoadTmdbCollectionAsync(id, name);
        _collectionsView.ItemActivated += item => _ = OpenDetailAsync(item);
        _collectionsView.ItemLongPressed += item => OpenPosterOptionsForCatalogItem(item, null);

        _libraryView = new LibraryView(_imageCache);
        _libraryView.BindTopExitView(_nuvioTopPill);
        _libraryView.ItemActivated += item => _ = OpenDetailAsync(item);
        _libraryView.ItemLongPressed += item => OpenPosterOptionsForCatalogItem(item, null);
        _libraryView.OpenSidebarRequested += OpenNuvioSidebar;

        _addonsManagerView = new AddonsManagerView(initialLanState);
        _addonsManagerView.BindTopExitView(_nuvioTopPill);
        _addonsManagerView.SyncAddonsRequested += () => _ = SyncNowAsync();
        _addonsManagerView.QuickAddAddonRequested += url => _ = AddAddonAsync(url);
        _addonsManagerView.MoveAddonRequested += (url, delta) => MoveAddonPriority(url, delta);
        _addonsManagerView.RemoveAddonRequested += url => _ = RemoveAddonAsync(url);

        _accountView = new AccountAddonsView();
        _accountView.BindTopExitView(_nuvioTopPill);
        _accountView.StartTvLoginRequested += () => _ = StartTvLoginAsync();
        _accountView.SyncNowRequested += () => _ = SyncNowAsync();
        _accountView.LogoutRequested += () => _ = LogoutAsync();
        _accountView.ProfileSelected += pid => _ = SwitchProfileAsync(pid);

        _settingsView = new SettingsView();
        _settingsView.BindTopExitView(_nuvioTopPill);
        _settingsView.SettingsChanged += OnUserSettingsChanged;
        _settingsView.OpenAccountRequested += () => ShowSection(ActiveScreen.Account, moveFocusToContent: true);
        _settingsView.OpenAddonsRequested += () => ShowSection(ActiveScreen.Addons, moveFocusToContent: true);
        _settingsView.OpenDiagnosticsRequested += OpenDiagnosticsScreen;
        _settingsView.PreviewAmbientModeRequested += () => TryEnterAmbientMode(manualTrigger: true);
        _settingsView.TraktConnectRequested += () => _ = StartTraktAuthFlowAsync();
        _settingsView.TraktSyncRequested += () => _ = SyncTraktNowAsync(showToast: true);
        _settingsView.TraktDisconnectRequested += () => _ = DisconnectTraktAsync();
        _settingsView.SimklConnectRequested += () => _ = StartSimklAuthFlowAsync();
        _settingsView.SimklSyncRequested += () => _ = SyncSimklNowAsync(showToast: true);
        _settingsView.SimklDisconnectRequested += () => _ = DisconnectSimklAsync();
        _settingsView.DebridConnectRequested += providerId => _ = StartDebridDeviceAuthFlowAsync(providerId);
        _settingsView.DebridDisconnectRequested += DisconnectDebridProvider;
        _settingsView.ClearCacheRequested += () =>
        {
            var (files, bytes) = _imageCache.ClearCache();
            var mb = bytes / (1024.0 * 1024.0);
            _settingsView.SetStatus($"Cache limpo: {files} imagens removidas ({mb:0.00} MB liberados).");
        };

        _trackingAuthModal = new TrackingAuthModalOverlay();
        _trackingAuthModal.CancelRequested += () =>
        {
            CancelTrackingAuthFlow();
            FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
        };

        _diagView = new DiagnosticsView(_proxy, initialLanState, _tizenVersion, StartStream, ReplaySplash);
        _diagView.BackRequested += () => ShowSection(ActiveScreen.Settings, moveFocusToContent: true, preserveScrollPosition: true);
        _diagView.ToggleLanServerRequested += ToggleLanControlServer;
        _lanServer.StateChanged += OnLanServerStateChanged;

        _seeAllView = new CatalogSeeAllView(_imageCache);
        _seeAllView.BackRequested += NavigateBackFromSeeAll;
        _seeAllView.ItemActivated += item => _ = OpenDetailAsync(item);
        _seeAllView.ItemLongPressed += item => OpenPosterOptionsForCatalogItem(item, null);
        _seeAllView.LoadMoreRequested += row => _ = LoadMoreForRowAsync(row);

        _detailView = new DetailView(_imageCache);
        _detailView.PlayMovieRequested += meta => _ = OpenStreamPickerAsync(meta, null);
        _detailView.PlayEpisodeRequested += (meta, ep) => _ = OpenStreamPickerAsync(meta, ep);
        _detailView.EpisodeFocused += TriggerEpisodeFocusPrefetch;
        _detailView.ToggleLibraryRequested += meta => _ = ToggleLibraryForMetaAsync(meta);
        _detailView.ToggleWatchedRequested += (meta, ep) => _ = ToggleWatchedAsync(meta, ep);
        _detailView.CollectionRequested += (colId, colName) => _ = OpenCollectionByIdAsync(colId, colName);
        _detailView.RecommendationActivated += item => _ = OpenDetailAsync(item);
        _detailView.CastMemberActivated += member => _ = OpenPersonDetailAsync(member);
        _detailView.SeasonLongPressed += OpenSeasonActionMenu;
        _detailView.EpisodeLongPressed += OpenEpisodeActionMenu;
        _detailView.TrailerPlayRequested += (meta, tr) => _ = PlayTrailerAsync(meta, tr);

        _personDetailView = new PersonDetailView(_imageCache);
        _personDetailView.ItemActivated += item => _ = OpenDetailAsync(item);
        _personDetailView.ItemLongPressed += item => OpenPosterOptionsForCatalogItem(item, null);

        _workspace.Add(_discoverView);

        // Full-bleed 1920x1080 Nuvio TV screens sit directly on _dashboardContainer (behind floating pill, zero black top bar!)
        _dashboardContainer.Add(_detailView);
        _detailView.LowerBelow(_nuvioTopPillContainer);
        _seeAllView.Hide();
        _dashboardContainer.Add(_seeAllView);
        _seeAllView.LowerBelow(_nuvioTopPillContainer);
        _personDetailView.Hide();
        _dashboardContainer.Add(_personDetailView);
        _personDetailView.LowerBelow(_nuvioTopPillContainer);
        _searchView.Hide();
        _dashboardContainer.Add(_searchView);
        _searchView.LowerBelow(_nuvioTopPillContainer);
        _collectionsView.Hide();
        _dashboardContainer.Add(_collectionsView);
        _collectionsView.LowerBelow(_nuvioTopPillContainer);
        _libraryView.Hide();
        _dashboardContainer.Add(_libraryView);
        _libraryView.LowerBelow(_nuvioTopPillContainer);
        _settingsView.Hide();
        _dashboardContainer.Add(_settingsView);
        _settingsView.LowerBelow(_nuvioTopPillContainer);
        _addonsManagerView.Hide();
        _dashboardContainer.Add(_addonsManagerView);
        _addonsManagerView.LowerBelow(_nuvioTopPillContainer);
        _accountView.Hide();
        _dashboardContainer.Add(_accountView);
        _accountView.LowerBelow(_nuvioTopPillContainer);
        _diagView.Hide();
        _dashboardContainer.Add(_diagView);
        _diagView.LowerBelow(_nuvioTopPillContainer);

        // 4. Nuvio TV Floating Frosted Sidebar Drawer (floats over Home & all screens)
        _nuvioSidebar.SectionSelected += key =>
        {
            _homeView.SetAutoRotatePaused(false);
            if (Enum.TryParse<ActiveScreen>(key, ignoreCase: true, out var sec))
            {
                bool sameSection = sec == _activeScreen;
                ShowSection(sec, moveFocusToContent: true, preserveScrollPosition: sameSection);
            }
        };
        _nuvioSidebar.SwitchProfileRequested += () =>
        {
            _nuvioSidebar.Close(notifyCaller: false);
            _homeView.SetAutoRotatePaused(true);
            _profilePicker.Open(_store.Current);
        };
        _nuvioSidebar.CloseRequested += () =>
        {
            _homeView.SetAutoRotatePaused(false);
            UpdateTopBarVisibilityForScreen(animateIn: true);
            if (!_player.IsInPlaybackMode && !_splashOverlay.Visibility && !_posterOptions.Visibility)
            {
                var target = ResolveRestorableFocus(_focusBeforeSidebar)
                             ?? GetActiveResumeFocusView(_activeScreen)
                             ?? _nuvioTopPill;
                _focusBeforeSidebar = null;
                FocusManager.Instance.SetCurrentFocusView(target);
            }
        };
        _dashboardContainer.Add(_nuvioSidebar);

        _exitDialog.CancelRequested += () =>
        {
            _homeView.SetAutoRotatePaused(false);
            if (!_player.IsInPlaybackMode && !_splashOverlay.Visibility && !_nuvioSidebar.IsOpen)
            {
                var target = ResolveRestorableFocus(_focusBeforeExitDialog)
                             ?? GetActiveResumeFocusView(_activeScreen)
                             ?? _nuvioTopPill;
                _focusBeforeExitDialog = null;
                FocusManager.Instance.SetCurrentFocusView(target);
            }
        };
        _exitDialog.ConfirmExitRequested += () => ExitAppRequested?.Invoke();
        _dashboardContainer.Add(_exitDialog);

        _posterOptions.Closed += () =>
        {
            if (!_player.IsInPlaybackMode && !_splashOverlay.Visibility && !_actionMenu.IsOpen && _dashboardContainer.Visibility)
            {
                var focusTarget = GetActiveResumeFocusView(_activeScreen) ?? _nuvioTopPill;
                FocusManager.Instance.SetCurrentFocusView(focusTarget);
            }
        };
        _root.Add(_posterOptions);

        _actionMenu.Closed += () =>
        {
            if (!_player.IsInPlaybackMode && !_splashOverlay.Visibility && !_streamPopup.IsOpen && _dashboardContainer.Visibility)
            {
                var focusTarget = GetActiveResumeFocusView(_activeScreen) ?? _nuvioTopPill;
                if (focusTarget is not null)
                {
                    FocusManager.Instance.SetCurrentFocusView(focusTarget);
                }
            }
        };
        _root.Add(_actionMenu);

        // 4B. Nuvio TV Liquid Glass Stream Source Popup (floats directly over Detail or Home!)
        _streamPopup.StreamActivated += stream =>
        {
            int idx = _failoverCandidates.IndexOf(stream);
            _failoverIndex = idx >= 0 ? idx : 0;
            _failoverAttempts = 0;
            _isFailoverBatchActive = _failoverCandidates.Count > 1;
            _ = ResolveAndPlayStreamAsync(stream);
        };
        _streamPopup.Closed += () =>
        {
            _streamCts?.Cancel();
            if (!_player.IsInPlaybackMode && !_splashOverlay.Visibility && !_posterOptions.Visibility)
            {
                var focusTarget = GetActiveResumeFocusView(_activeScreen) ?? _nuvioTopPill;
                if (focusTarget is not null)
                {
                    FocusManager.Instance.SetCurrentFocusView(focusTarget);
                }
            }
        };
        _root.Add(_streamPopup);

        // 5. Startup Profile Picker ("Quem está assistindo?") & Onboarding Login Choice
        // Espera carregar o perfil e os catálogos da Home ANTES de fechar a tela de perfis!
        _profilePicker.ProfileChosen += pid => _ = EnterProfileAndWaitForHomeAsync(pid);
        _profilePicker.ManageAccountRequested += () =>
        {
            RevealDashboardAndShowSection(ActiveScreen.Account);
        };
        _root.Add(_profilePicker);

        _welcomeLogin.StartTvCodeRequested += () => _ = StartTvLoginAsync();
        _welcomeLogin.ContinueAsGuestRequested += () => RevealDashboardAndShowSection(ActiveScreen.Home);
        _root.Add(_welcomeLogin);

        _playerOverlay = new PlayerOverlayView(_player, _imageCache);
        _playerOverlay.SwitchSourceRequested += stream =>
        {
            if (_player.IsEmulatorPreview)
            {
                _activePlaybackRequest = _activePlaybackRequest is not null
                    ? _activePlaybackRequest with { StreamAddonName = stream.AddonName, StreamName = stream.Name, StreamDescription = stream.DisplayTitle }
                    : null;
                return;
            }
            int idx = _failoverCandidates.IndexOf(stream);
            _failoverIndex = idx >= 0 ? idx : 0;
            _failoverAttempts = 0;
            _isFailoverBatchActive = _failoverCandidates.Count > 1;
            _ = ResolveAndPlayStreamAsync(stream);
        };
        _playerOverlay.PlayEpisodeRequested += ep =>
        {
            if (_player.IsEmulatorPreview && _currentMeta is not null)
            {
                LaunchEmulatorPreviewForSelection(_currentMeta, ep);
                return;
            }
            if (_currentMeta is null) return;
            var epKey = BuildEpisodePreloadKey(_currentMeta, ep);
            if (_preloadedNextReq is not null &&
                string.Equals(epKey, _preloadedNextEpKey, StringComparison.OrdinalIgnoreCase))
            {
                LaunchPreloadedNextEpisode(ep);
                return;
            }
            _ = OpenStreamPickerAsync(_currentMeta, ep);
        };
        _playerOverlay.PlayNextEpisodeRequested += ep =>
        {
            CompleteCurrentEpisodeProgress();
            if (_player.IsEmulatorPreview && _currentMeta is not null)
            {
                LaunchEmulatorPreviewForSelection(_currentMeta, ep);
                return;
            }
            if (_currentMeta is null) return;
            var epKey = BuildEpisodePreloadKey(_currentMeta, ep);
            if (_preloadedNextReq is not null &&
                string.Equals(epKey, _preloadedNextEpKey, StringComparison.OrdinalIgnoreCase))
            {
                LaunchPreloadedNextEpisode(ep);
                return;
            }
            _ = OpenStreamPickerAsync(_currentMeta, ep);
        };
        _playerOverlay.SwitchContinueWatchingRequested += wp =>
        {
            _ = SwitchToContinueWatchingFromPlayerAsync(wp);
        };
        _playerOverlay.PostPlayRecommendationPlayRequested += item =>
            _ = OpenRecommendationAfterPlaybackAsync(item, playDirectMovie: true);
        _playerOverlay.PostPlayRecommendationDetailRequested += item =>
            _ = OpenRecommendationAfterPlaybackAsync(item, playDirectMovie: false);
        _playerOverlay.SubtitleConfigChanged += cfg =>
        {
            var next = _store.Current.Settings with
            {
                SubtitleFontSize = cfg.FontSize,
                SubtitleColorHex = cfg.ColorHex,
                SubtitleBackgroundAlpha = cfg.BackgroundAlpha,
                SubtitleBold = cfg.Bold,
                SubtitleOutlineEnabled = cfg.OutlineEnabled,
                SubtitleOutlineColorHex = cfg.OutlineColorHex,
                SubtitleTextOpacity = cfg.TextOpacity,
                SubtitleBottomOffset = cfg.BottomOffset
            };
            OnUserSettingsChanged(next);
        };
        _playerOverlay.PlaybackSpeedChanged += sp =>
        {
            OnUserSettingsChanged(_store.Current.Settings with { DefaultPlaybackSpeed = sp });
        };
        _playerOverlay.AspectModeIndexChanged += idx =>
        {
            OnUserSettingsChanged(_store.Current.Settings with { PreferredAspectModeIndex = idx });
        };
        _playerOverlay.ReturnToDetailsRequested += () =>
        {
            bool needOpenDetail = _activeScreen != ActiveScreen.Detail && _currentMeta is not null;
            if (needOpenDetail)
            {
                _activeScreen = ActiveScreen.Detail;
            }
            _ = _player.StopAsync();
        };
        _root.Add(_playerOverlay);

        _ambientOverlay = new AmbientModeOverlay(_imageCache);
        _root.Add(_ambientOverlay);

        _ambientIdleTimer = new global::Tizen.NUI.Timer(5000u);
        _ambientIdleTimer.Tick += (_, _) =>
        {
            var cfg = _store.Current.Settings;
            if (_ambientIdleGuard.ShouldTrigger(Environment.TickCount64, cfg.AmbientModeEnabled, cfg.AmbientModeTimeoutMinutes, IsAmbientModeAllowed()))
            {
                TryEnterAmbientMode(manualTrigger: false);
            }
            return true;
        };
        _ambientIdleTimer.Start();

        // Cortina preta estilo Nuvio TV ao clicar em Reproduzir (apenas fundo preto + spinner Nuvio centralizado)
        _playTransitionCurtain = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = Color.Black,
            Opacity = 0f,
            Focusable = false,
            Sensitive = false
        };
        _playTransitionSpinner = PlayerLoadingOverlay.CreateNuvioActivitySpinner(68f);
        _playTransitionSpinner.Position = new Position(
            (NuvioThemeTokens.ViewportWidth - 68f) / 2f,
            (NuvioThemeTokens.ViewportHeight - 68f) / 2f);
        _playTransitionCurtain.Add(_playTransitionSpinner);
        _playTransitionCurtain.Hide();
        _root.Add(_playTransitionCurtain);

        // Solid opaque curtain displayed BEFORE tearing down the native video plane so the
        // Tizen compositor NEVER flashes transparent Live TV / Home when returning from playback.
        _exitShield = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = NuvioThemeTokens.Background,
            Focusable = false,
            Sensitive = false
        };
        _exitShield.Hide();
        _root.Add(_exitShield);
        _root.Add(_trackingAuthModal);

        _root.Add(_splashOverlay);

        _player.PlaybackExiting += OnPlaybackExiting;
        _player.PlaybackModeChanged += OnPlaybackModeChanged;
        _player.PlaybackStarted += OnPlayerPlaybackStarted;
        _player.InlineTrailerStateChanged += OnInlineTrailerStateChanged;
        _player.TelemetryUpdated += OnPlayerTelemetryUpdated;
        _player.ProgressCheckpoint += OnPlayerProgressCheckpoint;
        _player.PlaybackFinished += OnPlayerPlaybackFinished;
        _player.PlaybackStartupFailed += OnPlayerStartupFailed;
        _player.AudioLanguagePreferenceChanged += lang =>
        {
            if (string.IsNullOrWhiteSpace(lang)) return;
            _store.Update(s => s with { Settings = s.Settings with { PreferredAudioLanguage = lang } });
        };
        _player.SubtitleLanguagePreferenceChanged += lang =>
        {
            if (string.IsNullOrWhiteSpace(lang)) return;
            _store.Update(s => s with { Settings = s.Settings with { PreferredSubtitleLanguage = lang } });
        };

        // Run full Nuvio experience on both physical TV and Emulator!
        // On emulator, choosing any movie/series/episode/trailer opens Player Preview with all real metadata (no video decoder).
        RefreshAllBoundViews();
        ShowSection(ActiveScreen.Home, moveFocusToContent: false);
        // Keep Home hidden behind Splash until the user picks a profile or login option (zero Profile #1 flicker!)
        _dashboardContainer.Hide();
        PlayInitialSplash();
        _ = InitializeStartupDataAsync();
    }

    private sealed record RecommendationSeed(string ContentId, string? ImdbId, string Type, string Name, long TimestampMs);

    private (List<RecommendationSeed> Seeds, HashSet<string> ExcludedIds, HashSet<string> ExcludedTitles, string CacheKey) CollectRecommendationSeeds()
    {
        var state = _store.Current;
        var excludedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excludedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byKey = new Dictionary<string, RecommendationSeed>(StringComparer.OrdinalIgnoreCase);

        void RegisterSeed(string? rawId, string? rawType, string? name, long ts)
        {
            var rootId = NormalizeRootContentId(rawId);
            if (string.IsNullOrWhiteSpace(rootId)) return;
            excludedIds.Add(rootId);

            var normTitle = NormalizeRecTitle(name);
            if (!string.IsNullOrEmpty(normTitle)) excludedTitles.Add(normTitle);

            if (string.IsNullOrWhiteSpace(name)) return;
            var normType = rawType is not null && (rawType.Equals("series", StringComparison.OrdinalIgnoreCase) || rawType.Equals("tv", StringComparison.OrdinalIgnoreCase))
                ? "series"
                : "movie";
            string? imdb = rootId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? rootId : null;
            var key = $"{normType}:{rootId}";
            if (!byKey.TryGetValue(key, out var existing) || ts > existing.TimestampMs)
            {
                byKey[key] = new RecommendationSeed(rootId, imdb, normType, name.Trim(), ts);
            }
        }

        foreach (var wp in state.WatchProgress)
        {
            RegisterSeed(wp.NormalizedSeriesKey, wp.ContentType, wp.Name, wp.LastWatchedMs);
        }
        foreach (var wi in state.WatchedItems)
        {
            RegisterSeed(wi.ContentId, wi.ContentType, wi.Title, wi.WatchedAtMs);
        }

        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seeds = new List<RecommendationSeed>();
        foreach (var s in byKey.Values.OrderByDescending(v => v.TimestampMs))
        {
            var nt = NormalizeRecTitle(s.Name);
            if (!string.IsNullOrEmpty(nt) && !seenTitles.Add(nt)) continue;
            seeds.Add(s);
            if (seeds.Count >= 6) break;
        }

        var cacheKey = $"{state.ActiveProfileId}|{string.Join(",", seeds.Select(s => $"{s.Type}:{s.ContentId}"))}";
        return (seeds, excludedIds, excludedTitles, cacheKey);
    }

    private long _detailGeneration;

    private (int AddedWatched, int AddedLibrary, int AddedPlayback) MergeTrackingSnapshot(TrackingSyncSnapshot snap)
    {
        int addedW = 0;
        int addedL = 0;
        int addedP = 0;
        _store.Update(prev =>
        {
            var watchedSet = prev.WatchedItems
                .Select(w => $"{w.ContentId}|{w.Season ?? 0}|{w.Episode ?? 0}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nextWatched = new List<WatchedItemEntry>(prev.WatchedItems);
            foreach (var w in snap.WatchedItems)
            {
                var k = $"{w.ContentId}|{w.Season ?? 0}|{w.Episode ?? 0}";
                if (watchedSet.Add(k))
                {
                    nextWatched.Add(w);
                    addedW++;
                }
            }

            var libSet = prev.LibraryItems
                .Select(l => l.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nextLib = new List<LibraryItem>(prev.LibraryItems);
            foreach (var l in snap.WatchlistItems)
            {
                if (libSet.Add(l.Id))
                {
                    nextLib.Add(l);
                    addedL++;
                }
            }

            var progByKey = new Dictionary<string, WatchProgressEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in prev.WatchProgress)
            {
                progByKey[existing.ProgressKey] = existing;
            }
            foreach (var pb in snap.PlaybackProgress)
            {
                if (!progByKey.TryGetValue(pb.ProgressKey, out var cur) || pb.LastWatchedMs > cur.LastWatchedMs)
                {
                    progByKey[pb.ProgressKey] = cur is not null
                        ? pb with
                        {
                            Poster = cur.Poster ?? pb.Poster,
                            Backdrop = cur.Backdrop ?? pb.Backdrop,
                            Logo = cur.Logo ?? pb.Logo,
                            DurationMs = cur.DurationMs > 0 ? cur.DurationMs : pb.DurationMs,
                            PositionMs = cur.DurationMs > 0 && pb.DurationMs > 0
                                ? (long)Math.Round(cur.DurationMs * ((double)pb.PositionMs / pb.DurationMs))
                                : pb.PositionMs,
                            NextUpVerifiedSeason = cur.NextUpVerifiedSeason ?? pb.NextUpVerifiedSeason,
                            NextUpVerifiedEpisode = cur.NextUpVerifiedEpisode ?? pb.NextUpVerifiedEpisode,
                            HasNextAiredEpisode = cur.HasNextAiredEpisode ?? pb.HasNextAiredEpisode,
                            NextAiredSeason = cur.NextAiredSeason ?? pb.NextAiredSeason,
                            NextAiredEpisode = cur.NextAiredEpisode ?? pb.NextAiredEpisode,
                            NextAiredVideoId = cur.NextAiredVideoId ?? pb.NextAiredVideoId,
                            NextAiredEpisodeTitle = cur.NextAiredEpisodeTitle ?? pb.NextAiredEpisodeTitle
                        }
                        : pb;
                    addedP++;
                }
            }

            var nextProg = progByKey.Values
                .OrderByDescending(p => p.LastWatchedMs)
                .Take(100)
                .ToList();

            return prev with { WatchedItems = nextWatched, LibraryItems = nextLib, WatchProgress = nextProg };
        });
        return (addedW, addedL, addedP);
    }

    private void ToggleLanControlServer()
    {
        if (_lanServer.IsRunning)
        {
            _lanServer.Stop();
        }
        else
        {
            _lanServer.Start();
        }
    }

    private void OnLanServerStateChanged(LanServerStateSnapshot state)
    {
        UiThreadDispatcher.Post(() =>
        {
            _diagView.UpdateLanState(state);
            _addonsManagerView.UpdateLanState(state);
            _searchView.UpdateLanState(state);
            _accountView.UpdateState(_store.Current, state, _pendingTvLogin, _tvLoginStatus);
            BindSettingsViewState(preservePosition: _activeScreen == ActiveScreen.Settings);
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lanServer.StateChanged -= OnLanServerStateChanged;
        try { _ambientIdleTimer.Stop(); _ambientIdleTimer.Dispose(); } catch { }
        CancelTvLoginPolling();
        _catalogCts?.Cancel();
        _catalogCts?.Dispose();
        _homeEnrichCts?.Cancel();
        _homeEnrichCts?.Dispose();
        _detailCts?.Cancel();
        _detailCts?.Dispose();
        _discoverCts?.Cancel();
        _discoverCts?.Dispose();
        _collectionCts?.Cancel();
        _collectionCts?.Dispose();
        _streamCts?.Cancel();
        _streamCts?.Dispose();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _parentalGuide.Dispose();
        _syncGate.Dispose();
    }
}
