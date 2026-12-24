using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Server;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV Search Screen (full-bleed 1920x1080 behind the floating "< Buscar" pill):
/// - Top: large magnifying glass + borderless input (L.T("search.placeholder"))
/// - Left column: segmented [abc | 123] pill + 6-column lowercase keyboard (white tile on focus) + ESPAÇO / ⌫ / LIMPAR
/// - Right column: thin divider + "Explore" recommendations poster grid when query is empty,
///   seamlessly switching to live search results grid when typing or submitting!
/// </summary>
public sealed class SearchView : View
{
    private const float TopOffset = 76f;
    private const int GridColumns = 5;
    private const int MaxRenderedItems = 25;
    private const float GridAreaX = 568f;
    private const float GridAreaW = 1312f;
    private const float CardW = 238f;
    private const float CardH = 342f;
    private const float CardGap = 20f;

    private static readonly string[][] AlphaKeys =
    {
        new[] { "a", "b", "c", "d", "e", "f" },
        new[] { "g", "h", "i", "j", "k", "l" },
        new[] { "m", "n", "o", "p", "q", "r" },
        new[] { "s", "t", "u", "v", "w", "x" },
        new[] { "y", "z" }
    };

    private static readonly string[][] NumericKeys =
    {
        new[] { "1", "2", "3", "4", "5", "6" },
        new[] { "7", "8", "9", "0", "-", ":" },
        new[] { ".", ",", "?", "!", "'", "&" },
        new[] { "(", ")", "/", "+", "#", "@" },
        new[] { "á", "é", "í", "ó", "ú", "ç" }
    };

    private readonly PosterImageCache _imageCache;
    private readonly TextField _textField;
    private readonly NuvioFocusableCard _abcTabBtn;
    private readonly TextLabel _abcTabLbl;
    private readonly NuvioFocusableCard _numTabBtn;
    private readonly TextLabel _numTabLbl;
    private readonly View _keysHost;
    private readonly NuvioFocusableCard _spaceBtn;
    private readonly NuvioFocusableCard _backspaceBtn;
    private readonly NuvioFocusableCard _clearBtn;
    private readonly TextLabel _lanHintLabel;
    private readonly TextLabel _sectionHeader;
    private readonly TextLabel _emptyStateLabel;
    private readonly NuvioVerticalList _gridList;

    private readonly List<List<NuvioFocusableCard>> _keyRows = new();
    private readonly List<List<NuvioFocusableCard>> _gridRows = new();
    private readonly List<CatalogItem> _recommendations = new();

    private global::Tizen.NUI.Timer? _debounceTimer;
    private string _query = string.Empty;
    private bool _numericMode;
    private bool _showingResults;
    private View? _topNavReturnTarget;

    public event Action<string>? SearchRequested;
    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;

    public SearchView(PosterImageCache imageCache, LanServerStateSnapshot initialLanState)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        NuvioUiComponents.ApplyAppPageBackground(this);
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // 1. Top Search Header (magnifying glass + large bold Nuvio TV placeholder)
        var searchIcon = NuvioUiComponents.CreateMonochromeIcon(
            "ic_nav_search.svg",
            x: 78f,
            y: TopOffset + 16f,
            size: 56f,
            tint: new Color(1f, 1f, 1f, 0.90f));
        Add(searchIcon);

        var boldFieldStyle = new PropertyMap();
        boldFieldStyle.Add("weight", new PropertyValue("bold"));
        _textField = new TextField
        {
            Position = new Position(154, TopOffset + 10f),
            Size = new Size(1680, 72),
            PlaceholderText = L.T("search.placeholder"),
            PlaceholderTextColor = new Color(1f, 1f, 1f, 0.72f),
            TextColor = Color.White,
            PrimaryCursorColor = Color.White,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            FontStyle = boldFieldStyle,
            PixelSize = 50f,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = true,
            FocusableInTouch = true
        };
        _textField.TextChanged += (_, e) =>
        {
            var next = e.TextField?.Text ?? string.Empty;
            if (!string.Equals(_query, next, StringComparison.Ordinal))
            {
                _query = next;
                OnQueryChangedDebounced();
            }
        };
        _textField.KeyEvent += OnTextFieldKeyEvent;
        Add(_textField);

