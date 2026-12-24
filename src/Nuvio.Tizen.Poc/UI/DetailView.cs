using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Full-Bleed Detail Screen (1920x1080) matching Photos 5–9:
/// 1. Full-screen Cinema Hero (backdrop, Clearlogo, metadata + certification chip, synopsis, technical badges,
///    white Play pill + circular Library/Watched/Collection buttons, bottom-right "Estrelando ...")
/// 2. Episodes section with centered Clearlogo, Season pill tabs, and 16:9 thumbnails + frosted glass info box
/// 3. Trailers section (TMDB YouTube thumbnails & titles)
/// 4. Relacionados section (Nuvio TV portrait cards)
/// 5. Elenco e equipe section (216x216 circular actor portraits with real TMDB photos + character names)
/// 6. Como assistir section (Nuvio TV frosted card launching the Stream Source Popup)
/// </summary>
public sealed class DetailView : View
{
    private const float Stage1PeekY = 1026f;
    private const float SeriesHeaderHeight = 244f;
    private const float MovieHeaderHeightWithTrailers = 196f;
    private const float MovieHeaderHeightCompact = 152f;

    private readonly PosterImageCache _imageCache;
    private readonly ImageView _ambientBackdrop;
    private readonly View _blurVeil;
    private readonly View _stage2Header;
    private readonly NuvioVerticalList _sectionsList;
    private readonly View _heroLayer;
    private readonly TextLabel _loadingLabel;

    private MetaDetail? _currentMeta;
    private IReadOnlyList<CatalogItem> _recommendations = Array.Empty<CatalogItem>();
    private string _loadedBackdropUrl = string.Empty;
    private bool _loadedBackdropIsRealBackground;
    private int _selectedSeason = 1;
    private bool _inLibrary;
    private bool _isMovieWatched;
    private bool _isScrolledDown;
    private bool _isStage2Deep;
    private float _activeStage2HeaderH = SeriesHeaderHeight;
    private int _episodesBuildGen;
    private long _entryStartedTicks;
    private Action? _hydrateEpisodesAction;
    private Animation? _modeTransitionAnim;
    private Animation? _entryFadeAnim;
    private Animation? _overlayRevealAnim;
    private IReadOnlyDictionary<string, WatchProgressEntry> _progressMap = new Dictionary<string, WatchProgressEntry>();
    private IReadOnlySet<string> _watchedEpisodeKeys = new HashSet<string>();

    private NuvioFocusableCard? _primaryHeroPlayBtn;
    private ImageView? _heroLibIcon;
    private ImageView? _heroWatchedIcon;
    private View? _lastFocusedSeasonBtn;
    private int? _lastFocusedEpisodeNumber;
    private bool _lastFocusWasSeasonPill;
    private int _lastFocusedHeroBtnIndex;
    private NuvioScrollRow? _activeEpisodesScrollRow;
    private readonly Dictionary<int, View> _activeEpisodeCardsByNumber = new();
    private readonly Dictionary<(int Season, int Episode), (TextLabel Label, string? Released, bool HasCert)> _episodeFooterTargets = new();

    private sealed class SectionHeaderState
    {
        public TextLabel Label { get; }
        public float UnfocusedY { get; }
        public float FocusedY { get; }
        public Animation? Anim;

        public SectionHeaderState(TextLabel label, float unfocusedY, float focusedY)
        {
            Label = label;
            UnfocusedY = unfocusedY;
            FocusedY = focusedY;
        }
    }

    private readonly List<SectionHeaderState> _sectionHeaders = new();
    private int _activeSectionHeaderIdx = -1;

    public event Action<MetaDetail>? PlayMovieRequested;
    public event Action<MetaDetail, EpisodeItem>? PlayEpisodeRequested;
    public event Action<MetaDetail, EpisodeItem>? EpisodeFocused;
    public event Action<MetaDetail, int>? SeasonLongPressed;
    public event Action<MetaDetail, EpisodeItem>? EpisodeLongPressed;
    public event Action<MetaDetail, TrailerVideoItem>? TrailerPlayRequested;
    public event Action<MetaDetail>? ToggleLibraryRequested;
    public event Action<MetaDetail, EpisodeItem?>? ToggleWatchedRequested;
    public event Action<int, string>? CollectionRequested;
    public event Action<CatalogItem>? RecommendationActivated;
    public event Action<CastMemberItem>? CastMemberActivated;

