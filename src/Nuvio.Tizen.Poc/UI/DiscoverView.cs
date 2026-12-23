using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Phase 5: Discover screen with Type (Filmes/Séries), Genre pills, Sort/Year chips,
/// 6-column full-width poster grid, and "Carregar Mais" pagination via TMDB PT-BR.
/// </summary>
public sealed class DiscoverView : View
{
    private const int Columns = 6;

    private static readonly (int? Id, string Label)[] Genres =
    {
        (null, "Todos"),
        (28, "Ação"),
        (12, "Aventura"),
        (16, "Animação"),
        (35, "Comédia"),
        (80, "Crime"),
        (18, "Drama"),
        (878, "Ficção"),
        (27, "Terror"),
        (10749, "Romance"),
        (53, "Suspense"),
        (10751, "Família")
    };

    private static readonly (string SortBy, int? Year, string Label)[] SortOptions =
    {
        ("popularity.desc", null, "Populares"),
        ("vote_average.desc", null, "Melhores Avaliados"),
        ("popularity.desc", 2026, "2026"),
        ("popularity.desc", 2025, "2025"),
        ("popularity.desc", 2024, "2024")
    };

    private readonly PosterImageCache _imageCache;
    private readonly NuvioFocusableCard _movieTypeBtn;
    private readonly NuvioFocusableCard _seriesTypeBtn;
    private readonly NuvioScrollRow _genreRow;
    private readonly List<NuvioFocusableCard> _genreCards = new();
    private readonly List<NuvioFocusableCard> _sortCards = new();
    private readonly TextLabel _statusLabel;
    private readonly NuvioVerticalList _gridList;
    private readonly List<List<NuvioFocusableCard>> _gridCards = new();

    private NuvioFocusableCard? _loadMoreBtn;
    private View? _topNavReturnTarget;

    private string _selectedType = "movie";
    private int? _selectedGenreId;
    private string _selectedSort = "popularity.desc";
    private int? _selectedYear;
    private int _currentPage = 1;
    private readonly List<CatalogItem> _items = new();

    public event Action<string, int?, int?, string, int>? DiscoverRequested;
    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;