        // 2. Left Column: Segmented [abc | 123] Pill
        var modeContainer = new View
        {
            Position = new Position(78, TopOffset + 114f),
            Size = new Size(412, 50),
            BackgroundColor = new Color(1f, 1f, 1f, 0.06f),
            CornerRadius = NuvioThemeTokens.UniformRadius(25f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1.2f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.16f)
        };
        Add(modeContainer);

        _abcTabBtn = CreateModePill(4f, 4f, 200f, 42f, "abc", out _abcTabLbl);
        _abcTabBtn.Activated += (_, _) => SetKeyboardMode(numeric: false);
        modeContainer.Add(_abcTabBtn);

        _numTabBtn = CreateModePill(208f, 4f, 200f, 42f, "123", out _numTabLbl);
        _numTabBtn.Activated += (_, _) => SetKeyboardMode(numeric: true);
        modeContainer.Add(_numTabBtn);

        // 3. Left Column: 6-Column Nuvio TV Keyboard Host
        _keysHost = new View
        {
            Position = new Position(74, TopOffset + 184f),
            Size = new Size(424, 344),
            BackgroundColor = Color.Transparent
        };
        Add(_keysHost);

        // 4. Bottom Action Row under Keyboard: ESPAÇO | ⌫ | LIMPAR
        _spaceBtn = CreateKeyActionButton(74f, TopOffset + 542f, 148f, 50f, "ESPAÇO");
        _spaceBtn.Activated += (_, _) => AppendKey(" ");
        Add(_spaceBtn);

        _backspaceBtn = CreateKeyActionButton(236f, TopOffset + 542f, 88f, 50f, "⌫");
        _backspaceBtn.Activated += (_, _) => BackspaceKey();
        Add(_backspaceBtn);

        _clearBtn = CreateKeyActionButton(338f, TopOffset + 542f, 152f, 50f, "LIMPAR");
        _clearBtn.Activated += (_, _) => ClearSearch();
        Add(_clearBtn);

        // Subtle LAN hint below keyboard (shows PIN only when temporary LAN server is active)
        _lanHintLabel = new TextLabel
        {
            Position = new Position(78, TopOffset + 620f),
            Size = new Size(420, 48),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15f,
            TextColor = new Color(1f, 1f, 1f, 0.36f),
            MultiLine = true
        };
        Add(_lanHintLabel);
        UpdateLanState(initialLanState);

        // 5. Right Column: Thin Divider + "Explore" / Results Header + Multi-Row Poster Grid
        Add(new View
        {
            Position = new Position(GridAreaX, TopOffset + 110f),
            Size = new Size(1284, 1.5f),
            BackgroundColor = new Color(1f, 1f, 1f, 0.18f)
        });

        _sectionHeader = new TextLabel
        {
            Position = new Position(GridAreaX, TopOffset + 128f),
            Size = new Size(1280, 40),
            Text = "Explore",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 27f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_sectionHeader, "bold");
        Add(_sectionHeader);

        _emptyStateLabel = new TextLabel
        {
            Position = new Position(GridAreaX, TopOffset + 190f),
            Size = new Size(1240, 48),
            Text = L.T("search.loading_recs"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = new Color(1f, 1f, 1f, 0.62f)
        };
        Add(_emptyStateLabel);

        _gridList = new NuvioVerticalList(GridAreaW, 818f, gap: 24f)
        {
            Position = new Position(GridAreaX - 18f, TopOffset + 178f)
        };
        Add(_gridList);

        UpdateModePillStyles();
        RebuildKeyboardKeys();
    }