    public DetailView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.Background;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // Crisp full-resolution backdrop + authentic Nuvio TV GPU Gaussian blur veil for Stage 2
        // (_blurVeil stays hidden while Stage 1 full-screen Hero covers the screen, so Stage 1 has 0 FBO cost!)
        _ambientBackdrop = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill
        };
        Add(_ambientBackdrop);

        _blurVeil = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.FromHex("#121212", 0.36f)
        };
        bool hasGpuBlur = UiAnimationHelper.TryApplyBackgroundBlur(_blurVeil, 44f);
        if (!hasGpuBlur)
        {
            hasGpuBlur = UiAnimationHelper.TryApplyGaussianBlur(_ambientBackdrop, 42f);
            if (!hasGpuBlur)
            {
                _blurVeil.BackgroundColor = NuvioThemeTokens.FromHex("#121212", 0.62f);
            }
        }
        _blurVeil.Hide();
        Add(_blurVeil);

        Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#121212", 0.14f)),
            (0.55f, NuvioThemeTokens.FromHex("#121212", 0.26f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.58f))));

        // Full-Screen Nuvio TV Cinema Hero placed BEHIND _sectionsList so peeking episode/trailer cards
        // at Y=1004..1080 are 100% bright and unshadowed, and no dark scrim ever passes over Stage 2!
        _heroLayer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        Add(_heroLayer);

        // Lower scrollable content (starts directly with REAL Episodes / Trailers so Stage 1 peeks them cleanly on top!)
        _sectionsList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight, gap: 28f)
        {
            Position = new Position(0, Stage1PeekY),
            FirstRowTopPadding = 0f,
            DefaultTopPadding = 24f
        };
        Add(_sectionsList);

        // Stage 2 top header (centered Logo + Season pills for Series, or Logo + Trailers title for Movies)
        // Enters with Rise (+96 -> 0) + Fade In in sync with rising Episodes, and hides cleanly in Stage 1.
        _stage2Header = new View
        {
            Position = new Position(0, 96f),
            Size = new Size(NuvioThemeTokens.ViewportWidth, SeriesHeaderHeight),
            BackgroundColor = Color.Transparent,
            ClippingMode = ClippingModeType.ClipToBoundingBox,
            Opacity = 0f
        };
        Add(_stage2Header);

        _loadingLabel = new TextLabel
        {
            Position = new Position(160, 480),
            Size = new Size(1600, 68),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 30f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _loadingLabel.Hide();
        Add(_loadingLabel);

        Hide();
    }

    public View? GetPrimaryFocusView() => _primaryHeroPlayBtn;

    public View? GetResumeFocusView()
    {
        if (_isScrolledDown)
        {
            if (_lastFocusWasSeasonPill && _lastFocusedSeasonBtn is not null && _lastFocusedSeasonBtn.GetParent() is not null)
            {
                return _lastFocusedSeasonBtn;
            }
            if (_lastFocusedEpisodeNumber.HasValue &&
                _activeEpisodeCardsByNumber.TryGetValue(_lastFocusedEpisodeNumber.Value, out var epCard) &&
                epCard.GetParent() is not null)
            {
                return epCard;
            }
            foreach (var kv in _activeEpisodeCardsByNumber)
            {
                if (kv.Value.GetParent() is not null) return kv.Value;
            }
        }
        return _primaryHeroPlayBtn;
    }

    public void ShowLoading(CatalogItem preview, Action? onBackgroundCovered = null)
    {
        _episodesBuildGen++;
        _currentMeta = null;
        _recommendations = Array.Empty<CatalogItem>();
        _sectionsList.ClearEntries();
        ClearStage2Header();
        ClearHeroLayer();
        _primaryHeroPlayBtn = null;
        _heroLibIcon = null;
        _heroWatchedIcon = null;
        _isScrolledDown = false;
        _isStage2Deep = false;
        _modeTransitionAnim?.Stop();
        try { _overlayRevealAnim?.Stop(); _overlayRevealAnim?.Dispose(); _overlayRevealAnim = null; } catch { }
        _blurVeil.PositionY = 0f;
        _blurVeil.Opacity = 0f;
        _blurVeil.Hide();
        _stage2Header.PositionY = 96f;
        _stage2Header.Opacity = 0f;
        _sectionsList.PositionY = Stage1PeekY + 14f;
        _sectionsList.Opacity = 0f;
        _loadingLabel.Hide();

        // Etapa 1 (0ms -> 350ms): Crossfade limpo para a arte full-bleed em tela cheia sobre o catálogo (sem textos ainda)
        _entryStartedTicks = Environment.TickCount64;
        try
        {
            var oldEntry = _entryFadeAnim;
            _entryFadeAnim = null;
            try { oldEntry?.Stop(); oldEntry?.Dispose(); } catch { }
            Opacity = 0f;
            var anim = new Animation(350)
            {
                DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
            };
            anim.AnimateTo(this, "Opacity", 1.0f);
            anim.Finished += (_, _) => onBackgroundCovered?.Invoke();
            _entryFadeAnim = anim;
            anim.Play();
        }
        catch
        {
            Opacity = 1f;
            onBackgroundCovered?.Invoke();
        }

        // Mantém a interface oculta inicialmente para entrar na Etapa 2 (300ms -> 650ms) com fade + leve subida
        _heroLayer.PositionY = 14f;
        _heroLayer.Opacity = 0f;
        _heroLayer.Show();

        var candidateBg = IsRealHorizontalBackdrop(preview.Background, preview.Poster)
            ? preview.Background
            : (IsRealHorizontalBackdrop(preview.LandscapePoster, preview.Poster) ? preview.LandscapePoster : null);
        // Não exibe o pôster vertical esticado no carregamento inicial; aguarda o backdrop horizontal do BindMeta
        if (!string.IsNullOrWhiteSpace(candidateBg))
        {
            if (!string.Equals(_loadedBackdropUrl, candidateBg, StringComparison.Ordinal))
            {
                _loadedBackdropUrl = candidateBg;
                _loadedBackdropIsRealBackground = true;
                // Limpa imediatamente o fundo da série anterior antes de carregar o novo com fade suave
                _imageCache.LoadInto(_ambientBackdrop, candidateBg, isBackdrop: true, desiredWidth: 1280, desiredHeight: 720, clearBeforeLoad: true, fadeInOnLoad: true);
            }
            else
            {
                _loadedBackdropIsRealBackground = true;
                _ambientBackdrop.Opacity = 1f;
            }
        }
        else
        {
            _loadedBackdropUrl = string.Empty;
            _loadedBackdropIsRealBackground = false;
            _imageCache.ReleaseFrom(_ambientBackdrop);
        }
    }

    private static bool IsRealHorizontalBackdrop(string? url, string? posterUrl)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!string.IsNullOrWhiteSpace(posterUrl) && string.Equals(url, posterUrl, StringComparison.OrdinalIgnoreCase)) return false;
        if (url.Contains("/w342/", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("w600_and_h900", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("/posters/", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("/proxy/poster/", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("shape=poster", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("shape%3Dposter", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    public void BindMeta(
        MetaDetail meta,
        bool inLibrary,
        bool isMovieWatched,
        IReadOnlyDictionary<string, WatchProgressEntry> progressMap,
        IReadOnlySet<string> watchedEpisodeKeys,
        bool preservePosition = false)
    {
        _loadingLabel.Hide();
        bool sameMeta = _currentMeta is not null && string.Equals(_currentMeta.Id, meta.Id, StringComparison.OrdinalIgnoreCase);
        bool keepCurrentStage = sameMeta && (preservePosition || _isScrolledDown);
        bool animateHeroIn = !sameMeta;
        if (!sameMeta)
        {
            _lastFocusedEpisodeNumber = null;
            _lastFocusWasSeasonPill = false;
            _lastFocusedHeroBtnIndex = 0;
        }
        _currentMeta = meta;
        _inLibrary = inLibrary;
        _isMovieWatched = isMovieWatched;
        _progressMap = progressMap;
        _watchedEpisodeKeys = watchedEpisodeKeys;

        var seasons = meta.Videos.Select(v => v.Season).Where(s => s > 0).Distinct().OrderBy(s => s).ToList();
        if (!sameMeta || !seasons.Contains(_selectedSeason))
        {
            var featuredEp = PickFeaturedEpisode(meta);
            _selectedSeason = featuredEp is not null && seasons.Contains(featuredEp.Season)
                ? featuredEp.Season
                : (seasons.Count > 0 ? seasons[0] : 1);
        }

        // Mantém o backdrop horizontal já exibido na abertura para evitar troca/piscada de imagem.
        // Só substitui se antes estava vazio ou exibindo um pôster vertical como fallback.
        bool metaHasRealBg = IsRealHorizontalBackdrop(meta.Background, meta.Poster);
        var bg = metaHasRealBg ? meta.Background : meta.Poster;
        bool shouldUpdateBg = !string.IsNullOrWhiteSpace(bg) && !string.Equals(_loadedBackdropUrl, bg, StringComparison.Ordinal) && (string.IsNullOrWhiteSpace(_loadedBackdropUrl) || (!_loadedBackdropIsRealBackground && metaHasRealBg));
        if (shouldUpdateBg)
        {
            _loadedBackdropUrl = bg!;
            _loadedBackdropIsRealBackground = metaHasRealBg;
            _imageCache.LoadInto(_ambientBackdrop, bg!, isBackdrop: true, desiredWidth: 1280, desiredHeight: 720, clearBeforeLoad: _ambientBackdrop.Opacity < 0.1f, fadeInOnLoad: true);
        }

        RebuildAllSections(focusPrimary: !keepCurrentStage, animateHeroFadeIn: animateHeroIn, restoreExactFocus: keepCurrentStage);
    }

    public void PlayExitCrossfadeAndHide(Action onFinished)
    {
        _episodesBuildGen++;
        try
        {
            _modeTransitionAnim?.Stop();
            _overlayRevealAnim?.Stop();
            var oldEntry = _entryFadeAnim;
            _entryFadeAnim = null;
            try { oldEntry?.Stop(); oldEntry?.Dispose(); } catch { }

            var anim = new Animation(280)
            {
                DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
            };
            anim.AnimateTo(this, "Opacity", 0f);
            anim.Finished += (_, _) =>
            {
                Hide();
                Opacity = 1f;
                onFinished();
            };
            _entryFadeAnim = anim;
            anim.Play();
        }
        catch
        {
            Hide();
            Opacity = 1f;
            onFinished();
        }
    }

    public void BindRecommendations(IReadOnlyList<CatalogItem> recs)
    {
        _recommendations = recs;
        // Only rebuild if user is still at the Hero top so scrolling through Episodes is never interrupted!
        if (_currentMeta is not null && Visibility && !_isScrolledDown)
        {
            RebuildAllSections(focusPrimary: false, animateHeroFadeIn: false, restoreExactFocus: true);
        }
    }

    public void UpdateBookmarkAndWatchedState(bool inLibrary, bool isMovieWatched)
    {
        _inLibrary = inLibrary;
        _isMovieWatched = isMovieWatched;
        if (_heroLibIcon is not null)
            _heroLibIcon.ResourceUrl = NuvioUiComponents.IconPath(_inLibrary ? "ic_nuvio_check.svg" : "ic_nuvio_plus.svg");
        if (_heroWatchedIcon is not null)
            _heroWatchedIcon.ResourceUrl = NuvioUiComponents.IconPath(_isMovieWatched ? "ic_nuvio_check.svg" : "ic_nav_library.svg");
    }

    private void RebuildAllSections(bool focusPrimary, bool animateHeroFadeIn = false, bool restoreExactFocus = false)
    {
        if (_currentMeta is null) return;
        var meta = _currentMeta;
        bool isSeries = meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase) && meta.Videos.Count > 0;

        _episodesBuildGen++;
        _sectionsList.ClearEntries();
        ClearStage2Header();
        ClearHeroLayer();
        _primaryHeroPlayBtn = null;
        _heroLibIcon = null;
        _heroWatchedIcon = null;
        _lastFocusedSeasonBtn = null;
        _activeEpisodesScrollRow = null;
        _hydrateEpisodesAction = null;
        _activeEpisodeCardsByNumber.Clear();
        _sectionHeaders.Clear();
        _activeSectionHeaderIdx = -1;

        // ── LAYER 1 (Photo 1): Full-Screen 1920x1080 Cinema Hero (Stage 2 cards peek natively at y=1004) ──
        var heroPrimaryEp = isSeries ? PickFeaturedEpisode(meta) : null;
        var heroButtons = BuildHeroLayer(meta, isSeries, heroPrimaryEp);

        // ── LAYER 2 (Photo 2): Unified Stage 2 Header + Scrollable Sections (Episodes/Trailers start at y=0!) ──
        var lowerBands = new List<List<View>>();
        List<View>? seasonBand = null;
        List<View>? episodeBand = null;
        int featuredEpIdx = 0;

        bool movieStartsWithTrailers = !isSeries && meta.Trailers.Count > 0;
        _activeStage2HeaderH = isSeries
            ? SeriesHeaderHeight
            : (movieStartsWithTrailers ? MovieHeaderHeightWithTrailers : MovieHeaderHeightCompact);
        _stage2Header.SizeHeight = _activeStage2HeaderH;

        if (isSeries)
        {
            var (seasonBtns, epBtns, targetEpIdx) = BuildEpisodesSection(meta, heroPrimaryEp);
            if (seasonBtns.Count > 0) { seasonBand = seasonBtns; lowerBands.Add(seasonBtns); }
            if (epBtns.Count > 0) { episodeBand = epBtns; featuredEpIdx = targetEpIdx; lowerBands.Add(epBtns); }
        }
        else
        {
            BuildMovieLogoHeader(meta, includeTrailersLabel: movieStartsWithTrailers);
        }

        if (meta.Trailers.Count > 0)
        {
            var trailerBtns = BuildTrailersSection(meta, omitSectionHeader: movieStartsWithTrailers);
            if (trailerBtns.Count > 0) lowerBands.Add(trailerBtns);
        }

        if (_recommendations.Count > 0)
        {
            var recBtns = BuildRelatedSection(_recommendations);
            if (recBtns.Count > 0) lowerBands.Add(recBtns);
        }

        var castCards = BuildCastSection(meta);
        if (castCards.Count > 0) lowerBands.Add(castCards);

        var howToWatchBtns = BuildHowToWatchSection(meta, isSeries, heroPrimaryEp);
        lowerBands.Add(howToWatchBtns);

        // Pressing Down from Hero jumps directly into the user's current/next episode to watch
        var heroDownTarget = episodeBand is { Count: > 0 }
            ? episodeBand[Math.Clamp(featuredEpIdx, 0, episodeBand.Count - 1)]
            : (lowerBands.Count > 0 && lowerBands[0].Count > 0 ? lowerBands[0][0] : null);
        for (int hIdx = 0; hIdx < heroButtons.Count; hIdx++)
        {
            int capturedHeroIdx = hIdx;
            var hb = heroButtons[hIdx];
            hb.DownFocusableView = heroDownTarget;
            hb.FocusGained += (_, _) =>
            {
                SetActiveSectionHeader(-1);
                _lastFocusedHeroBtnIndex = capturedHeroIdx;
                SetScrolledMode(false);
            };
        }

        // Wire smooth vertical D-Pad navigation across lower bands
        int topStage2BandCap = isSeries ? (seasonBand is not null ? 1 : 0) : 0;
        for (int b = 0; b < lowerBands.Count; b++)
        {
            int bandIndex = b;
            var upTarget = b > 0 && lowerBands[b - 1].Count > 0
                ? lowerBands[b - 1][0]
                : _primaryHeroPlayBtn;
            var downTarget = b + 1 < lowerBands.Count && lowerBands[b + 1].Count > 0
                ? lowerBands[b + 1][0]
                : null;
            bool isTopStage2Band = bandIndex <= topStage2BandCap;
            foreach (var v in lowerBands[b])
            {
                v.UpFocusableView = upTarget;
                v.DownFocusableView = downTarget;
                v.FocusGained += (_, _) =>
                {
                    SetScrolledMode(true, deep: !isTopStage2Band);
                    if (isTopStage2Band)
                    {
                        _sectionsList.ScrollToY(0f, animate: true);
                    }
                };
            }
        }

        if (focusPrimary)
        {
            _isScrolledDown = false;
            _isStage2Deep = false;
            _blurVeil.PositionY = 0f;
            _blurVeil.Opacity = 0f;
            _blurVeil.Hide();
            _stage2Header.PositionY = 96f;
            _stage2Header.Opacity = 0f;
            _stage2Header.Show();
            _heroLayer.Show();
            _sectionsList.Show();
            _sectionsList.ScrollToY(0f, animate: false);

            if (animateHeroFadeIn)
            {
                // Etapa 2 (300ms -> 650ms): UI Overlay + bottom peek entram juntos com fade-in (0->1) + leve subida (+14px -> 0)
                PlayHeroOverlayReveal();
            }
            else
            {
                _heroLayer.Opacity = 1f;
                _heroLayer.PositionY = 0f;
                _sectionsList.Opacity = 1f;
                _sectionsList.PositionY = Stage1PeekY;
            }
            if (_primaryHeroPlayBtn is not null)
            {
                FocusManager.Instance.SetCurrentFocusView(_primaryHeroPlayBtn);
            }
        }
        else if (_isScrolledDown)
        {
            _blurVeil.PositionY = 0f;
            _blurVeil.Opacity = 1f;
            _blurVeil.Show();
            _stage2Header.PositionY = _isStage2Deep ? -_activeStage2HeaderH : 0f;
            _stage2Header.Opacity = _isStage2Deep ? 0f : 1f;
            _stage2Header.Show();
            _heroLayer.PositionY = -520f;
            _heroLayer.Opacity = 0f;
            _heroLayer.Show();
            _sectionsList.PositionY = _isStage2Deep ? 0f : _activeStage2HeaderH;
            _sectionsList.Opacity = 1f;
            _sectionsList.Show();

            if (restoreExactFocus)
            {
                View? target = null;
                if (_lastFocusWasSeasonPill && _lastFocusedSeasonBtn is not null)
                {
                    target = _lastFocusedSeasonBtn;
                }
                else if (_lastFocusedEpisodeNumber.HasValue && _activeEpisodeCardsByNumber.TryGetValue(_lastFocusedEpisodeNumber.Value, out var epCard))
                {
                    target = epCard;
                    if (_activeEpisodesScrollRow is not null && episodeBand is not null)
                    {
                        int epIdx = episodeBand.IndexOf(epCard);
                        if (epIdx >= 0) _activeEpisodesScrollRow.ScrollToIndex(epIdx, animate: false);
                    }
                }
                else if (episodeBand is { Count: > 0 })
                {
                    int idx = Math.Clamp(featuredEpIdx, 0, episodeBand.Count - 1);
                    target = episodeBand[idx];
                    _activeEpisodesScrollRow?.ScrollToIndex(idx, animate: false);
                }
                else if (lowerBands.Count > 0 && lowerBands[0].Count > 0)
                {
                    target = lowerBands[0][0];
                }

                if (target is not null)
                {
                    FocusManager.Instance.SetCurrentFocusView(target);
                }
            }
        }
        else if (restoreExactFocus && heroButtons.Count > 0)
        {
            int hIdx = Math.Clamp(_lastFocusedHeroBtnIndex, 0, heroButtons.Count - 1);
            FocusManager.Instance.SetCurrentFocusView(heroButtons[hIdx]);
        }
    }

    private void PlayHeroOverlayReveal()
    {
        try
        {
            _overlayRevealAnim?.Stop();
            _overlayRevealAnim?.Dispose();

            _heroLayer.Opacity = 0f;
            _heroLayer.PositionY = 14f;
            _sectionsList.Opacity = 0f;
            _sectionsList.PositionY = Stage1PeekY + 14f;

            // Ensure Stage 2 overlay reveal starts around ~280-300ms after Stage 1 full-bleed crossfade began
            long elapsed = Environment.TickCount64 - _entryStartedTicks;
            int delayMs = elapsed >= 0 && elapsed < 280 ? (int)(280 - elapsed) : 0;
            const int revealMs = 350;

            var anim = new Animation(delayMs + revealMs)
            {
                DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
            };
            anim.AnimateTo(_heroLayer, "Opacity", 1f, delayMs, delayMs + revealMs);
            anim.AnimateTo(_heroLayer, "PositionY", 0f, delayMs, delayMs + revealMs);
            anim.AnimateTo(_sectionsList, "Opacity", 1f, delayMs, delayMs + revealMs);
            anim.AnimateTo(_sectionsList, "PositionY", Stage1PeekY, delayMs, delayMs + revealMs);
            _overlayRevealAnim = anim;
            anim.Play();
        }
        catch
        {
            _heroLayer.Opacity = 1f;
            _heroLayer.PositionY = 0f;
            _sectionsList.Opacity = 1f;
            _sectionsList.PositionY = Stage1PeekY;
        }
    }

    private void SetScrolledMode(bool scrolledDown, bool deep = false)
    {
        if (!scrolledDown) deep = false;
        if (_isScrolledDown == scrolledDown && _isStage2Deep == deep) return;
        bool wasScrolledDown = _isScrolledDown;
        bool wasDeep = _isStage2Deep;
        _isScrolledDown = scrolledDown;
        _isStage2Deep = deep;

        float headerH = _activeStage2HeaderH;
        const float heroSlideY = -520f;
        const float headerRiseStartY = 96f;

        float targetHeroY = scrolledDown ? heroSlideY : 0f;
        float targetHeroOpacity = scrolledDown ? 0f : 1f;
        float targetBlurOpacity = scrolledDown ? 1f : 0f;
        float targetHeaderY = scrolledDown ? (deep ? -headerH : 0f) : headerRiseStartY;
        float targetHeaderOpacity = scrolledDown && !deep ? 1f : 0f;
        float targetSectionsY = scrolledDown ? (deep ? 0f : headerH) : Stage1PeekY;

        if (scrolledDown && !wasScrolledDown)
        {
            _hydrateEpisodesAction?.Invoke();
        }

        try
        {
            if (_modeTransitionAnim is null)
            {
                // Synchronized 480ms tvOS choreography: cubic-bezier(0.22, 1, 0.36, 1) — smooth deceleration, zero bounce
                _modeTransitionAnim = new Animation(480)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
                _modeTransitionAnim.Finished += (_, _) =>
                {
                    // Hide only _blurVeil in Stage 1 (0 FBO cost); keep _heroLayer & _stage2Header shown at Opacity=0
                    // so DALi FocusManager UpFocusableView/DownFocusableView ALWAYS resolves focus back and forth!
                    if (!_isScrolledDown)
                    {
                        _blurVeil.Hide();
                    }
                };
            }
            else
            {
                _modeTransitionAnim.Stop();
                _modeTransitionAnim.Clear();
            }

            _sectionsList.Opacity = 1f;
            _sectionsList.Show();
            _blurVeil.PositionY = 0f;

            if (scrolledDown && !wasScrolledDown)
            {
                // ── Estado A -> Estado B (480ms synchronized choreography) ──
                // 1. Static backdrop crossfade (0..320ms) into blurred ambient background
                if (!_blurVeil.Visibility)
                {
                    _blurVeil.Opacity = 0f;
                    _blurVeil.Show();
                }
                _modeTransitionAnim.AnimateTo(_blurVeil, "Opacity", 1f, 0, 320);

                // 2. Hero info block slides UP (-520px) + fades OUT cleanly (0..260ms)
                _heroLayer.Show();
                _modeTransitionAnim.AnimateTo(_heroLayer, "PositionY", heroSlideY, 0, 420);
                _modeTransitionAnim.AnimateTo(_heroLayer, "Opacity", 0f, 0, 260);

                // 3. Centered Logo + Season header RISES UP (+96 -> 0) + fades IN (100..440ms)
                if (!deep)
                {
                    _stage2Header.PositionY = headerRiseStartY;
                    _stage2Header.Opacity = 0f;
                    _stage2Header.Show();
                    _modeTransitionAnim.AnimateTo(_stage2Header, "PositionY", 0f, 80, 480);
                    _modeTransitionAnim.AnimateTo(_stage2Header, "Opacity", 1f, 100, 440);
                }

                // 4. Episodes & Trailers container glides UP continuously from bottom peek to Stage 2 (0..480ms, zero fade)
                _modeTransitionAnim.AnimateTo(_sectionsList, "PositionY", targetSectionsY, 0, 480);
            }
            else if (!scrolledDown && wasScrolledDown)
            {
                // ── Symmetric Reverse: Estado B -> Estado A (480ms) ──
                _sectionsList.ScrollToY(0f, animate: false);

                // 1. Crisp Hero artwork fades back in over ambient background (80..380ms)
                _modeTransitionAnim.AnimateTo(_blurVeil, "Opacity", 0f, 60, 380);

                // 2. Hero info block descends smoothly from top (-520 -> 0) with fade-in (100..460ms)
                if (!_heroLayer.Visibility)
                {
                    _heroLayer.PositionY = heroSlideY;
                    _heroLayer.Opacity = 0f;
                    _heroLayer.Show();
                }
                _modeTransitionAnim.AnimateTo(_heroLayer, "PositionY", 0f, 0, 480);
                _modeTransitionAnim.AnimateTo(_heroLayer, "Opacity", 1f, 100, 440);

                // 3. Centered header descends slightly (0 -> +96) and fades out (0..260ms)
                if (_stage2Header.Visibility)
                {
                    _modeTransitionAnim.AnimateTo(_stage2Header, "PositionY", headerRiseStartY, 0, 340);
                    _modeTransitionAnim.AnimateTo(_stage2Header, "Opacity", 0f, 0, 240);
                }

                // 4. Episodes & Trailers container glides smoothly back down to bottom peek (0..480ms)
                _modeTransitionAnim.AnimateTo(_sectionsList, "PositionY", Stage1PeekY, 0, 480);
            }
            else if (scrolledDown && wasScrolledDown && deep != wasDeep)
            {
                // ── Stage 2 Top <-> Stage 2 Deep (Episodes/Seasons <-> Trailers/Related/Cast) ──
                _stage2Header.Show();
                _modeTransitionAnim.AnimateTo(_stage2Header, "PositionY", targetHeaderY, 0, 340);
                _modeTransitionAnim.AnimateTo(_stage2Header, "Opacity", targetHeaderOpacity, 0, 280);
                _modeTransitionAnim.AnimateTo(_sectionsList, "PositionY", targetSectionsY, 0, 360);
            }

            _modeTransitionAnim.Play();
        }
        catch
        {
            _sectionsList.Opacity = 1f;
            _sectionsList.PositionY = targetSectionsY;
            _blurVeil.PositionY = 0f;
            _blurVeil.Opacity = targetBlurOpacity;
            _heroLayer.PositionY = targetHeroY;
            _heroLayer.Opacity = targetHeroOpacity;
            _stage2Header.PositionY = targetHeaderY;
            _stage2Header.Opacity = targetHeaderOpacity;
            if (scrolledDown)
            {
                _blurVeil.Show();
            }
            else
            {
                _blurVeil.Hide();
            }
        }
    }

    private void ClearStage2Header()
    {
        while (_stage2Header.ChildCount > 0)
        {
            var c = _stage2Header.GetChildAt(0);
            _stage2Header.Remove(c);
            c.Dispose();
        }
    }

    private void ClearHeroLayer()
    {
        while (_heroLayer.ChildCount > 0)
        {
            var c = _heroLayer.GetChildAt(0);
            _heroLayer.Remove(c);
            c.Dispose();
        }
    }

    private List<View> BuildHeroLayer(MetaDetail meta, bool isSeries, EpisodeItem? featuredEp)
    {
        const float heroH = NuvioThemeTokens.ViewportHeight; // Full-screen 1080px edge-to-edge sobre o _ambientBackdrop persistente
        var section = _heroLayer;

        // Full-height left readability vignette (starts at Y=0 so ZERO horizontal seam ever appears mid-screen!)
        // + smooth bottom dark gradient BEHIND _sectionsList (so Hero text pops cleanly WITHOUT darkening peeking episode cards!).
        section.Add(PlayerVisualHelper.CreateHorizontalGradient(
            0f, 0f, 1180f, heroH,
            (0.0f, NuvioThemeTokens.FromHex("#000000", 0.62f)),
            (0.50f, NuvioThemeTokens.FromHex("#000000", 0.18f)),
            (1.0f, Color.Transparent)));

        section.Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 480f, NuvioThemeTokens.ViewportWidth, heroH - 480f,
            (0.0f, Color.Transparent),
            (0.62f, NuvioThemeTokens.FromHex("#000000", 0.68f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.90f))));

        // Nuvio TV status pill above logo (e.g. "Novo episódio: quarta", "Novo", "Disponível em DD/MM/AAAA")
        var eyebrowText = BuildHeroEyebrowText(meta, isSeries);
        if (!string.IsNullOrWhiteSpace(eyebrowText))
        {
            float pillTextW = Math.Max(72f, NuvioUiComponents.EstimateBoldTextWidth(eyebrowText!, 21f) + 18f);
            float pillW = Math.Min(680f, pillTextW + 44f);
            var eyebrowPill = new View
            {
                Position = new Position(68, 502),
                Size = new Size(pillW, 44),
                BackgroundColor = new Color(0.14f, 0.15f, 0.17f, 0.52f),
                CornerRadius = NuvioThemeTokens.UniformRadius(22f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0.75f,
                BorderlineColor = new Color(1f, 1f, 1f, 0.24f)
            };
            var eyebrowLbl = new TextLabel
            {
                Position = new Position(12, 0),
                Size = new Size(pillW - 24f, 44),
                Text = eyebrowText!,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(eyebrowLbl, "bold");
            eyebrowPill.Add(eyebrowLbl);
            section.Add(eyebrowPill);
        }

        // Clearlogo or crisp bold uppercase Title (lowered +68px to sit cleanly above peeking episodes, matching Photo 1)
        if (!string.IsNullOrWhiteSpace(meta.Logo))
        {
            var logoImg = new ImageView
            {
                Position = new Position(68, 562),
                Size = new Size(440, 134),
                FittingMode = FittingModeType.ShrinkToFit
            };
            _imageCache.LoadInto(logoImg, meta.Logo, isBackdrop: true, desiredWidth: 440, desiredHeight: 134);
            section.Add(logoImg);
        }
        else
        {
            section.Add(new TextLabel
            {
                Position = new Position(68, 604),
                Size = new Size(920, 92),
                Text = meta.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 58f,
                TextColor = Color.White,
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f),
                VerticalAlignment = VerticalAlignment.Bottom,
                Ellipsis = true
            });
        }

        // Metadata line: "Programa de TV · Ficção científica · Suspense · ★ 8.4 · [16]" via LinearLayout horizontal exato
        var metaParts = new List<string> { isSeries ? "Programa de TV" : "Filme" };
        if (meta.Genres.Count > 0) metaParts.AddRange(meta.Genres.Take(2));
        if (!string.IsNullOrWhiteSpace(meta.ImdbRating)) metaParts.Add($"★ {meta.ImdbRating}");
        bool hasCert = !string.IsNullOrWhiteSpace(meta.Certification);
        var metaLineText = string.Join(" · ", metaParts) + (hasCert ? " ·" : string.Empty);

        var metaRow = new View
        {
            Position = new Position(68, 706),
            Size = new Size(960, 34),
            BackgroundColor = Color.Transparent,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(8, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var metaLbl = new TextLabel
        {
            WidthSpecification = LayoutParamPolicies.WrapContent,
            HeightSpecification = LayoutParamPolicies.WrapContent,
            Text = metaLineText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = new Color(1f, 1f, 1f, 0.94f),
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 5f),
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = false,
            Ellipsis = false
        };
        NuvioUiComponents.ApplyFontWeight(metaLbl, "semibold");
        metaRow.Add(metaLbl);

        if (hasCert)
        {
            metaRow.Add(NuvioUiComponents.CreateAgeRatingBadge(
                meta.Certification!,
                x: 0f,
                y: 0f,
                height: 26f));
        }
        section.Add(metaRow);

        // Synopsis / Featured Episode Preview (2 lines — Photo 1)
        string previewText;
        if (isSeries && featuredEp is not null)
        {
            var epDesc = !string.IsNullOrWhiteSpace(featuredEp.Overview) ? featuredEp.Overview : meta.Description;
            previewText = $"T{featuredEp.Season}, E{featuredEp.Episode} · {featuredEp.Title}: {epDesc}";
        }
        else
        {
            previewText = meta.Description ?? string.Empty;
        }

        section.Add(new TextLabel
        {
            Position = new Position(68, 746),
            Size = new Size(880, 68),
            Text = previewText,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.88f),
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 5f),
            MultiLine = true,
            Ellipsis = true
        });

        // Date + Runtime + Real Metadata Badges only (no fake hardcoded 4K/HDR/5.1 chips)
        var infoRow = new View
        {
            Position = new Position(68, 824),
            Size = new Size(920, 34),
            BackgroundColor = Color.Transparent,
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(10, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var dateRuntimeParts = new List<string>();
        var rel = featuredEp?.Released ?? meta.ReleaseInfo;
        if (!string.IsNullOrWhiteSpace(rel)) dateRuntimeParts.Add(FormatShortDate(rel!));
        if (!string.IsNullOrWhiteSpace(meta.Runtime)) dateRuntimeParts.Add(meta.Runtime!);
        if (dateRuntimeParts.Count > 0)
        {
            infoRow.Add(new TextLabel
            {
                Size = new Size(228, 30),
                Text = string.Join("  ·  ", dateRuntimeParts),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = new Color(1f, 1f, 1f, 0.88f),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        section.Add(infoRow);

        // Action Row (Photo 1) using universal NuvioUiComponents
        var heroBtns = new List<View>();
        string playLabelText = isSeries
            ? (featuredEp is not null ? $"Reproduzir T{featuredEp.Season}E{featuredEp.Episode}" : "Reproduzir episódio")
            : "Reproduzir";

        var playBtn = NuvioUiComponents.CreatePrimaryPillButton(
            68f, 882f, isSeries ? 316f : 250f, 64f,
            text: playLabelText,
            leadingIconFile: "ic_nuvio_play.svg",
            out _,
            out _);
        playBtn.Activated += (_, _) =>
        {
            if (isSeries && featuredEp is not null) PlayEpisodeRequested?.Invoke(meta, featuredEp);
            else PlayMovieRequested?.Invoke(meta);
        };
        section.Add(playBtn);
        heroBtns.Add(playBtn);
        _primaryHeroPlayBtn = playBtn;

        float nextBtnX = (isSeries ? 402f : 336f);
        var libBtn = NuvioUiComponents.CreateCircularIconButton(
            nextBtnX, 882f,
            _inLibrary ? "ic_nuvio_check.svg" : "ic_nuvio_plus.svg",
            out var libIcon, diameter: 64f, iconSize: 32f);
        libBtn.Activated += (_, _) => ToggleLibraryRequested?.Invoke(meta);
        section.Add(libBtn);
        heroBtns.Add(libBtn);
        _heroLibIcon = libIcon;

        var watchedBtn = NuvioUiComponents.CreateCircularIconButton(
            nextBtnX + 80f, 882f,
            _isMovieWatched ? "ic_nuvio_check.svg" : "ic_nav_library.svg",
            out var watchedIcon, diameter: 64f, iconSize: 28f);
        watchedBtn.Activated += (_, _) => ToggleWatchedRequested?.Invoke(meta, null);
        section.Add(watchedBtn);
        heroBtns.Add(watchedBtn);
        _heroWatchedIcon = watchedIcon;

        if (meta.CollectionId is > 0 && !string.IsNullOrWhiteSpace(meta.CollectionName))
        {
            var colBtn = NuvioUiComponents.CreateCircularIconButton(
                nextBtnX + 160f, 882f,
                "ic_nav_collections.svg",
                out _, diameter: 64f, iconSize: 28f);
            colBtn.Activated += (_, _) => CollectionRequested?.Invoke(meta.CollectionId.Value, meta.CollectionName!);
            section.Add(colBtn);
            heroBtns.Add(colBtn);
        }

        for (int i = 0; i < heroBtns.Count; i++)
        {
            if (i > 0) heroBtns[i].LeftFocusableView = heroBtns[i - 1];
            if (i + 1 < heroBtns.Count) heroBtns[i].RightFocusableView = heroBtns[i + 1];
        }

        // Bottom-Right "Estrelando ..." (Exact Photo 1!)
        var starNames = meta.CastMembers.Count > 0
            ? meta.CastMembers.Take(3).Select(c => c.Name).ToList()
            : meta.Cast.Take(3).ToList();
        if (starNames.Count > 0)
        {
            section.Add(new TextLabel
            {
                Position = new Position(1280, 886),
                Size = new Size(572, 66),
                Text = $"Estrelando {string.Join(", ", starNames)}",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = new Color(1f, 1f, 1f, 0.88f),
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
                HorizontalAlignment = HorizontalAlignment.End,
                VerticalAlignment = VerticalAlignment.Center,
                MultiLine = true,
                Ellipsis = true
            });
        }

        // Stage 1 bottom peek comes natively from _sectionsList positioned at Stage1PeekY (zero duplicate peek images!)
        return heroBtns;
    }

    private void BuildMovieLogoHeader(MetaDetail meta, bool includeTrailersLabel)
    {
        if (!string.IsNullOrWhiteSpace(meta.Logo))
        {
            var topLogo = new ImageView
            {
                Position = new Position((NuvioThemeTokens.ViewportWidth - 360f) / 2f, 34f),
                Size = new Size(360, 96),
                FittingMode = FittingModeType.ShrinkToFit
            };
            _imageCache.LoadInto(topLogo, meta.Logo, isBackdrop: true, desiredWidth: 360, desiredHeight: 96);
            _stage2Header.Add(topLogo);
        }
        else
        {
            var titleLbl = new TextLabel
            {
                Position = new Position(460, 40),
                Size = new Size(1000, 78),
                Text = meta.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 44f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
            _stage2Header.Add(titleLbl);
        }

        if (includeTrailersLabel)
        {
            var trailersLbl = new TextLabel
            {
                Position = new Position(68, 146),
                Size = new Size(800, 40),
                Text = "Trailers e prévias",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 28f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(trailersLbl, "bold");
            _stage2Header.Add(trailersLbl);
        }
    }

    private (List<View> SeasonButtons, List<View> EpisodeCards, int FeaturedEpisodeIndex) BuildEpisodesSection(MetaDetail meta, EpisodeItem? featuredEp)
    {
        var seasons = meta.Videos.Select(v => v.Season).Where(s => s > 0).Distinct().OrderBy(s => s).ToList();
        var eps = meta.Videos.Where(v => v.Season == _selectedSeason).OrderBy(v => v.Episode).ToList();

        // Centered Clearlogo + Season Pills live in _stage2Header (slides into Y=0..244 in Stage 2)
        if (!string.IsNullOrWhiteSpace(meta.Logo))
        {
            var topLogo = new ImageView
            {
                Position = new Position((NuvioThemeTokens.ViewportWidth - 360f) / 2f, 38f),
                Size = new Size(360, 96),
                FittingMode = FittingModeType.ShrinkToFit
            };
            _imageCache.LoadInto(topLogo, meta.Logo, isBackdrop: true, desiredWidth: 360, desiredHeight: 96);
            _stage2Header.Add(topLogo);
        }
        else
        {
            _stage2Header.Add(new TextLabel
            {
                Position = new Position(460, 44),
                Size = new Size(1000, 78),
                Text = meta.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 44f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            });
        }

        var seasonRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 68f, itemWidth: 204f, gap: 16f, paddingLeft: 68f)
        {
            Position = new Position(0, 166)
        };
        _stage2Header.Add(seasonRow);

        var seasonBtns = new List<View>();
        foreach (var s in seasons)
        {
            int seasonNum = s;
            bool isSelected = seasonNum == _selectedSeason;
            var btn = new NuvioFocusableCard(
                width: 196f,
                height: 54f,
                normalBackground: isSelected ? new Color(1f, 1f, 1f, 0.24f) : Color.Transparent,
                focusedBackground: Color.White,
                focusRingColor: Color.Transparent,
                cornerRadius: 27f,
                focusedScale: 1.05f,
                borderless: true);
            var lbl = new TextLabel
            {
                Size = new Size(196, 54),
                Text = L.F("detail.season_n", seasonNum),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 23f,
                TextColor = isSelected ? Color.White : new Color(1f, 1f, 1f, 0.72f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(lbl, "bold");
            btn.Add(lbl);
            btn.FocusGained += (_, _) =>
            {
                SetActiveSectionHeader(-1);
                lbl.TextColor = Color.Black;
                _lastFocusedSeasonBtn = btn;
                _lastFocusWasSeasonPill = true;
            };
            btn.FocusLost += (_, _) => lbl.TextColor = isSelected ? Color.White : new Color(1f, 1f, 1f, 0.72f);
            btn.Activated += (_, _) =>
            {
                if (_selectedSeason == seasonNum) return;
                _selectedSeason = seasonNum;
                RebuildAllSections(focusPrimary: false);
                if (_lastFocusedSeasonBtn is not null)
                {
                    FocusManager.Instance.SetCurrentFocusView(_lastFocusedSeasonBtn);
                }
            };
            btn.LongPressed += (_, _) => SeasonLongPressed?.Invoke(meta, seasonNum);
            seasonRow.AddItem(btn);
            seasonBtns.Add(btn);
            if (isSelected) _lastFocusedSeasonBtn = btn;
        }

        // Episode Cards Row starts right at Y=0 inside _sectionsList so the REAL episode cards peek cleanly at Y=1004 in Stage 1!
        const float sectionH = 468f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        var epRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 456f, itemWidth: 418f, gap: 26f, paddingLeft: 68f)
        {
            Position = new Position(0, 0)
        };
        _activeEpisodesScrollRow = epRow;
        section.Add(epRow);

        var epCards = new List<View>(eps.Count);
        var epMaterialized = new bool[eps.Count];
        var epThumbImgByIdx = new ImageView?[eps.Count];
        var epThumbUrlByIdx = new string?[eps.Count];
        var epThumbLoaded = new bool[eps.Count];
        var epFocusCallbacks = new Action<bool>?[eps.Count];
        _episodeFooterTargets.Clear();
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        int buildGen = _episodesBuildGen;
        var unfocusedTint = new Color(1f, 1f, 1f, 0.72f);

        // Cria somente o esqueleto leve de foco (1 view por episódio) e materializa as 18 views internas
        // sob demanda para séries extensas (ex.: Black Clover com 170+ eps) abrirem instantaneamente (<10ms).
        for (int epIdx = 0; epIdx < eps.Count; epIdx++)
        {
            var card = new NuvioFocusableCard(
                width: 418f,
                height: 438f,
                normalBackground: Color.Transparent,
                focusedBackground: Color.Transparent,
                focusRingColor: Color.Transparent,
                cornerRadius: 24f,
                focusedScale: 1.04f,
                borderless: true);
            epRow.AddItem(card);
            epCards.Add(card);
            _activeEpisodeCardsByNumber[eps[epIdx].Episode] = card;
        }

        void MaterializeEpisodeCard(int idx)
        {
            if (idx < 0 || idx >= eps.Count || epMaterialized[idx] || buildGen != _episodesBuildGen) return;
            epMaterialized[idx] = true;

            var episode = eps[idx];
            var card = epCards[idx];

            // Top 16:9 Thumbnail with REAL GPU curved corners (hidratação sob demanda)
            var thumbBox = new View
            {
                Position = new Position(0, 0),
                Size = new Size(418f, 234f),
                BackgroundColor = NuvioThemeTokens.Surface
            };
            NuvioUiComponents.ApplyRoundedCorners(thumbBox, NuvioUiComponents.CardCornerRadius);
            var thumbImg = new ImageView
            {
                Size = new Size(418f, 234f),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(thumbImg, NuvioUiComponents.CardCornerRadius);
            var thumbUrl = !string.IsNullOrWhiteSpace(episode.Thumbnail) ? episode.Thumbnail : meta.Background;
            epThumbImgByIdx[idx] = thumbImg;
            epThumbUrlByIdx[idx] = thumbUrl;
            thumbBox.Add(thumbImg);

            // Subtle unfocused dim veil (removed on focus so the focused episode pops bright white vs resting gray)
            var thumbDimVeil = new View
            {
                Size = new Size(418f, 234f),
                BackgroundColor = new Color(0f, 0f, 0f, 0.18f)
            };
            NuvioUiComponents.ApplyRoundedCorners(thumbDimVeil, NuvioUiComponents.CardCornerRadius);
            thumbBox.Add(thumbDimVeil);

            var epScrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 152f, 418f, 82f,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.0f, Color.Transparent),
                (1.0f, NuvioThemeTokens.FromHex("#000000", 0.78f)));
            thumbBox.Add(epScrim);

            var progKey = WatchProgressEntry.BuildProgressKey(contentId, episode.Season, episode.Episode);
            bool hasProg = _progressMap.TryGetValue(progKey, out var prog) && prog is { IsCompleted: false, PositionMs: > 5_000 };
            bool epWatched = _watchedEpisodeKeys.Contains($"{meta.Id}:{episode.Season}:{episode.Episode}") || (prog?.IsCompleted == true);

            // Bottom-left inline status row:
            // - In progress (EP 1): [▶] [====--] 47 min (remaining)
            // - Watched (EP 2/3):   [↺] 59 min
            // - Unwatched (EP 4):   [▶] 1 h e 3 min
            var statusRow = new View
            {
                Position = new Position(16, 192),
                Size = new Size(386, 28),
                BackgroundColor = Color.Transparent,
                Layout = new LinearLayout
                {
                    LinearOrientation = LinearLayout.Orientation.Horizontal,
                    CellPadding = new Size2D(8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            string statusIconFile = epWatched && !hasProg ? "ic_nuvio_replay.svg" : "ic_nuvio_play.svg";
            float statusIconSz = epWatched && !hasProg ? 21f : 20f;
            var statusIcon = NuvioUiComponents.CreateMonochromeIcon(statusIconFile, 0f, 0f, statusIconSz, unfocusedTint);
            statusRow.Add(statusIcon);

            View? inlineProgressFill = null;
            string statusText;
            if (hasProg && prog is not null)
            {
                const float barW = 50f;
                const float barH = 5.5f;
                var pTrack = new View
                {
                    Size = new Size(barW, barH),
                    BackgroundColor = new Color(1f, 1f, 1f, 0.34f),
                    CornerRadius = NuvioThemeTokens.UniformRadius(barH / 2f),
                    CornerRadiusPolicy = VisualTransformPolicyType.Absolute
                };
                inlineProgressFill = new View
                {
                    Size = new Size(Math.Max(6f, barW * (float)Math.Clamp(prog.ProgressFraction, 0.05, 1.0)), barH),
                    BackgroundColor = unfocusedTint,
                    CornerRadius = NuvioThemeTokens.UniformRadius(barH / 2f),
                    CornerRadiusPolicy = VisualTransformPolicyType.Absolute
                };
                pTrack.Add(inlineProgressFill);
                statusRow.Add(pTrack);

                long remainingMs = prog.DurationMs > prog.PositionMs
                    ? prog.DurationMs - prog.PositionMs
                    : (episode.RuntimeMinutes is > 0 ? Math.Max(60_000L, episode.RuntimeMinutes.Value * 60_000L - prog.PositionMs) : 0L);
                int remainingMin = remainingMs > 0
                    ? Math.Max(1, (int)Math.Ceiling(remainingMs / 60_000.0))
                    : (episode.RuntimeMinutes ?? 0);
                statusText = remainingMin > 0
                    ? FormatEpisodeDuration(remainingMin)
                    : (!string.IsNullOrWhiteSpace(meta.Runtime) ? meta.Runtime! : $"Ep {episode.Episode}");
            }
            else
            {
                statusText = episode.RuntimeMinutes is > 0
                    ? FormatEpisodeDuration(episode.RuntimeMinutes.Value)
                    : (!string.IsNullOrWhiteSpace(meta.Runtime) ? meta.Runtime! : $"Ep {episode.Episode}");
            }

            var statusTimeLbl = new TextLabel
            {
                WidthSpecification = LayoutParamPolicies.WrapContent,
                HeightSpecification = LayoutParamPolicies.WrapContent,
                Text = statusText,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 18f,
                TextColor = unfocusedTint,
                TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 4f),
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(statusTimeLbl, "semibold");
            statusRow.Add(statusTimeLbl);
            thumbBox.Add(statusRow);
            card.Add(thumbBox);

            // Bottom Nuvio TV Frosted Metadata Box (authentic GPU blur ONLY on the single focused card!)
            var infoBox = new View
            {
                Position = new Position(0, 244),
                Size = new Size(418f, 188f),
                BackgroundColor = Color.Transparent,
                CornerRadius = NuvioThemeTokens.UniformRadius(NuvioUiComponents.CardCornerRadius),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0f
            };
            var infoBlurBg = new View
            {
                Position = new Position(0, 0),
                Size = new Size(418f, 188f),
                BackgroundColor = NuvioThemeTokens.FromHex("#232323", 0.62f),
                CornerRadius = NuvioThemeTokens.UniformRadius(NuvioUiComponents.CardCornerRadius),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0f
            };
            bool blurApplied = false;
            infoBlurBg.Hide();
            infoBox.Add(infoBlurBg);
            var epEyebrowLbl = new TextLabel
            {
                Position = new Position(18, 12),
                Size = new Size(368, 22),
                Text = L.F("detail.episode_n", episode.Episode),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 15f,
                TextColor = new Color(1f, 1f, 1f, 0.56f)
            };
            NuvioUiComponents.ApplyFontWeight(epEyebrowLbl, "semibold");
            infoBox.Add(epEyebrowLbl);

            var epTitleLbl = new TextLabel
            {
                Position = new Position(18, 36),
                Size = new Size(368, 28),
                Text = string.IsNullOrWhiteSpace(episode.Title) ? $"Episódio {episode.Episode}" : episode.Title,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = new Color(1f, 1f, 1f, 0.74f),
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(epTitleLbl, "bold");
            infoBox.Add(epTitleLbl);

            var epDescLbl = new TextLabel
            {
                Position = new Position(18, 68),
                Size = new Size(368, 78),
                Text = episode.Overview ?? string.Empty,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 17f,
                TextColor = new Color(1f, 1f, 1f, 0.58f),
                MultiLine = true,
                Ellipsis = true
            };
            infoBox.Add(epDescLbl);

            TextLabel? epFooterLbl = null;
            var footerParts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(episode.Released))
            {
                footerParts.Add(FormatShortDate(episode.Released!));
            }
            var epRating = episode.Rating;
            if (string.IsNullOrWhiteSpace(epRating) && _currentMeta is not null)
            {
                var refreshed = _currentMeta.Videos.FirstOrDefault(v => v.Season == episode.Season && v.Episode == episode.Episode);
                if (!string.IsNullOrWhiteSpace(refreshed?.Rating)) epRating = refreshed!.Rating;
            }
            if (!string.IsNullOrWhiteSpace(epRating))
            {
                footerParts.Add($"★ {epRating}");
            }
            bool epHasCert = !string.IsNullOrWhiteSpace(meta.Certification);
            if (footerParts.Count > 0 || epHasCert)
            {
                var footerRow = new View
                {
                    Position = new Position(18, 151),
                    Size = new Size(368, 24),
                    BackgroundColor = Color.Transparent,
                    Layout = new LinearLayout
                    {
                        LinearOrientation = LinearLayout.Orientation.Horizontal,
                        CellPadding = new Size2D(7, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                var footerText = footerParts.Count > 0
                    ? string.Join(" · ", footerParts) + (epHasCert ? " ·" : string.Empty)
                    : string.Empty;
                epFooterLbl = new TextLabel
                {
                    WidthSpecification = LayoutParamPolicies.WrapContent,
                    HeightSpecification = LayoutParamPolicies.WrapContent,
                    Text = footerText,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 16f,
                    TextColor = new Color(1f, 1f, 1f, 0.56f),
                    VerticalAlignment = VerticalAlignment.Center,
                    MultiLine = false,
                    Ellipsis = false
                };
                NuvioUiComponents.ApplyFontWeight(epFooterLbl, "semibold");
                footerRow.Add(epFooterLbl);
                _episodeFooterTargets[(episode.Season, episode.Episode)] = (epFooterLbl, episode.Released, epHasCert);

                if (epHasCert)
                {
                    footerRow.Add(NuvioUiComponents.CreateAgeRatingBadge(
                        meta.Certification!,
                        x: 0f,
                        y: 0f,
                        height: 22f));
                }
                infoBox.Add(footerRow);
            }
            card.Add(infoBox);

            epFocusCallbacks[idx] = isFocused =>
            {
                thumbBox.BorderlineWidth = 0f;
                if (isFocused)
                {
                    thumbDimVeil.Hide();
                    statusIcon.Color = Color.White;
                    statusTimeLbl.TextColor = Color.White;
                    if (inlineProgressFill is not null) inlineProgressFill.BackgroundColor = Color.White;
                    epEyebrowLbl.TextColor = new Color(1f, 1f, 1f, 0.86f);
                    epTitleLbl.TextColor = Color.White;
                    epDescLbl.TextColor = new Color(1f, 1f, 1f, 0.90f);
                    if (epFooterLbl is not null) epFooterLbl.TextColor = new Color(1f, 1f, 1f, 0.86f);
                    if (!blurApplied)
                    {
                        blurApplied = true;
                        if (!UiAnimationHelper.TryApplyBackgroundBlur(infoBlurBg, 24f))
                        {
                            infoBlurBg.BackgroundColor = NuvioThemeTokens.FromHex("#232323", 0.84f);
                        }
                    }
                    infoBlurBg.Show();
                }
                else
                {
                    thumbDimVeil.Show();
                    statusIcon.Color = unfocusedTint;
                    statusTimeLbl.TextColor = unfocusedTint;
                    if (inlineProgressFill is not null) inlineProgressFill.BackgroundColor = unfocusedTint;
                    epEyebrowLbl.TextColor = new Color(1f, 1f, 1f, 0.56f);
                    epTitleLbl.TextColor = new Color(1f, 1f, 1f, 0.74f);
                    epDescLbl.TextColor = new Color(1f, 1f, 1f, 0.58f);
                    if (epFooterLbl is not null) epFooterLbl.TextColor = new Color(1f, 1f, 1f, 0.56f);
                    infoBlurBg.Hide();
                }
            };
        }

        void HydrateEpisodeThumbsAround(int centerIdx)
        {
            if (eps.Count == 0 || buildGen != _episodesBuildGen) return;
            int start = Math.Max(0, centerIdx - 2);
            int end = Math.Min(eps.Count - 1, centerIdx + 7);
            for (int idx = start; idx <= end; idx++)
            {
                MaterializeEpisodeCard(idx);
                var imgView = epThumbImgByIdx[idx];
                var url = epThumbUrlByIdx[idx];
                if (imgView is null || string.IsNullOrWhiteSpace(url)) continue;
                // Re-tenta automaticamente se o ImageView ficou sem textura ou invisível (Opacity < 0.05)
                if (epThumbLoaded[idx] && !string.IsNullOrEmpty(imgView.ResourceUrl) && imgView.Opacity >= 0.05f) continue;
                epThumbLoaded[idx] = true;
                _imageCache.LoadInto(imgView, url, isBackdrop: true, desiredWidth: 418, desiredHeight: 234, fadeInOnLoad: true);
            }

            // Gently pre-warm the next 6 episode thumbs to disk cache on the background preload lane
            int preStart = end + 1;
            int preEnd = Math.Min(eps.Count - 1, end + 6);
            for (int idx = preStart; idx <= preEnd; idx++)
            {
                var preUrl = !string.IsNullOrWhiteSpace(eps[idx].Thumbnail) ? eps[idx].Thumbnail : meta.Background;
                if (!string.IsNullOrWhiteSpace(preUrl))
                {
                    _imageCache.Preload(preUrl!, isBackdrop: true, maxWidthHint: 418);
                }
            }
        }

        for (int epIdx = 0; epIdx < eps.Count; epIdx++)
        {
            int localEpIdx = epIdx;
            var episode = eps[epIdx];
            var card = (NuvioFocusableCard)epCards[epIdx];

            card.FocusGained += (_, _) =>
            {
                MaterializeEpisodeCard(localEpIdx);
                SetActiveSectionHeader(-1);
                epFocusCallbacks[localEpIdx]?.Invoke(true);
                HydrateEpisodeThumbsAround(localEpIdx);
                _lastFocusedEpisodeNumber = episode.Episode;
                _lastFocusWasSeasonPill = false;
                EpisodeFocused?.Invoke(meta, episode);
            };
            card.FocusLost += (_, _) =>
            {
                epFocusCallbacks[localEpIdx]?.Invoke(false);
            };
            card.Activated += (_, _) => PlayEpisodeRequested?.Invoke(meta, episode);
            card.LongPressed += (_, _) => EpisodeLongPressed?.Invoke(meta, episode);
        }

        int featuredIdx = featuredEp is not null && featuredEp.Season == _selectedSeason
            ? Math.Max(0, eps.FindIndex(e => e.Episode == featuredEp.Episode))
            : 0;
        HydrateEpisodeThumbsAround(0);
        if (featuredIdx > 0)
        {
            HydrateEpisodeThumbsAround(featuredIdx);
            epRow.ScrollToIndex(featuredIdx, animate: false);
        }

        // Materializa progressivamente os episódios próximos em lotes minúsculos de 3 por frame na UI thread
        int bgStart = Math.Max(0, featuredIdx - 4);
        int bgEnd = Math.Min(eps.Count - 1, featuredIdx + 18);
        void ScheduleNextChunk(int cursor)
        {
            if (cursor > bgEnd || buildGen != _episodesBuildGen) return;
            UiThreadDispatcher.Post(() =>
            {
                if (buildGen != _episodesBuildGen) return;
                int built = 0;
                int c = cursor;
                while (c <= bgEnd && built < 3)
                {
                    if (!epMaterialized[c])
                    {
                        MaterializeEpisodeCard(c);
                        built++;
                    }
                    c++;
                }
                if (c <= bgEnd) ScheduleNextChunk(c);
            });
        }
        ScheduleNextChunk(bgStart);

        _hydrateEpisodesAction = () =>
        {
            int curIdx = epRow.FocusedIndex >= 0 ? epRow.FocusedIndex : featuredIdx;
            HydrateEpisodeThumbsAround(curIdx);
        };
        epRow.Scrolled += (idx, _) => HydrateEpisodeThumbsAround(idx);
        _sectionsList.AddEntry(section, sectionH, epCards.ToArray());
        return (seasonBtns, epCards, featuredIdx);
    }

    private List<View> BuildTrailersSection(MetaDetail meta, bool omitSectionHeader = false)
    {
        float sectionH = omitSectionHeader ? 248f : 290f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = omitSectionHeader ? -1 : RegisterSectionHeader(section, "Trailers e prévias", unfocusedY: 14f, focusedY: 0f);

        var row = new NuvioScrollRow(
            NuvioThemeTokens.ViewportWidth,
            omitSectionHeader ? 244f : 256f,
            itemWidth: 384f,
            gap: 26f,
            paddingLeft: 68f,
            paddingTop: omitSectionHeader ? 0f : 20f)
        {
            Position = new Position(0, omitSectionHeader ? 0f : 44f)
        };
        section.Add(row);

        var cards = new List<View>();
        foreach (var tr in meta.Trailers.Take(8))
        {
            var card = new NuvioFocusableCard(
                width: 384f,
                height: 216f,
                normalBackground: NuvioThemeTokens.Surface,
                focusedBackground: NuvioThemeTokens.Surface,
                focusRingColor: Color.Transparent,
                cornerRadius: NuvioUiComponents.CardCornerRadius,
                focusedScale: 1.08f,
                borderless: true,
                enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

            var img = new ImageView
            {
                Size = new Size(384f, 216f),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
            if (!string.IsNullOrWhiteSpace(tr.ThumbnailUrl))
            {
                _imageCache.LoadInto(img, tr.ThumbnailUrl, isBackdrop: true);
            }
            card.Add(img);

            var trScrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 114f, 384f, 102f,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.0f, Color.Transparent),
                (1.0f, NuvioThemeTokens.FromHex("#000000", 0.88f)));
            card.Add(trScrim);

            card.Add(new TextLabel
            {
                Position = new Position(16, 150),
                Size = new Size(352, 28),
                Text = tr.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = Color.White,
                Ellipsis = true
            });
            var langHint = tr.Language.Equals("pt", StringComparison.OrdinalIgnoreCase)
                ? "Português"
                : "Legendado PT";
            card.Add(new TextLabel
            {
                Position = new Position(16, 180),
                Size = new Size(352, 24),
                Text = $"▶  {tr.Type} · {langHint}",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 16f,
                TextColor = new Color(1f, 1f, 1f, 0.78f)
            });

            var capturedTrailer = tr;
            card.FocusGained += (_, _) => SetActiveSectionHeader(headerIdx);
            card.Activated += (_, _) => TrailerPlayRequested?.Invoke(meta, capturedTrailer);

            row.AddItem(card);
            cards.Add(card);
        }

        _sectionsList.AddEntry(section, sectionH, cards.ToArray());
        return cards;
    }

    private List<View> BuildRelatedSection(IReadOnlyList<CatalogItem> recs)
    {
        const float sectionH = 478f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = RegisterSectionHeader(section, "Relacionados", unfocusedY: 14f, focusedY: 0f);

        var row = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 428f, itemWidth: 252f, gap: 26f, paddingLeft: 68f, paddingTop: 24f)
        {
            Position = new Position(0, 44)
        };
        section.Add(row);

        var cards = new List<View>();
        foreach (var item in recs.Take(16))
        {
            var rec = item;
            var card = new NuvioFocusableCard(
                width: 252f,
                height: 374f,
                normalBackground: NuvioThemeTokens.Surface,
                focusedBackground: NuvioThemeTokens.Surface,
                focusRingColor: Color.Transparent,
                cornerRadius: NuvioUiComponents.CardCornerRadius,
                focusedScale: 1.10f,
                borderless: true,
                enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

            var img = new ImageView
            {
                Size = new Size(252f, 374f),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
            if (!string.IsNullOrWhiteSpace(rec.Poster))
            {
                _imageCache.LoadInto(img, rec.Poster, isBackdrop: false);
            }
            card.Add(img);

            var relScrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 240f, 252f, 134f,
                NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
                (0.0f, Color.Transparent),
                (1.0f, NuvioThemeTokens.FromHex("#000000", 0.92f)));
            card.Add(relScrim);

            card.Add(new TextLabel
            {
                Position = new Position(14, 304),
                Size = new Size(224, 30),
                Text = rec.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 19f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                Ellipsis = true
            });

            var typeStr = rec.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Programa de TV" : "Filme";
            if (!string.IsNullOrWhiteSpace(rec.ReleaseInfo)) typeStr += $" · {rec.ReleaseInfo}";
            var recTypeLbl = new TextLabel
            {
                Position = new Position(14, 338),
                Size = new Size(224, 24),
                Text = typeStr,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 15f,
                TextColor = NuvioUiComponents.CardSecondaryUnfocusedColor,
                HorizontalAlignment = HorizontalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(recTypeLbl, "semibold");
            card.Add(recTypeLbl);

            card.FocusGained += (_, _) =>
            {
                SetActiveSectionHeader(headerIdx);
                recTypeLbl.TextColor = Color.White;
            };
            card.FocusLost += (_, _) => recTypeLbl.TextColor = NuvioUiComponents.CardSecondaryUnfocusedColor;
            card.Activated += (_, _) => RecommendationActivated?.Invoke(rec);
            row.AddItem(card);
            cards.Add(card);
        }

        _sectionsList.AddEntry(section, sectionH, cards.ToArray());
        return cards;
    }

    private List<View> BuildCastSection(MetaDetail meta)
    {
        var members = meta.CastMembers.Count > 0
            ? meta.CastMembers
            : meta.Cast.Select(name => new CastMemberItem { Name = name }).ToList();

        if (!string.IsNullOrWhiteSpace(meta.Director) && !members.Any(m => m.Name.Equals(meta.Director, StringComparison.OrdinalIgnoreCase)))
        {
            members = members.Append(new CastMemberItem { Name = meta.Director!, Character = "Direção" }).ToList();
        }

        if (members.Count == 0) return new List<View>();

        const float sectionH = 368f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = RegisterSectionHeader(section, "Elenco e equipe", unfocusedY: 14f, focusedY: 0f);

        var row = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 336f, itemWidth: 232f, gap: 30f, paddingLeft: 68f, paddingTop: 22f)
        {
            Position = new Position(0, 44)
        };
        section.Add(row);

        // Strict Nuvio TV surface palette for cast fallbacks + REAL circular rounded photo ImageView!
        Color[] palette = { NuvioThemeTokens.Surface, NuvioThemeTokens.Secondary, NuvioThemeTokens.Border };
        var cards = new List<View>();

        for (int i = 0; i < Math.Min(14, members.Count); i++)
        {
            var m = members[i];
            var holder = new NuvioFocusableCard(
                width: 232f,
                height: 298f,
                normalBackground: Color.Transparent,
                focusedBackground: Color.Transparent,
                focusRingColor: Color.Transparent,
                cornerRadius: 24f,
                focusedScale: 1.09f,
                borderless: true);

            // Exact Nuvio TV 216x216 Circular Portrait with real circular photo masking + depth shadow!
            var circle = new View
            {
                Position = new Position(8, 6),
                Size = new Size(216f, 216f),
                BackgroundColor = palette[i % palette.Length],
                CornerRadius = NuvioThemeTokens.UniformRadius(108f),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                BorderlineWidth = 0f
            };

            var initials = BuildInitials(m.Name);
            circle.Add(new TextLabel
            {
                Size = new Size(216, 216),
                Text = initials,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 54f,
                TextColor = NuvioThemeTokens.TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (!string.IsNullOrWhiteSpace(m.ProfileUrl))
            {
                var photo = new ImageView
                {
                    Size = new Size(216f, 216f),
                    FittingMode = FittingModeType.ScaleToFill,
                    CornerRadius = NuvioThemeTokens.UniformRadius(108f),
                    CornerRadiusPolicy = VisualTransformPolicyType.Absolute
                };
                _imageCache.LoadInto(photo, m.ProfileUrl, isBackdrop: false);
                circle.Add(photo);
            }
            holder.Add(circle);

            holder.Add(new TextLabel
            {
                Position = new Position(0, 232),
                Size = new Size(232, 30),
                Text = m.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                Ellipsis = true
            });

            if (!string.IsNullOrWhiteSpace(m.Character))
            {
                holder.Add(new TextLabel
                {
                    Position = new Position(0, 264),
                    Size = new Size(232, 24),
                    Text = m.Character,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 17f,
                    TextColor = new Color(1f, 1f, 1f, 0.68f),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Ellipsis = true
                });
            }

            var capturedMember = m;
            holder.FocusGained += (_, _) => SetActiveSectionHeader(headerIdx);
            holder.Activated += (_, _) => CastMemberActivated?.Invoke(capturedMember);
            row.AddItem(holder);
            cards.Add(holder);
        }

        _sectionsList.AddEntry(section, sectionH, cards.ToArray());
        return cards;
    }

    private List<View> BuildHowToWatchSection(MetaDetail meta, bool isSeries, EpisodeItem? featuredEp)
    {
        const float sectionH = 220f;
        var section = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
            BackgroundColor = Color.Transparent
        };

        int headerIdx = RegisterSectionHeader(section, "Como assistir", unfocusedY: 14f, focusedY: 0f);

        var watchCard = new NuvioFocusableCard(
            width: 460f,
            height: 126f,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.80f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 26f,
            focusedScale: 1.04f,
            borderless: true,
            enableDepthShadow: true)
        {
            Position = new Position(68, 56)
        };

        var brandBox = new View
        {
            Position = new Position(18, 20),
            Size = new Size(146, 86),
            BackgroundColor = NuvioThemeTokens.FromHex("#101622"),
            CornerRadius = NuvioThemeTokens.UniformRadius(18f)
        };
        brandBox.Add(new TextLabel
        {
            Size = new Size(146, 86),
            Text = "NUVIO",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 26f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        watchCard.Add(brandBox);

        var titleLbl = new TextLabel
        {
            Position = new Position(184, 24),
            Size = new Size(256, 30),
            Text = L.T("common.play"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = Color.White
        };
        var sub1 = new TextLabel
        {
            Position = new Position(184, 56),
            Size = new Size(256, 24),
            Text = L.T("detail.choose_source"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            Ellipsis = true
        };
        var seasons = meta.Videos.Select(v => v.Season).Where(s => s > 0).Distinct().OrderBy(s => s).ToList();
        var movieMetaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(meta.ReleaseInfo)) movieMetaParts.Add(meta.ReleaseInfo!);
        if (!string.IsNullOrWhiteSpace(meta.Runtime)) movieMetaParts.Add(meta.Runtime!);
        if (!string.IsNullOrWhiteSpace(meta.ImdbRating)) movieMetaParts.Add($"★ {meta.ImdbRating}");
        var sub2Text = isSeries && seasons.Count > 0
            ? (seasons.Count == 1 ? "Temporada 1" : $"Temporadas {seasons[0]}–{seasons[^1]}")
            : (movieMetaParts.Count > 0 ? string.Join(" · ", movieMetaParts) : "Ver fontes disponíveis");
        var sub2 = new TextLabel
        {
            Position = new Position(184, 82),
            Size = new Size(256, 24),
            Text = sub2Text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16f,
            TextColor = new Color(1f, 1f, 1f, 0.64f),
            Ellipsis = true
        };
        watchCard.Add(titleLbl);
        watchCard.Add(sub1);
        watchCard.Add(sub2);

        watchCard.FocusGained += (_, _) =>
        {
            SetActiveSectionHeader(headerIdx);
            titleLbl.TextColor = Color.Black;
            sub1.TextColor = new Color(0f, 0f, 0f, 0.76f);
            sub2.TextColor = new Color(0f, 0f, 0f, 0.62f);
        };
        watchCard.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            sub1.TextColor = new Color(1f, 1f, 1f, 0.78f);
            sub2.TextColor = new Color(1f, 1f, 1f, 0.64f);
        };
        watchCard.Activated += (_, _) =>
        {
            if (isSeries && featuredEp is not null) PlayEpisodeRequested?.Invoke(meta, featuredEp);
            else PlayMovieRequested?.Invoke(meta);
        };
        section.Add(watchCard);

        _sectionsList.AddEntry(section, sectionH, watchCard);
        return new List<View> { watchCard };
    }

    private int RegisterSectionHeader(View section, string title, float unfocusedY, float focusedY)
    {
        var lbl = NuvioUiComponents.CreateSectionHeader(title, x: 68f, y: unfocusedY, width: 900f, pixelSize: 32f);
        section.Add(lbl);
        int idx = _sectionHeaders.Count;
        _sectionHeaders.Add(new SectionHeaderState(lbl, unfocusedY, focusedY));
        return idx;
    }

    private void SetActiveSectionHeader(int idx)
    {
        if (_activeSectionHeaderIdx == idx) return;
        if (_activeSectionHeaderIdx >= 0 && _activeSectionHeaderIdx < _sectionHeaders.Count)
        {
            var prev = _sectionHeaders[_activeSectionHeaderIdx];
            NuvioUiComponents.AnimateSectionHeaderFocus(prev.Label, isFocused: false, prev.UnfocusedY, prev.FocusedY, ref prev.Anim);
        }
        _activeSectionHeaderIdx = idx;
        if (idx >= 0 && idx < _sectionHeaders.Count)
        {
            var cur = _sectionHeaders[idx];
            NuvioUiComponents.AnimateSectionHeaderFocus(cur.Label, isFocused: true, cur.UnfocusedY, cur.FocusedY, ref cur.Anim);
        }
    }

    public void ApplyEpisodeRatingsInPlace(MetaDetail updatedMeta)
    {
        if (_currentMeta is null || !string.Equals(_currentMeta.Id, updatedMeta.Id, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        _currentMeta = updatedMeta;
        if (_episodeFooterTargets.Count == 0 || updatedMeta.Videos.Count == 0)
        {
            return;
        }

        foreach (var ep in updatedMeta.Videos)
        {
            if (string.IsNullOrWhiteSpace(ep.Rating)) continue;
            if (!_episodeFooterTargets.TryGetValue((ep.Season, ep.Episode), out var target)) continue;

            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(target.Released))
            {
                parts.Add(FormatShortDate(target.Released!));
            }
            parts.Add($"★ {ep.Rating}");
            target.Label.Text = string.Join(" · ", parts) + (target.HasCert ? " ·" : string.Empty);
        }
    }

    private static string? BuildHeroEyebrowText(MetaDetail meta, bool isSeries)
    {
        var today = DateTime.Today;
        if (isSeries && meta.Videos.Count > 0)
        {
            DateTime? nextUpcoming = null;
            DateTime? latestAired = null;
            foreach (var ep in meta.Videos)
            {
                if (ep.Season <= 0) continue;
                if (!TryParseIsoDate(ep.Released, out var dt)) continue;
                var d = dt.Date;
                if (d >= today)
                {
                    if (nextUpcoming is null || d < nextUpcoming.Value) nextUpcoming = d;
                }
                else
                {
                    if (latestAired is null || d > latestAired.Value) latestAired = d;
                }
            }

            if (nextUpcoming is not null)
            {
                var diff = (nextUpcoming.Value - today).TotalDays;
                if (diff <= 7)
                {
                    return $"Novo episódio: {GetPortugueseWeekday(nextUpcoming.Value.DayOfWeek)}";
                }
                return $"Novo episódio: {nextUpcoming.Value:dd/MM}";
            }

            if (latestAired is not null && (today - latestAired.Value).TotalDays <= 14)
            {
                return "Novo episódio";
            }
        }

        if (TryParseIsoDate(meta.ReleaseInfo, out var relDate))
        {
            var rd = relDate.Date;
            if (rd > today)
            {
                return $"Disponível em {rd:dd/MM/yyyy}";
            }
            if ((today - rd).TotalDays <= 30)
            {
                return "Novo";
            }
        }

        return null;
    }

    private static bool TryParseIsoDate(string? raw, out DateTime result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim().Length < 8) return false;
        return DateTime.TryParse(raw.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out result);
    }

    private static string GetPortugueseWeekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "segunda",
        DayOfWeek.Tuesday => "terça",
        DayOfWeek.Wednesday => "quarta",
        DayOfWeek.Thursday => "quinta",
        DayOfWeek.Friday => "sexta",
        DayOfWeek.Saturday => "sábado",
        DayOfWeek.Sunday => "domingo",
        _ => string.Empty
    };

    public EpisodeItem? GetFeaturedEpisode() => _currentMeta is not null ? PickFeaturedEpisode(_currentMeta) : null;

    private EpisodeItem? PickFeaturedEpisode(MetaDetail meta)
    {
        if (meta.Videos.Count == 0) return null;
        var ordered = meta.Videos
            .Where(v => v.Season > 0)
            .OrderBy(v => v.Season)
            .ThenBy(v => v.Episode)
            .ToList();
        if (ordered.Count == 0) ordered = meta.Videos.OrderBy(v => v.Season).ThenBy(v => v.Episode).ToList();
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;

        // Regra igual ao Nuvio Android (nextUpFromFurthestEpisode):
        // 1. Encontra o episódio concluído mais avançado da série (ex.: Ep 78 -> próximo é Ep 79, nunca volta pro Ep 67).
        int furthestCompletedIdx = -1;
        long furthestCompletedTs = -1;
        int bestInProgressIdx = -1;
        long bestInProgressTs = -1;

        for (int i = 0; i < ordered.Count; i++)
        {
            var ep = ordered[i];
            var key = WatchProgressEntry.BuildProgressKey(contentId, ep.Season, ep.Episode);
            var altKey = WatchProgressEntry.BuildProgressKey(meta.Id, ep.Season, ep.Episode);
            if (!_progressMap.TryGetValue(key, out var p) && !string.Equals(altKey, key, StringComparison.OrdinalIgnoreCase))
            {
                _progressMap.TryGetValue(altKey, out p);
            }

            bool completed = _watchedEpisodeKeys.Contains($"{meta.Id}:{ep.Season}:{ep.Episode}") ||
                             (p?.IsCompleted == true);
            if (completed)
            {
                furthestCompletedIdx = i;
                if (p is not null && p.LastWatchedMs > furthestCompletedTs)
                {
                    furthestCompletedTs = p.LastWatchedMs;
                }
            }
            else if (p is { IsCompleted: false, PositionMs: > 5_000 })
            {
                if (p.LastWatchedMs >= bestInProgressTs)
                {
                    bestInProgressTs = p.LastWatchedMs;
                    bestInProgressIdx = i;
                }
            }
        }

        // 2. Episódio em andamento só vence se for igual/posterior ao mais avançado concluído
        //    OU se tiver sido reproduzido MAIS RECENTEMENTE que ele.
        if (bestInProgressIdx >= 0 &&
            (furthestCompletedIdx < 0 || bestInProgressIdx >= furthestCompletedIdx || (furthestCompletedTs >= 0 && bestInProgressTs > furthestCompletedTs)))
        {
            return ordered[bestInProgressIdx];
        }

        // 3. Próximo episódio lançado após o episódio concluído mais avançado (NextUp)
        if (furthestCompletedIdx >= 0)
        {
            for (int i = furthestCompletedIdx + 1; i < ordered.Count; i++)
            {
                if (ordered[i].IsReleased) return ordered[i];
            }
        }

        // 4. Fallback: primeiro episódio lançado não assistido, ou último lançado
        for (int i = 0; i < ordered.Count; i++)
        {
            var ep = ordered[i];
            if (!ep.IsReleased) continue;
            var key = WatchProgressEntry.BuildProgressKey(contentId, ep.Season, ep.Episode);
            bool completed = _watchedEpisodeKeys.Contains($"{meta.Id}:{ep.Season}:{ep.Episode}") ||
                             (_progressMap.TryGetValue(key, out var p) && p.IsCompleted);
            if (!completed) return ep;
        }

        return ordered.LastOrDefault(e => e.IsReleased) ?? ordered[0];
    }

    private static string FormatEpisodeDuration(int totalMinutes)
    {
        if (totalMinutes <= 0) return string.Empty;
        int h = totalMinutes / 60;
        int m = totalMinutes % 60;
        if (h > 0 && m > 0) return $"{h} h e {m} min";
        if (h > 0) return $"{h} h";
        return $"{m} min";
    }

    private static string FormatShortDate(string raw)
    {
        if (DateTime.TryParse(raw, out var dt))
            return dt.ToString("dd/MM/yyyy");
        return raw.Length > 12 ? raw[..10] : raw;
    }

    private static string BuildInitials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2) return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
        return name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();
    }
}