    public DiscoverView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, 1004f);
        Position = new Position(0, 0);
        NuvioUiComponents.ApplyAppPageBackground(this);

        var typeRow = new View
        {
            Position = new Position(56, 12),
            Size = new Size(340, 48),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(12, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Add(typeRow);

        _movieTypeBtn = CreatePill("Filmes", 140f, () => SelectType("movie"));
        _seriesTypeBtn = CreatePill("Séries", 140f, () => SelectType("series"));
        typeRow.Add(_movieTypeBtn);
        typeRow.Add(_seriesTypeBtn);

        _movieTypeBtn.RightFocusableView = _seriesTypeBtn;
        _seriesTypeBtn.LeftFocusableView = _movieTypeBtn;

        // Genre Scroll Row
        _genreRow = new NuvioScrollRow(1440f, 54f, itemWidth: 136f, gap: 10f, paddingLeft: 4f)
        {
            Position = new Position(390, 9)
        };
        Add(_genreRow);

        foreach (var (gid, label) in Genres)
        {
            int? capturedId = gid;
            var btn = CreatePill(label, 136f, () => SelectGenre(capturedId));
            btn.TagId = gid?.ToString() ?? "all";
            _genreCards.Add(btn);
            _genreRow.AddItem(btn);
        }

        if (_genreCards.Count > 0)
        {
            _seriesTypeBtn.RightFocusableView = _genreCards[0];
            _genreCards[0].LeftFocusableView = _seriesTypeBtn;
        }

        // Sort / Year row
        var sortRow = new View
        {
            Position = new Position(56, 70),
            Size = new Size(1800, 48),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(12, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Add(sortRow);

        for (int i = 0; i < SortOptions.Length; i++)
        {
            var opt = SortOptions[i];
            int idx = i;
            var btn = CreatePill(opt.Label, 196f, () => SelectSort(idx));
            btn.TagId = i.ToString();
            _sortCards.Add(btn);
            sortRow.Add(btn);
        }

        for (int i = 0; i < _sortCards.Count; i++)
        {
            _sortCards[i].LeftFocusableView = i > 0 ? _sortCards[i - 1] : null;
            _sortCards[i].RightFocusableView = i + 1 < _sortCards.Count ? _sortCards[i + 1] : null;
            _sortCards[i].UpFocusableView = _movieTypeBtn;
        }

        _statusLabel = new TextLabel
        {
            Position = new Position(56, 126),
            Size = new Size(1800, 30),
            Text = L.T("discover.select_filters"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = NuvioThemeTokens.AccentOcean
        };
        Add(_statusLabel);

        _gridList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, 830f, gap: 20f)
        {
            Position = new Position(0, 166)
        };
        Add(_gridList);

        UpdateFilterColors();
    }

    public View GetPrimaryFocusView() =>
        _gridCards.Count > 0 && _gridCards[0].Count > 0 ? _gridCards[0][0] : _movieTypeBtn;

    public void BindTopExitView(View? topNav)
    {
        _topNavReturnTarget = topNav;
        _movieTypeBtn.UpFocusableView = topNav;
        _seriesTypeBtn.UpFocusableView = topNav;
        foreach (var gc in _genreCards)
        {
            gc.UpFocusableView = topNav;
        }
    }

    public void EnsureInitialLoaded()
    {
        if (_items.Count == 0)
        {
            TriggerQuery(reset: true);
        }
    }

    public void SetLoading(string status) => _statusLabel.Text = status;

    public void BindResults(IReadOnlyList<CatalogItem> results, int page, bool append)
    {
        if (!append) _items.Clear();
        var existing = new HashSet<string>(_items.Select(i => i.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var item in results)
        {
            if (existing.Add(item.Id)) _items.Add(item);
        }
        _currentPage = page;

        _statusLabel.Text = _items.Count > 0
            ? $"{_items.Count} títulos encontrados (página {page})"
            : "Nenhum título encontrado para os filtros selecionados.";

        RebuildGrid(focusFirst: !append);
    }

    private void SelectType(string type)
    {
        if (_selectedType == type) return;
        _selectedType = type;
        UpdateFilterColors();
        TriggerQuery(reset: true);
    }

    private void SelectGenre(int? genreId)
    {
        _selectedGenreId = genreId;
        UpdateFilterColors();
        TriggerQuery(reset: true);
    }

    private void SelectSort(int index)
    {
        var opt = SortOptions[index];
        _selectedSort = opt.SortBy;
        _selectedYear = opt.Year;
        UpdateFilterColors(selectedSortIdx: index);
        TriggerQuery(reset: true);
    }

    private void TriggerQuery(bool reset)
    {
        int page = reset ? 1 : _currentPage + 1;
        _statusLabel.Text = L.T("discover.loading");
        DiscoverRequested?.Invoke(_selectedType, _selectedGenreId, _selectedYear, _selectedSort, page);
    }

    private void RebuildGrid(bool focusFirst)
    {
        _gridList.ClearEntries();
        _gridCards.Clear();
        _loadMoreBtn = null;

        for (int start = 0; start < _items.Count; start += Columns)
        {
            var chunk = _items.Skip(start).Take(Columns).ToList();
            var rowView = new View
            {
                Position = new Position(56, 0),
                Size = new Size(1808, 342),
                Layout = new LinearLayout
                {
                    LinearOrientation = LinearLayout.Orientation.Horizontal,
                    CellPadding = new Size2D(20, 0)
                }
            };

            var rowCards = new List<NuvioFocusableCard>();
            foreach (var item in chunk)
            {
                var card = CreateCard(item);
                rowCards.Add(card);
                rowView.Add(card);
            }
            _gridCards.Add(rowCards);
            _gridList.AddEntry(rowView, 342f, rowCards.Cast<View>().ToArray());
        }

        if (_items.Count > 0)
        {
            var loadContainer = new View { Position = new Position(56, 0), Size = new Size(400, 64) };
            _loadMoreBtn = new NuvioFocusableCard(340f, 56f, NuvioThemeTokens.AccentOceanMuted, NuvioThemeTokens.FocusBackground, NuvioThemeTokens.AccentOcean, 28f);
            _loadMoreBtn.Add(new TextLabel
            {
                Size = new Size(340, 56),
                Text = L.T("discover.load_more"),
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = NuvioThemeTokens.TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            _loadMoreBtn.Activated += (_, _) => TriggerQuery(reset: false);
            loadContainer.Add(_loadMoreBtn);
            _gridList.AddEntry(loadContainer, 64f, _loadMoreBtn);
        }

        var topTarget = _sortCards.Count > 0 ? _sortCards[0] : _movieTypeBtn;
        for (int r = 0; r < _gridCards.Count; r++)
        {
            var row = _gridCards[r];
            for (int c = 0; c < row.Count; c++)
            {
                row[c].LeftFocusableView = c > 0 ? row[c - 1] : null;
                row[c].RightFocusableView = c + 1 < row.Count ? row[c + 1] : null;
                row[c].UpFocusableView = r > 0 ? _gridCards[r - 1][Math.Min(c, _gridCards[r - 1].Count - 1)] : topTarget;
                row[c].DownFocusableView = r + 1 < _gridCards.Count
                    ? _gridCards[r + 1][Math.Min(c, _gridCards[r + 1].Count - 1)]
                    : _loadMoreBtn;
            }
        }

        if (_loadMoreBtn is not null && _gridCards.Count > 0)
        {
            _loadMoreBtn.UpFocusableView = _gridCards[^1][0];
        }

        var firstGrid = _gridCards.Count > 0 && _gridCards[0].Count > 0 ? _gridCards[0][0] : null;
        var downTarget = _sortCards.Count > 0 ? (View)_sortCards[0] : firstGrid;
        _movieTypeBtn.DownFocusableView = downTarget;
        _seriesTypeBtn.DownFocusableView = downTarget;
        foreach (var gc in _genreCards) gc.DownFocusableView = downTarget;
        foreach (var sc in _sortCards) sc.DownFocusableView = firstGrid;

        if (focusFirst && firstGrid is not null)
        {
            FocusManager.Instance.SetCurrentFocusView(firstGrid);
        }
    }

    private void UpdateFilterColors(int selectedSortIdx = 0)
    {
        _movieTypeBtn.SetNormalBackground(_selectedType == "movie" ? NuvioThemeTokens.AccentOceanMuted : NuvioThemeTokens.BackgroundCard);
        _seriesTypeBtn.SetNormalBackground(_selectedType == "series" ? NuvioThemeTokens.AccentOceanMuted : NuvioThemeTokens.BackgroundCard);

        var targetTag = _selectedGenreId?.ToString() ?? "all";
        foreach (var g in _genreCards)
        {
            g.SetNormalBackground(g.TagId == targetTag ? NuvioThemeTokens.AccentOceanMuted : NuvioThemeTokens.BackgroundCard);
        }

        for (int i = 0; i < _sortCards.Count; i++)
        {
            bool active = SortOptions[i].SortBy == _selectedSort && SortOptions[i].Year == _selectedYear;
            _sortCards[i].SetNormalBackground(active ? NuvioThemeTokens.AccentOceanMuted : NuvioThemeTokens.BackgroundCard);
        }
    }

    private NuvioFocusableCard CreateCard(CatalogItem item)
    {
        var card = new NuvioFocusableCard(284f, 336f, NuvioThemeTokens.Surface, NuvioThemeTokens.Surface, Color.Transparent, NuvioUiComponents.CardCornerRadius, 1.07f, borderless: true, enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);
        var poster = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(284, 270),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.Secondary
        };
        NuvioUiComponents.ApplyTopRoundedCorners(poster, NuvioUiComponents.CardCornerRadius);
        card.Add(poster);
        _imageCache.LoadInto(poster, item.Poster, isBackdrop: false);

        card.Add(new TextLabel
        {
            Position = new Position(10, 278),
            Size = new Size(264, 26),
            Text = item.Name,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = NuvioThemeTokens.TextPrimary,
            Ellipsis = true
        });
        card.Add(new TextLabel
        {
            Position = new Position(10, 306),
            Size = new Size(264, 20),
            Text = string.Join(" • ", new[]
            {
                item.ReleaseInfo,
                !string.IsNullOrWhiteSpace(item.ImdbRating) ? $"★ {item.ImdbRating}" : null
            }.Where(x => !string.IsNullOrWhiteSpace(x))),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15f,
            TextColor = NuvioThemeTokens.TextSecondary,
            Ellipsis = true
        });
        card.Activated += (_, _) => ItemActivated?.Invoke(item);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(item);
        return card;
    }

    private static NuvioFocusableCard CreatePill(string label, float width, Action onActivated)
    {
        var card = new NuvioFocusableCard(width, 42f, NuvioThemeTokens.BackgroundCard, NuvioThemeTokens.FocusBackground, NuvioThemeTokens.AccentOcean, 21f);
        card.Add(new TextLabel
        {
            Size = new Size(width, 42f),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = NuvioThemeTokens.TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        card.Activated += (_, _) => onActivated();
        return card;
    }
}