    public void UpdateLanState(LanServerStateSnapshot state)
    {
        _lanHintLabel.Text = state.IsRunning
            ? L.F("search.lan_hint_active", state.BaseUrl, state.FormattedPin)
            : L.T("search.lan_hint_off");
    }

    public View GetPrimaryFocusView() =>
        _keyRows.Count > 0 && _keyRows[0].Count > 0 ? _keyRows[0][0] : _textField;

    public void BindTopExitView(View? topNavTarget)
    {
        _topNavReturnTarget = topNavTarget;
        WireAllDpad();
    }

    /// <summary>
    /// Feeds recommended / trending movies & series into the Nuvio TV "Explore" grid when query is empty.
    /// </summary>
    public void BindRecommendations(IReadOnlyList<CatalogItem> items)
    {
        _recommendations.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Poster)) continue;
            if (seen.Add(item.Id))
            {
                _recommendations.Add(item);
                if (_recommendations.Count >= 30) break;
            }
        }

        if (!_showingResults && string.IsNullOrWhiteSpace(_query))
        {
            ShowExploreGrid();
        }
    }

    public void SetQueryText(string query)
    {
        _query = query ?? string.Empty;
        try
        {
            if (!string.Equals(_textField.Text, _query, StringComparison.Ordinal))
            {
                _textField.Text = _query;
            }
        }
        catch { /* ignore */ }
    }

    public void SetSearching(string query)
    {
        SetQueryText(query);
        _showingResults = true;
        _sectionHeader.Text = L.F("search.searching", query);
    }

    public void BindResults(string query, IReadOnlyList<CatalogItem> movies, IReadOnlyList<CatalogItem> series)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            ShowExploreGrid();
            return;
        }

        _showingResults = true;
        var merged = new List<CatalogItem>(movies.Count + series.Count);
        int max = Math.Max(movies.Count, series.Count);
        for (int i = 0; i < max; i++)
        {
            if (i < movies.Count) merged.Add(movies[i]);
            if (i < series.Count) merged.Add(series[i]);
        }

        if (merged.Count == 0)
        {
            _sectionHeader.Text = $"Resultados para \"{query}\"";
            _gridList.ClearEntries();
            _gridRows.Clear();
            _emptyStateLabel.Text = L.F("search.no_results", query);
            _emptyStateLabel.Show();
            WireAllDpad();
            return;
        }

        _sectionHeader.Text = $"Resultados para \"{query}\" ({movies.Count} filmes · {series.Count} séries)";
        PopulatePosterGrid(merged, showCategoryCaption: true);
    }

    private void ShowExploreGrid()
    {
        _showingResults = false;
        _sectionHeader.Text = "Explore";
        if (_recommendations.Count == 0)
        {
            _gridList.ClearEntries();
            _gridRows.Clear();
            _emptyStateLabel.Text = L.T("search.empty_hint");
            _emptyStateLabel.Show();
            WireAllDpad();
            return;
        }

        PopulatePosterGrid(_recommendations, showCategoryCaption: true);
    }

    private void PopulatePosterGrid(IReadOnlyList<CatalogItem> items, bool showCategoryCaption)
    {
        _emptyStateLabel.Hide();
        _gridList.ClearEntries();
        _gridRows.Clear();

        const float rowH = CardH + 26f;
        int limit = Math.Min(items.Count, MaxRenderedItems);
        for (int start = 0; start < limit; start += GridColumns)
        {
            var rowContainer = new View
            {
                Size = new Size(GridAreaW, rowH),
                BackgroundColor = Color.Transparent
            };

            var rowCards = new List<NuvioFocusableCard>();
            int count = Math.Min(GridColumns, limit - start);
            for (int c = 0; c < count; c++)
            {
                var item = items[start + c];
                var card = CreateExplorePosterCard(item, showCategoryCaption);
                card.Position = new Position(18f + c * (CardW + CardGap), 14f);
                rowContainer.Add(card);
                rowCards.Add(card);
            }

            _gridRows.Add(rowCards);
            _gridList.AddEntry(rowContainer, rowH, rowCards.Cast<View>().ToArray());
        }

        WireAllDpad();
    }

    private NuvioFocusableCard CreateExplorePosterCard(CatalogItem item, bool showCaption)
    {
        var card = new NuvioFocusableCard(
            width: CardW,
            height: CardH,
            normalBackground: NuvioThemeTokens.Surface,
            focusedBackground: NuvioThemeTokens.Surface,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.07f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var poster = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(CardW, CardH),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.Secondary
        };
        NuvioUiComponents.ApplyRoundedCorners(poster, NuvioUiComponents.CardCornerRadius);
        card.Add(poster);
        _imageCache.LoadInto(poster, item.Poster, isBackdrop: false);

        if (showCaption)
        {
            var scrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, CardH - 104f, CardW, 104f,
                (0.0f, Color.Transparent),
                (1.0f, new Color(0f, 0f, 0f, 0.84f)));
            NuvioUiComponents.ApplyBottomRoundedCorners(scrim, NuvioUiComponents.CardCornerRadius);
            card.Add(scrim);

            var titleLbl = new TextLabel
            {
                Position = new Position(14, CardH - 46f),
                Size = new Size(CardW - 28f, 32f),
                Text = item.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
            card.Add(titleLbl);
        }

        card.Activated += (_, _) => ItemActivated?.Invoke(item);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(item);
        return card;
    }

    private void SetKeyboardMode(bool numeric)
    {
        if (_numericMode == numeric) return;
        _numericMode = numeric;
        UpdateModePillStyles();
        RebuildKeyboardKeys();
        if (_keyRows.Count > 0 && _keyRows[0].Count > 0)
        {
            FocusManager.Instance.SetCurrentFocusView(_keyRows[0][0]);
        }
    }

    private void UpdateModePillStyles()
    {
        var activeBg = new Color(1f, 1f, 1f, 0.22f);
        var inactiveBg = Color.Transparent;
        _abcTabBtn.SetNormalBackground(_numericMode ? inactiveBg : activeBg);
        _numTabBtn.SetNormalBackground(_numericMode ? activeBg : inactiveBg);
    }

    private void RebuildKeyboardKeys()
    {
        foreach (var row in _keyRows)
        {
            foreach (var btn in row)
            {
                _keysHost.Remove(btn);
                btn.Dispose();
            }
        }
        _keyRows.Clear();

        var layout = _numericMode ? NumericKeys : AlphaKeys;
        const float keyW = 64f;
        const float keyH = 62f;
        const float gapX = 6f;
        const float gapY = 6f;

        for (int r = 0; r < layout.Length; r++)
        {
            var rowList = new List<NuvioFocusableCard>();
            for (int c = 0; c < layout[r].Length; c++)
            {
                string ch = layout[r][c];
                var btn = new NuvioFocusableCard(
                    width: keyW,
                    height: keyH,
                    normalBackground: Color.Transparent,
                    focusedBackground: Color.White,
                    focusRingColor: Color.Transparent,
                    cornerRadius: 15f,
                    focusedScale: 1.08f,
                    borderless: true)
                {
                    Position = new Position(c * (keyW + gapX), r * (keyH + gapY))
                };

                var lbl = new TextLabel
                {
                    Size = new Size(keyW, keyH),
                    Text = ch,
                    FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                    PixelSize = 30f,
                    TextColor = new Color(1f, 1f, 1f, 0.90f),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                NuvioUiComponents.ApplyFontWeight(lbl, "medium");
                btn.Add(lbl);

                btn.FocusGained += (_, _) =>
                {
                    lbl.TextColor = Color.Black;
                    NuvioUiComponents.ApplyFontWeight(lbl, "bold");
                };
                btn.FocusLost += (_, _) =>
                {
                    lbl.TextColor = new Color(1f, 1f, 1f, 0.90f);
                    NuvioUiComponents.ApplyFontWeight(lbl, "medium");
                };
                btn.Activated += (_, _) => AppendKey(ch);

                _keysHost.Add(btn);
                rowList.Add(btn);
            }
            _keyRows.Add(rowList);
        }

        WireAllDpad();
    }

    private void WireAllDpad()
    {
        View? firstGridCard = _gridRows.Count > 0 && _gridRows[0].Count > 0 ? _gridRows[0][0] : null;
        View? firstKey = _keyRows.Count > 0 && _keyRows[0].Count > 0 ? _keyRows[0][0] : _spaceBtn;

        // Top TextField
        _textField.UpFocusableView = _topNavReturnTarget;
        _textField.DownFocusableView = _abcTabBtn;
        _textField.RightFocusableView = firstGridCard;

        // Mode tabs [abc | 123]
        _abcTabBtn.UpFocusableView = _textField;
        _abcTabBtn.DownFocusableView = firstKey;
        _abcTabBtn.LeftFocusableView = _abcTabBtn;
        _abcTabBtn.RightFocusableView = _numTabBtn;

        _numTabBtn.UpFocusableView = _textField;
        _numTabBtn.DownFocusableView = _keyRows.Count > 0 && _keyRows[0].Count > 3 ? _keyRows[0][3] : firstKey;
        _numTabBtn.LeftFocusableView = _abcTabBtn;
        _numTabBtn.RightFocusableView = firstGridCard;

        // Keyboard grid
        for (int r = 0; r < _keyRows.Count; r++)
        {
            var row = _keyRows[r];
            for (int c = 0; c < row.Count; c++)
            {
                var keyBtn = row[c];
                keyBtn.LeftFocusableView = c > 0 ? row[c - 1] : keyBtn;
                keyBtn.RightFocusableView = c + 1 < row.Count ? row[c + 1] : firstGridCard;

                if (r == 0)
                {
                    keyBtn.UpFocusableView = c < 3 ? _abcTabBtn : _numTabBtn;
                }
                else
                {
                    var prev = _keyRows[r - 1];
                    keyBtn.UpFocusableView = prev[Math.Min(c, prev.Count - 1)];
                }

                if (r + 1 < _keyRows.Count)
                {
                    var next = _keyRows[r + 1];
                    keyBtn.DownFocusableView = c < next.Count
                        ? next[c]
                        : (c <= 1 ? _spaceBtn : c <= 3 ? _backspaceBtn : _clearBtn);
                }
                else
                {
                    keyBtn.DownFocusableView = c <= 1 ? _spaceBtn : c <= 3 ? _backspaceBtn : _clearBtn;
                }
            }
        }

        // Bottom actions (ESPAÇO | ⌫ | LIMPAR)
        View lastKeyLeft = _keyRows.Count > 0 ? _keyRows[^1][0] : _abcTabBtn;
        View lastKeyMid = _keyRows.Count > 1 && _keyRows[^2].Count > 2 ? _keyRows[^2][2] : lastKeyLeft;
        View lastKeyRight = _keyRows.Count > 1 && _keyRows[^2].Count > 4 ? _keyRows[^2][4] : lastKeyMid;

        _spaceBtn.LeftFocusableView = _spaceBtn;
        _spaceBtn.RightFocusableView = _backspaceBtn;
        _spaceBtn.UpFocusableView = lastKeyLeft;
        _spaceBtn.DownFocusableView = _spaceBtn;

        _backspaceBtn.LeftFocusableView = _spaceBtn;
        _backspaceBtn.RightFocusableView = _clearBtn;
        _backspaceBtn.UpFocusableView = _keyRows.Count > 0 && _keyRows[^1].Count > 2 ? _keyRows[^1][2] : lastKeyMid;
        _backspaceBtn.DownFocusableView = _backspaceBtn;

        _clearBtn.LeftFocusableView = _backspaceBtn;
        _clearBtn.RightFocusableView = firstGridCard;
        _clearBtn.UpFocusableView = _keyRows.Count > 0 && _keyRows[^1].Count > 4 ? _keyRows[^1][4] : lastKeyRight;
        _clearBtn.DownFocusableView = _clearBtn;

        // Right Poster Grid
        View rightMostKey = _keyRows.Count > 0 ? _keyRows[0][^1] : _numTabBtn;
        for (int r = 0; r < _gridRows.Count; r++)
        {
            var row = _gridRows[r];
            for (int c = 0; c < row.Count; c++)
            {
                var card = row[c];
                card.LeftFocusableView = c > 0 ? row[c - 1] : rightMostKey;
                card.RightFocusableView = c + 1 < row.Count ? row[c + 1] : card;
                card.UpFocusableView = r > 0
                    ? _gridRows[r - 1][Math.Min(c, _gridRows[r - 1].Count - 1)]
                    : _topNavReturnTarget;
                card.DownFocusableView = r + 1 < _gridRows.Count
                    ? _gridRows[r + 1][Math.Min(c, _gridRows[r + 1].Count - 1)]
                    : card;
            }
        }
    }

    private void AppendKey(string ch)
    {
        SetQueryText(_query + ch);
        OnQueryChangedDebounced();
    }

    private void BackspaceKey()
    {
        if (_query.Length == 0) return;
        SetQueryText(_query[..^1]);
        OnQueryChangedDebounced();
    }

    private void ClearSearch()
    {
        StopDebounce();
        SetQueryText(string.Empty);
        ShowExploreGrid();
    }

    private void OnQueryChangedDebounced()
    {
        StopDebounce();
        var trimmed = _query.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            ShowExploreGrid();
            return;
        }

        if (trimmed.Length < 2) return;

        var timer = new global::Tizen.NUI.Timer(220u);
        _debounceTimer = timer;
        timer.Tick += (_, _) =>
        {
            if (ReferenceEquals(_debounceTimer, timer)) _debounceTimer = null;
            try { timer.Stop(); timer.Dispose(); } catch { }
            var current = (_textField.Text ?? _query).Trim();
            if (current.Length >= 2)
            {
                SearchRequested?.Invoke(current);
            }
            return false;
        };
        timer.Start();
    }

    private void StopDebounce()
    {
        if (_debounceTimer is null) return;
        try
        {
            _debounceTimer.Stop();
            _debounceTimer.Dispose();
        }
        catch { }
        _debounceTimer = null;
    }

    private bool OnTextFieldKeyEvent(object source, KeyEventArgs e)
    {
        if (e.Key.State != Key.StateType.Up) return false;
        if (e.Key.KeyPressedName is "Return" or "KP_Enter" or "Select" && !string.IsNullOrWhiteSpace(_textField.Text))
        {
            StopDebounce();
            SearchRequested?.Invoke(_textField.Text.Trim());
            return true;
        }
        return false;
    }

    private static NuvioFocusableCard CreateModePill(
        float x,
        float y,
        float width,
        float height,
        string text,
        out TextLabel labelOut)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.04f,
            borderless: true)
        {
            Position = new Position(x, y)
        };

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "semibold");
        btn.Add(lbl);

        btn.FocusGained += (_, _) => lbl.TextColor = Color.Black;
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;

        labelOut = lbl;
        return btn;
    }

    private static NuvioFocusableCard CreateKeyActionButton(float x, float y, float width, float height, string text)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 16f,
            focusedScale: 1.06f,
            borderless: true)
        {
            Position = new Position(x, y)
        };

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.86f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "semibold");
        btn.Add(lbl);

        btn.FocusGained += (_, _) => lbl.TextColor = Color.Black;
        btn.FocusLost += (_, _) => lbl.TextColor = new Color(1f, 1f, 1f, 0.86f);
        return btn;
    }
}
