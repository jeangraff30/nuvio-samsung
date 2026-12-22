using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Nuvio TV Store ("Loja") inspired view for Synced Nuvio Collections & TMDB Sagas:
/// - Landing (Photos 1 & 2): Edge-to-edge Hero showcase highlighting featured collections
///   ("Explorar" white pill, ">" next-slide button, centered pagination dots) with the ranked
///   collections shelf peeking at the bottom, scrolling down exactly like HomeCatalogView
///   (smooth parallax Hero fade into #2C2E33 slate) to reveal collection-by-collection horizontal rows.
/// - Detail (Photos 3 & 4): Full-bleed matte tvOS slate-lavender screen with centered collection title,
///   2:3 vertical posters (centered strip for <=6 titles or smooth 6-column scrollable grid for >6 titles),
///   focus-revealed metadata badge, and centered bottom action pill.
/// </summary>
public sealed class CollectionsView : View
{
    private sealed record CollectionEntry(
        string Key,
        string Title,
        string Eyebrow,
        string Overview,
        string? BackdropUrl,
        bool IsTmdb,
        int TmdbId,
        IReadOnlyList<CatalogItem> Items);

    private sealed record ShelfRowBinding(
        string Key,
        NuvioScrollRow ScrollRow,
        List<(ImageView Img, string? Url, bool IsBackdrop, int W, int H)> ImageTargets,
        bool Hydrated);

    private const int DetailGridCols = 6;
    private const float DetailCardW = 256f;
    private const float DetailCardH = 384f;
    private const float DetailCardGap = 28f;
    private const float DetailPaddingLeft = 96f;

    private readonly PosterImageCache _imageCache;
    private View? _topNavReturnTarget;

    // ── Store Landing Layer (Full-Bleed 1920x1080, Home-style Hero + Scrollable Collection Rows) ──
    private readonly View _storeContainer;
    private readonly ImageView _heroBackdrop;
    private readonly View _heroLeftScrim;
    private readonly View _heroBottomScrim;
    private readonly View _heroContentLayer;
    private readonly TextLabel _heroTitle;
    private readonly TextLabel _heroEyebrow;
    private readonly TextLabel _heroOverview;
    private readonly NuvioFocusableCard _exploreBtn;
    private readonly NuvioFocusableCard _nextHeroBtn;
    private readonly View _heroDotsHost;
    private readonly View _rowsBackdrop;
    private readonly NuvioVerticalList _rowsList;

    // ── Collection Detail Layer (Full-Bleed 1920x1080, Photos 3 & 4) ──
    private readonly View _detailContainer;
    private readonly ImageView _detailTintBackdrop;
    private readonly TextLabel _detailTitle;
    private readonly TextLabel _detailSubtitle;
    private readonly NuvioScrollRow _detailStripRow;
    private readonly NuvioVerticalList _detailGridList;
    private readonly NuvioFocusableCard _detailBackBtn;

    private readonly List<CollectionEntry> _entries = new();
    private readonly Dictionary<int, TmdbCollectionInfo> _tmdbCache = new();
    private readonly List<ShelfRowBinding> _rowBindings = new();
    private readonly List<View> _detailGridFirstRow = new();
    private int _heroIndex;
    private bool _heroCollapsed;
    private bool _inDetailView;
    private Animation? _heroAnim;

    public event Action<int, string>? TmdbCollectionSelected;
    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;

    public CollectionsView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.FromHex("#2C2E33");
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // ══════════════════════════════════════════════════════════════════
        // 1. STORE LANDING VIEW (Full-Bleed 1920x1080 — Exact Home + Loja)
        // ══════════════════════════════════════════════════════════════════
        _storeContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.FromHex("#2C2E33"),
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };
        Add(_storeContainer);

        _heroBackdrop = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.FromHex("#1B2234")
        };
        _storeContainer.Add(_heroBackdrop);

        _heroLeftScrim = PlayerVisualHelper.CreateHorizontalGradient(
            0f, 0f, 1180f, NuvioThemeTokens.ViewportHeight,
            (0.0f, new Color(0.05f, 0.07f, 0.11f, 0.90f)),
            (0.55f, new Color(0.05f, 0.07f, 0.11f, 0.50f)),
            (1.0f, Color.Transparent));
        _storeContainer.Add(_heroLeftScrim);

        _heroBottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, 620f, NuvioThemeTokens.ViewportWidth, 460f,
            (0.0f, Color.Transparent),
            (0.55f, NuvioThemeTokens.FromHex("#141519", 0.72f)),
            (1.0f, NuvioThemeTokens.FromHex("#2C2E33", 0.96f)));
        _storeContainer.Add(_heroBottomScrim);

        _heroContentLayer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, 820f),
            BackgroundColor = Color.Transparent
        };
        _storeContainer.Add(_heroContentLayer);

        _heroTitle = new TextLabel
        {
            Position = new Position(86, 372),
            Size = new Size(760, 124),
            Text = L.T("collections.title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 48f,
            TextColor = Color.White,
            MultiLine = true,
            Ellipsis = true,
            VerticalAlignment = VerticalAlignment.Bottom,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f)
        };
        NuvioUiComponents.ApplyFontWeight(_heroTitle, "bold");
        _heroContentLayer.Add(_heroTitle);

        _heroEyebrow = new TextLabel
        {
            Position = new Position(86, 506),
            Size = new Size(720, 30),
            Text = L.T("collections.subtitle"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.88f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_heroEyebrow, "semibold");
        _heroContentLayer.Add(_heroEyebrow);

        _heroOverview = new TextLabel
        {
            Position = new Position(86, 544),
            Size = new Size(680, 60),
            Text = L.T("collections.description"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            MultiLine = true,
            Ellipsis = true
        };
        _heroContentLayer.Add(_heroOverview);

        // White rounded "Explorar" pill + circular ">" next button (exact Photos 1 & 2)
        _exploreBtn = new NuvioFocusableCard(
            width: 214f, height: 58f,
            normalBackground: NuvioThemeTokens.FromHex("#E5E5EA", 0.90f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 29f, focusedScale: 1.07f, borderless: true, enableDepthShadow: true)
        {
            Position = new Position(86, 624)
        };
        var exploreLbl = new TextLabel
        {
            Size = new Size(214, 58),
            Text = "Explorar",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = NuvioThemeTokens.FromHex("#1C1C1E"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(exploreLbl, "semibold");
        _exploreBtn.Add(exploreLbl);
        _exploreBtn.FocusGained += (_, _) => SetHeroCollapsed(false);
        _exploreBtn.Activated += (_, _) => OpenHeroCollection();
        _heroContentLayer.Add(_exploreBtn);

        _nextHeroBtn = new NuvioFocusableCard(
            width: 58f, height: 58f,
            normalBackground: new Color(1f, 1f, 1f, 0.18f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 29f, focusedScale: 1.09f, borderless: true)
        {
            Position = new Position(318, 624)
        };
        var nextLbl = new TextLabel
        {
            Size = new Size(58, 58),
            Text = "›",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 34f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(nextLbl, "semibold");
        _nextHeroBtn.Add(nextLbl);
        _nextHeroBtn.FocusGained += (_, _) =>
        {
            nextLbl.TextColor = Color.Black;
            SetHeroCollapsed(false);
        };
        _nextHeroBtn.FocusLost += (_, _) => nextLbl.TextColor = Color.White;
        _nextHeroBtn.Activated += (_, _) => CycleHeroSlide(+1);
        _heroContentLayer.Add(_nextHeroBtn);

        _exploreBtn.RightFocusableView = _nextHeroBtn;
        _nextHeroBtn.LeftFocusableView = _exploreBtn;

        _heroDotsHost = new View
        {
            Position = new Position(780, 728),
            Size = new Size(360, 24),
            BackgroundColor = Color.Transparent
        };
        _heroContentLayer.Add(_heroDotsHost);

        // Smooth Home-style slate backdrop revealed when scrolling down through collection shelves
        _rowsBackdrop = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.FromHex("#2C2E33"),
            Opacity = 0f
        };
        _storeContainer.Add(_rowsBackdrop);

        // Vertical scrollable list starting at Y = 776 (peeking below Hero like Photos 1 & 2, expanding to Y = 96 on scroll like Home!)
        _rowsList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 96f, gap: 22f)
        {
            Position = new Position(0, 776)
        };
        _storeContainer.Add(_rowsList);

        // ══════════════════════════════════════════════════════════════════
        // 2. COLLECTION DETAIL VIEW (Full-Bleed 1920x1080, mesmo fundo cinza #2C2E33 da Home)
        // ══════════════════════════════════════════════════════════════════
        _detailContainer = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = NuvioThemeTokens.FromHex("#2C2E33"),
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };

        _detailTintBackdrop = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            FittingMode = FittingModeType.ScaleToFill,
            Opacity = 0f
        };
        _detailTintBackdrop.Hide();
        _detailContainer.Add(_detailTintBackdrop);

        _detailTitle = new TextLabel
        {
            Position = new Position(120, 88),
            Size = new Size(1680, 64),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 48f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_detailTitle, "bold");
        _detailContainer.Add(_detailTitle);

        _detailSubtitle = new TextLabel
        {
            Position = new Position(240, 160),
            Size = new Size(1440, 52),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.80f),
            HorizontalAlignment = HorizontalAlignment.Center,
            MultiLine = true,
            Ellipsis = true
        };
        _detailContainer.Add(_detailSubtitle);

        // Single centered horizontal strip for compact sagas (<= 6 titles, Photo 4)
        _detailStripRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 490f, itemWidth: DetailCardW, gap: DetailCardGap, paddingLeft: DetailPaddingLeft, paddingTop: 32f)
        {
            Position = new Position(0, 260)
        };
        _detailContainer.Add(_detailStripRow);

        // 6-column vertical scrollable grid for larger collections (> 6 titles, Photo 3)
        _detailGridList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 236f, gap: 26f)
        {
            Position = new Position(0, 236)
        };
        _detailGridList.Hide();
        _detailContainer.Add(_detailGridList);

        _detailBackBtn = new NuvioFocusableCard(
            width: 284f, height: 56f,
            normalBackground: NuvioThemeTokens.FromHex("#737690", 0.72f),
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 28f, focusedScale: 1.07f, borderless: true, enableDepthShadow: true)
        {
            Position = new Position((NuvioThemeTokens.ViewportWidth - 284f) / 2f, 900)
        };
        var backBtnLbl = new TextLabel
        {
            Size = new Size(284, 56),
            Text = L.T("collections.back"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(backBtnLbl, "semibold");
        _detailBackBtn.Add(backBtnLbl);
        _detailBackBtn.FocusGained += (_, _) => backBtnLbl.TextColor = NuvioThemeTokens.FromHex("#1C1C1E");
        _detailBackBtn.FocusLost += (_, _) => backBtnLbl.TextColor = Color.White;
        _detailBackBtn.Activated += (_, _) => CloseDetailView();
        _detailContainer.Add(_detailBackBtn);

        _detailContainer.Hide();
        Add(_detailContainer);

        BindCollections(Array.Empty<SyncedCollectionSummary>());
    }

    public bool IsDetailOpen => _inDetailView;

    public bool HandleBackKey()
    {
        if (!_inDetailView) return false;
        CloseDetailView();
        return true;
    }

    public View? GetPrimaryFocusView()
    {
        if (_inDetailView)
        {
            if (_detailGridList.Visibility && _detailGridFirstRow.Count > 0) return _detailGridFirstRow[0];
            return _detailStripRow.FirstItem ?? _detailBackBtn;
        }
        return _exploreBtn;
    }

    public void BindTopExitView(View? topNav)
    {
        _topNavReturnTarget = topNav;
        _exploreBtn.UpFocusableView = topNav;
        _nextHeroBtn.UpFocusableView = topNav;
        if (_detailStripRow.FirstItem is not null)
        {
            _detailStripRow.BindVerticalNeighbors(topNav, _detailBackBtn);
        }
        foreach (var v in _detailGridFirstRow)
        {
            v.UpFocusableView = topNav;
        }
    }

    public void BindCollections(IReadOnlyList<SyncedCollectionSummary> synced)
    {
        _entries.Clear();

        foreach (var col in synced)
        {
            var backdrop = !string.IsNullOrWhiteSpace(col.Backdrop)
                ? col.Backdrop
                : col.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Background))?.Background
                  ?? col.Items.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Poster))?.Poster;
            _entries.Add(new CollectionEntry(
                Key: $"sync:{col.Id}",
                Title: col.Title,
                Eyebrow: $"Coleção Nuvio Sync · {col.Items.Count} títulos",
                Overview: "Coleção personalizada sincronizada da sua conta Nuvio.",
                BackdropUrl: backdrop,
                IsTmdb: false,
                TmdbId: 0,
                Items: col.Items));
        }

        foreach (var (id, name) in TmdbMetadataClient.CuratedCollectionPresets)
        {
            if (_tmdbCache.TryGetValue(id, out var cached))
            {
                _entries.Add(new CollectionEntry(
                    Key: $"tmdb:{id}",
                    Title: string.IsNullOrWhiteSpace(cached.Name) ? name : cached.Name,
                    Eyebrow: $"Saga TMDB · {cached.Parts.Count} filmes",
                    Overview: string.IsNullOrWhiteSpace(cached.Overview)
                        ? "Explore todos os filmes da saga em ordem cronológica."
                        : cached.Overview!,
                    BackdropUrl: cached.Backdrop ?? cached.Poster,
                    IsTmdb: true,
                    TmdbId: id,
                    Items: cached.Parts));
            }
            else
            {
                _entries.Add(new CollectionEntry(
                    Key: $"tmdb:{id}",
                    Title: name,
                    Eyebrow: "Saga TMDB · Coleção Oficial",
                    Overview: "Explore todos os filmes da saga em ordem cronológica e abra detalhes instantaneamente.",
                    BackdropUrl: null,
                    IsTmdb: true,
                    TmdbId: id,
                    Items: Array.Empty<CatalogItem>()));
            }
        }

        RebuildLandingShelves();
        _heroIndex = Math.Clamp(_heroIndex, 0, Math.Max(0, _entries.Count - 1));
        UpdateHeroDisplay();
    }

    /// <summary>
    /// Enriches a TMDB Saga in the background (Hero backdrop + its own collection shelf row)
    /// WITHOUT forcing navigation into the Detail view.
    /// </summary>
    public void EnrichTmdbCollection(TmdbCollectionInfo info)
    {
        _tmdbCache[info.Id] = info;
        int existingIdx = _entries.FindIndex(e => e.IsTmdb && e.TmdbId == info.Id);
        if (existingIdx >= 0)
        {
            var cur = _entries[existingIdx];
            _entries[existingIdx] = cur with
            {
                Title = string.IsNullOrWhiteSpace(info.Name) ? cur.Title : info.Name,
                Eyebrow = $"Saga TMDB · {info.Parts.Count} filmes",
                Overview = string.IsNullOrWhiteSpace(info.Overview) ? cur.Overview : info.Overview!,
                BackdropUrl = info.Backdrop ?? info.Poster ?? cur.BackdropUrl,
                Items = info.Parts
            };
        }
        else
        {
            _entries.Add(new CollectionEntry(
                Key: $"tmdb:{info.Id}",
                Title: info.Name,
                Eyebrow: $"Saga TMDB · {info.Parts.Count} filmes",
                Overview: info.Overview ?? "Ordem cronológica",
                BackdropUrl: info.Backdrop ?? info.Poster,
                IsTmdb: true,
                TmdbId: info.Id,
                Items: info.Parts));
        }

        if (!_inDetailView)
        {
            bool heroFocused = ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), _exploreBtn)
                            || ReferenceEquals(FocusManager.Instance.GetCurrentFocusView(), _nextHeroBtn);
            RebuildLandingShelves();
            UpdateHeroDisplay();
            if (heroFocused)
            {
                FocusManager.Instance.SetCurrentFocusView(_exploreBtn);
            }
        }
    }

    public void BindTmdbCollection(TmdbCollectionInfo info)
    {
        _tmdbCache[info.Id] = info;
        int existingIdx = _entries.FindIndex(e => e.IsTmdb && e.TmdbId == info.Id);
        if (existingIdx >= 0)
        {
            var cur = _entries[existingIdx];
            _entries[existingIdx] = cur with
            {
                Title = string.IsNullOrWhiteSpace(info.Name) ? cur.Title : info.Name,
                Eyebrow = $"Saga TMDB · {info.Parts.Count} filmes",
                Overview = string.IsNullOrWhiteSpace(info.Overview) ? cur.Overview : info.Overview!,
                BackdropUrl = info.Backdrop ?? info.Poster ?? cur.BackdropUrl,
                Items = info.Parts
            };
        }

        BindItems(info.Name, info.Overview ?? "Ordem cronológica", info.Parts, focusResults: true, backdropUrl: info.Backdrop);
    }

    public void BindItems(string title, string? overview, IReadOnlyList<CatalogItem> items, bool focusResults, string? backdropUrl = null)
    {
        _detailTitle.Text = items.Count > 0 ? $"{title} ({items.Count})" : title;
        _detailSubtitle.Text = string.IsNullOrWhiteSpace(overview)
            ? "Selecione qualquer título para abrir detalhes e reproduzir."
            : overview;

        _ = backdropUrl;

        _detailStripRow.ClearItems();
        _detailGridList.ClearEntries();
        _detailGridFirstRow.Clear();

        bool useGrid = items.Count > DetailGridCols;
        if (!useGrid)
        {
            // Photo 4: Compact single centered row of 2:3 tall posters + centered pill below
            _detailGridList.Hide();
            _detailStripRow.Show();
            _detailBackBtn.Show();

            foreach (var item in items)
            {
                var card = CreateDetailPosterCard(item);
                _detailStripRow.AddItem(card);
            }

            _detailStripRow.BindVerticalNeighbors(_topNavReturnTarget, _detailBackBtn);
            _detailBackBtn.UpFocusableView = _detailStripRow.FirstItem ?? _topNavReturnTarget;
        }
        else
        {
            // Photo 3: Smooth 6-column vertical scrollable grid of 2:3 tall posters
            _detailStripRow.Hide();
            _detailBackBtn.Hide();
            _detailGridList.Show();

            var rows = new List<List<NuvioFocusableCard>>();
            for (int start = 0; start < items.Count; start += DetailGridCols)
            {
                var rowPanel = new View
                {
                    Size = new Size(NuvioThemeTokens.ViewportWidth, DetailCardH + 44f),
                    BackgroundColor = Color.Transparent
                };
                var rowCards = new List<NuvioFocusableCard>();
                int end = Math.Min(items.Count, start + DetailGridCols);
                for (int idx = start; idx < end; idx++)
                {
                    int col = idx - start;
                    var card = CreateDetailPosterCard(items[idx]);
                    card.Position = new Position(DetailPaddingLeft + col * (DetailCardW + DetailCardGap), 18f);
                    rowPanel.Add(card);
                    rowCards.Add(card);
                }

                for (int c = 0; c < rowCards.Count; c++)
                {
                    if (c > 0) rowCards[c].LeftFocusableView = rowCards[c - 1];
                    if (c + 1 < rowCards.Count) rowCards[c].RightFocusableView = rowCards[c + 1];
                }

                if (rows.Count == 0)
                {
                    _detailGridFirstRow.AddRange(rowCards);
                }
                rows.Add(rowCards);
                _detailGridList.AddEntry(rowPanel, DetailCardH + 44f, rowCards.ToArray());
            }

            for (int r = 0; r < rows.Count; r++)
            {
                for (int c = 0; c < rows[r].Count; c++)
                {
                    rows[r][c].UpFocusableView = r == 0
                        ? _topNavReturnTarget
                        : rows[r - 1][Math.Min(c, rows[r - 1].Count - 1)];
                    if (r + 1 < rows.Count)
                    {
                        rows[r][c].DownFocusableView = rows[r + 1][Math.Min(c, rows[r + 1].Count - 1)];
                    }
                }
            }
        }

        _inDetailView = true;
        _storeContainer.Hide();
        _detailContainer.Show();
        _detailContainer.RaiseToTop();

        if (focusResults)
        {
            View? target = useGrid
                ? (_detailGridFirstRow.Count > 0 ? _detailGridFirstRow[0] : _detailBackBtn)
                : (_detailStripRow.FirstItem ?? _detailBackBtn);
            FocusManager.Instance.SetCurrentFocusView(target);
        }
    }

    private void RebuildLandingShelves()
    {
        _rowsList.ClearEntries();
        _rowBindings.Clear();

        // ── Row 0 (peeking at bottom of Hero, matching Photos 1 & 2): Coleções em Destaque (numeradas) ──
        if (_entries.Count > 0)
        {
            const float rankCardW = 320f;
            const float rankCardH = 196f;
            const float containerH = 294f;
            int rowIdx = _rowBindings.Count;

            var container = new View
            {
                Size = new Size(NuvioThemeTokens.ViewportWidth, containerH),
                BackgroundColor = Color.Transparent
            };
            container.Add(NuvioUiComponents.CreateSectionHeader(L.T("collections.featured"), x: 86f, y: 2f, width: 1500f, pixelSize: 30f));

            var scrollRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 236f, itemWidth: rankCardW, gap: 24f, paddingLeft: 86f, paddingTop: 18f)
            {
                Position = new Position(0, 50)
            };
            container.Add(scrollRow);

            var targets = new List<(ImageView, string?, bool, int, int)>();
            var focusChildren = new List<View>();

            for (int i = 0; i < _entries.Count; i++)
            {
                int idx = i;
                var entry = _entries[i];
                var (card, bgImg) = CreateRankedCollectionCard(idx + 1, entry, () =>
                {
                    _heroIndex = idx;
                    UpdateHeroDisplay();
                    OnRowEntered(rowIdx);
                }, () =>
                {
                    _heroIndex = idx;
                    OpenEntry(entry);
                });
                scrollRow.AddItem(card);
                targets.Add((bgImg, entry.BackdropUrl, true, (int)rankCardW, (int)rankCardH));
                focusChildren.Add(card);
            }

            _rowsList.AddEntry(container, containerH, focusChildren.ToArray());
            _rowBindings.Add(new ShelfRowBinding("featured_collections", scrollRow, targets, Hydrated: false));
        }

        // ── Rows 1..N (scrolling down like Home): Uma fileira horizontal por coleção (títulos 2:3 + "Ver Coleção ›") ──
        foreach (var entry in _entries)
        {
            if (entry.Items.Count == 0) continue;

            int rowIdx = _rowBindings.Count;
            const float cardW = 262f;
            const float cardH = 390f;
            const float containerH = 528f;

            var container = new View
            {
                Size = new Size(NuvioThemeTokens.ViewportWidth, containerH),
                BackgroundColor = Color.Transparent
            };
            container.Add(NuvioUiComponents.CreateSectionHeader(entry.Title, x: 86f, y: 2f, width: 1500f, pixelSize: 32f));

            var scrollRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 456f, itemWidth: cardW, gap: 28f, paddingLeft: 86f, paddingTop: 26f)
            {
                Position = new Position(0, 56)
            };
            container.Add(scrollRow);

            var targets = new List<(ImageView, string?, bool, int, int)>();
            var focusChildren = new List<View>();
            int visibleCount = Math.Min(12, entry.Items.Count);

            for (int i = 0; i < visibleCount; i++)
            {
                var item = entry.Items[i];
                var (card, posterImg) = CreateHomeStyleCollectionItemCard(item, () => OnRowEntered(rowIdx));
                scrollRow.AddItem(card);
                targets.Add((posterImg, item.Poster, false, (int)cardW, (int)cardH));
                focusChildren.Add(card);
            }

            var capturedEntry = entry;
            var seeAll = new NuvioFocusableCard(cardW, cardH, NuvioThemeTokens.Surface, NuvioThemeTokens.Accent, Color.Transparent, NuvioUiComponents.CardCornerRadius, 1.08f, borderless: true, enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(seeAll, NuvioUiComponents.CardCornerRadius);
            var seeAllLbl = new TextLabel
            {
                Size = new Size(cardW, cardH),
                Text = L.T("collections.view_collection"),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 24f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            NuvioUiComponents.ApplyFontWeight(seeAllLbl, "semibold");
            seeAll.Add(seeAllLbl);
            seeAll.FocusGained += (_, _) =>
            {
                seeAllLbl.TextColor = Color.Black;
                OnRowEntered(rowIdx);
            };
            seeAll.FocusLost += (_, _) => seeAllLbl.TextColor = Color.White;
            seeAll.Activated += (_, _) => OpenEntry(capturedEntry);
            scrollRow.AddItem(seeAll);
            focusChildren.Add(seeAll);

            _rowsList.AddEntry(container, containerH, focusChildren.ToArray());
            _rowBindings.Add(new ShelfRowBinding(entry.Key, scrollRow, targets, Hydrated: false));
        }

        // Liga navegação vertical entre Hero e fileiras de coleções
        for (int r = 0; r < _rowBindings.Count; r++)
        {
            var up = r == 0 ? _exploreBtn : _rowBindings[r - 1].ScrollRow.FirstItem;
            var down = r + 1 < _rowBindings.Count ? _rowBindings[r + 1].ScrollRow.FirstItem : null;
            _rowBindings[r].ScrollRow.BindVerticalNeighbors(up, down);
        }

        var firstRowTarget = _rowBindings.Count > 0 ? _rowBindings[0].ScrollRow.FirstItem : null;
        _exploreBtn.DownFocusableView = firstRowTarget;
        _nextHeroBtn.DownFocusableView = firstRowTarget;

        HydrateRowsAround(0);
    }

    private void OnRowEntered(int rowIdx)
    {
        // Row 0 fica visível na base do Hero (Fotos 1 & 2); a partir da Row 1 o Hero recolhe suavemente como na Home!
        SetHeroCollapsed(rowIdx >= 1);
        HydrateRowsAround(rowIdx);
    }

    private void SetHeroCollapsed(bool collapsed)
    {
        if (_heroCollapsed == collapsed) return;
        _heroCollapsed = collapsed;

        float targetRowsY = collapsed ? 96f : 776f;
        float targetHeroY = collapsed ? -180f : 0f;
        float targetHeroOp = collapsed ? 0.0f : 1.0f;
        float targetBackdropOp = collapsed ? 1.0f : 0.0f;

        try
        {
            _heroAnim?.Stop();
            _heroAnim?.Dispose();
            _heroAnim = new Animation(260)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            _heroAnim.AnimateTo(_rowsList, "PositionY", targetRowsY);
            _heroAnim.AnimateTo(_heroContentLayer, "PositionY", targetHeroY);
            _heroAnim.AnimateTo(_heroContentLayer, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_heroBackdrop, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_heroLeftScrim, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_heroBottomScrim, "Opacity", targetHeroOp);
            _heroAnim.AnimateTo(_rowsBackdrop, "Opacity", targetBackdropOp);
            _heroAnim.Play();
        }
        catch
        {
            _rowsList.PositionY = targetRowsY;
            _heroContentLayer.PositionY = targetHeroY;
            _heroContentLayer.Opacity = targetHeroOp;
            _heroBackdrop.Opacity = targetHeroOp;
            _heroLeftScrim.Opacity = targetHeroOp;
            _heroBottomScrim.Opacity = targetHeroOp;
            _rowsBackdrop.Opacity = targetBackdropOp;
        }
    }

    private void HydrateRowsAround(int centerRow)
    {
        for (int i = Math.Max(0, centerRow - 1); i <= Math.Min(_rowBindings.Count - 1, centerRow + 2); i++)
        {
            var b = _rowBindings[i];
            if (b.Hydrated) continue;
            foreach (var (img, url, isBg, w, h) in b.ImageTargets)
            {
                if (!string.IsNullOrWhiteSpace(url))
                {
                    _imageCache.LoadInto(img, url, isBackdrop: isBg, desiredWidth: w, desiredHeight: h);
                }
            }
            _rowBindings[i] = b with { Hydrated = true };
        }
    }

    private (NuvioFocusableCard Card, ImageView BgImg) CreateRankedCollectionCard(
        int rank,
        CollectionEntry entry,
        Action onFocused,
        Action onActivated)
    {
        const float w = 320f;
        const float h = 196f;
        var accentPalette = new[]
        {
            "#1E3A5F", "#4A235A", "#1B4F72", "#512E5F", "#145A32", "#78281F", "#2C3E50"
        };
        var baseBg = NuvioThemeTokens.FromHex(accentPalette[(rank - 1) % accentPalette.Length]);

        var card = new NuvioFocusableCard(
            width: w, height: h,
            normalBackground: baseBg,
            focusedBackground: baseBg,
            focusRingColor: Color.Transparent,
            cornerRadius: 20f, focusedScale: 1.09f, borderless: true, enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, 20f);

        var bgImg = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(w, h),
            FittingMode = FittingModeType.ScaleToFill
        };
        NuvioUiComponents.ApplyRoundedCorners(bgImg, 20f);
        card.Add(bgImg);

        card.Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, w, h,
            NuvioThemeTokens.UniformRadius(20f),
            (0.0f, new Color(0f, 0f, 0f, 0.25f)),
            (0.60f, new Color(0f, 0f, 0f, 0.56f)),
            (1.0f, new Color(0f, 0f, 0f, 0.90f))));

        var rankLbl = new TextLabel
        {
            Position = new Position(16, 6),
            Size = new Size(88, 66),
            Text = rank.ToString(),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 52f,
            TextColor = Color.White,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 3f), 8f)
        };
        NuvioUiComponents.ApplyFontWeight(rankLbl, "bold");
        card.Add(rankLbl);

        var titleLbl = new TextLabel
        {
            Position = new Position(18, 118),
            Size = new Size(w - 36f, 40),
            Text = entry.Title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = Color.White,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        var tagLbl = new TextLabel
        {
            Position = new Position(18, 158),
            Size = new Size(w - 36f, 24),
            Text = entry.IsTmdb ? "Saga TMDB" : $"Nuvio Sync · {entry.Items.Count}",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            Ellipsis = true
        };
        card.Add(tagLbl);

        card.FocusGained += (_, _) => onFocused();
        card.Activated += (_, _) => onActivated();
        return (card, bgImg);
    }

    private (NuvioFocusableCard Card, ImageView PosterImg) CreateHomeStyleCollectionItemCard(CatalogItem item, Action onFocused)
    {
        const float cardW = 262f;
        const float cardH = 390f;
        var captured = item;

        var card = new NuvioFocusableCard(
            width: cardW, height: cardH,
            normalBackground: NuvioThemeTokens.Surface,
            focusedBackground: NuvioThemeTokens.Surface,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.08f, borderless: true, enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var poster = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(cardW, cardH),
            FittingMode = FittingModeType.ScaleToFill
        };
        NuvioUiComponents.ApplyRoundedCorners(poster, NuvioUiComponents.CardCornerRadius);
        card.Add(poster);

        card.Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 250f, cardW, 140f,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.0f, Color.Transparent),
            (0.60f, NuvioThemeTokens.FromHex("#000000", 0.68f)),
            (1.0f, NuvioThemeTokens.FromHex("#000000", 0.92f))));

        if (string.IsNullOrWhiteSpace(item.Poster))
        {
            var fallbackLbl = new TextLabel
            {
                Position = new Position(16, 304),
                Size = new Size(cardW - 32f, 36),
                Text = item.Name.ToUpperInvariant(),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 22f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(fallbackLbl, "bold");
            card.Add(fallbackLbl);
        }

        var cat = item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme";
        if (!string.IsNullOrWhiteSpace(item.ReleaseInfo)) cat = $"{cat} · {item.ReleaseInfo}";
        var catLbl = new TextLabel
        {
            Position = new Position(14, cardH - 36f),
            Size = new Size(cardW - 28f, 24),
            Text = cat,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 16f,
            TextColor = new Color(1f, 1f, 1f, 0.85f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(catLbl, "semibold");
        card.Add(catLbl);

        card.FocusGained += (_, _) => onFocused();
        card.Activated += (_, _) => ItemActivated?.Invoke(captured);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(captured);
        return (card, poster);
    }

    private NuvioFocusableCard CreateDetailPosterCard(CatalogItem item)
    {
        var captured = item;
        var card = new NuvioFocusableCard(
            width: DetailCardW, height: DetailCardH,
            normalBackground: NuvioThemeTokens.FromHex("#2A2C3B"),
            focusedBackground: NuvioThemeTokens.FromHex("#2A2C3B"),
            focusRingColor: Color.Transparent,
            cornerRadius: 20f, focusedScale: 1.10f, borderless: true, enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, 20f);

        var poster = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(DetailCardW, DetailCardH),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.FromHex("#2A2C3B")
        };
        NuvioUiComponents.ApplyRoundedCorners(poster, 20f);
        card.Add(poster);
        _imageCache.LoadInto(poster, item.Poster, isBackdrop: false, desiredWidth: (int)DetailCardW, desiredHeight: (int)DetailCardH);

        var focusFooter = new View
        {
            Position = new Position(0, DetailCardH - 68f),
            Size = new Size(DetailCardW, 68f),
            BackgroundColor = Color.Transparent
        };
        focusFooter.Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, DetailCardW, 68f,
            NuvioThemeTokens.BottomRadius(20f),
            (0.0f, Color.Transparent),
            (1.0f, new Color(0f, 0f, 0f, 0.90f))));

        var metaParts = new List<string>
        {
            item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme"
        };
        if (!string.IsNullOrWhiteSpace(item.ReleaseInfo)) metaParts.Add(item.ReleaseInfo);
        if (!string.IsNullOrWhiteSpace(item.ImdbRating)) metaParts.Add($"★ {item.ImdbRating}");
        var metaLbl = new TextLabel
        {
            Position = new Position(12, 32),
            Size = new Size(DetailCardW - 24f, 26),
            Text = string.Join(" · ", metaParts),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(metaLbl, "semibold");
        focusFooter.Add(metaLbl);
        focusFooter.Hide();
        card.Add(focusFooter);

        card.FocusGained += (_, _) => focusFooter.Show();
        card.FocusLost += (_, _) => focusFooter.Hide();
        card.Activated += (_, _) => ItemActivated?.Invoke(captured);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(captured);
        return card;
    }

    private void OpenHeroCollection()
    {
        if (_entries.Count == 0) return;
        OpenEntry(_entries[Math.Clamp(_heroIndex, 0, _entries.Count - 1)]);
    }

    private void OpenEntry(CollectionEntry entry)
    {
        if (!entry.IsTmdb || entry.Items.Count > 0)
        {
            BindItems(entry.Title, entry.Overview, entry.Items, focusResults: true, backdropUrl: entry.BackdropUrl);
            return;
        }

        _detailTitle.Text = entry.Title;
        _detailSubtitle.Text = L.T("collections.loading_tmdb");
        _detailStripRow.ClearItems();
        _detailGridList.ClearEntries();
        _detailGridFirstRow.Clear();
        _detailGridList.Hide();
        _detailStripRow.Show();
        _detailBackBtn.Show();
        _inDetailView = true;
        _storeContainer.Hide();
        _detailContainer.Show();
        _detailContainer.RaiseToTop();
        FocusManager.Instance.SetCurrentFocusView(_detailBackBtn);
        TmdbCollectionSelected?.Invoke(entry.TmdbId, entry.Title);
    }

    private void CloseDetailView()
    {
        _inDetailView = false;
        _detailContainer.Hide();
        _storeContainer.Show();
        _storeContainer.RaiseToTop();
        SetHeroCollapsed(false);
        FocusManager.Instance.SetCurrentFocusView(_exploreBtn);
    }

    private void CycleHeroSlide(int delta)
    {
        if (_entries.Count == 0) return;
        _heroIndex = (_heroIndex + delta + _entries.Count) % _entries.Count;
        UpdateHeroDisplay();
    }

    private void UpdateHeroDisplay()
    {
        if (_entries.Count == 0) return;
        var entry = _entries[Math.Clamp(_heroIndex, 0, _entries.Count - 1)];
        _heroTitle.Text = entry.Title;
        _heroEyebrow.Text = entry.Eyebrow;
        _heroOverview.Text = entry.Overview;

        if (!string.IsNullOrWhiteSpace(entry.BackdropUrl))
        {
            _imageCache.LoadInto(_heroBackdrop, entry.BackdropUrl, isBackdrop: true, desiredWidth: 1920, desiredHeight: 1080);
        }
        else
        {
            _imageCache.ReleaseFrom(_heroBackdrop);
        }

        RebuildHeroDots();
    }

    private void RebuildHeroDots()
    {
        while (_heroDotsHost.ChildCount > 0)
        {
            var c = _heroDotsHost.GetChildAt(0);
            _heroDotsHost.Remove(c);
            c.Dispose();
        }

        int total = Math.Min(8, _entries.Count);
        if (total <= 1) return;

        int activeDot = _heroIndex % total;
        float dotW = 8f;
        float activeW = 24f;
        float gap = 8f;
        float pillW = (total - 1) * dotW + activeW + (total - 1) * gap + 24f;

        var pill = new View
        {
            Position = new Position((360f - pillW) / 2f, 2f),
            Size = new Size(pillW, 20f),
            BackgroundColor = new Color(0f, 0f, 0f, 0.42f),
            CornerRadius = NuvioThemeTokens.UniformRadius(10f)
        };
        _heroDotsHost.Add(pill);

        float x = 12f;
        for (int i = 0; i < total; i++)
        {
            float w = i == activeDot ? activeW : dotW;
            pill.Add(new View
            {
                Position = new Position(x, 6f),
                Size = new Size(w, 8f),
                BackgroundColor = i == activeDot ? Color.White : new Color(1f, 1f, 1f, 0.42f),
                CornerRadius = NuvioThemeTokens.UniformRadius(4f)
            });
            x += w + gap;
        }
    }
}
