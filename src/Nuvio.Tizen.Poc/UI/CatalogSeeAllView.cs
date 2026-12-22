using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV-style "Ver Todos" full catalog grid view using the exact same poster cards as HomeCatalogView
/// (vertical 262x390 in 6 columns, or landscape 384x216 in 4 columns for horizontal AIOMetadata catalogs),
/// with lazy row image hydration and explicit "Carregar mais" pagination.
/// </summary>
public sealed class CatalogSeeAllView : View
{
    private const float PaddingLeft = 68f;
    private readonly PosterImageCache _imageCache;
    private readonly TextLabel _titleLabel;
    private readonly TextLabel _countLabel;
    private readonly NuvioVerticalList _gridList;

    private sealed record SeeAllCardRef(
        int RowIdx,
        ImageView PosterImg,
        ImageView LogoImg,
        TextLabel FallbackTitleLbl,
        TextLabel CategoryLbl,
        int ImgW,
        int ImgH,
        int LogoW,
        int LogoH);

    private readonly List<List<NuvioFocusableCard>> _gridCards = new();
    private readonly List<List<(ImageView Img, string? Url, bool IsBackdrop, int W, int H)>> _rowImageTargets = new();
    private readonly Dictionary<string, List<SeeAllCardRef>> _cardRefsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _hydratedRows = new();

    private CatalogRowData? _currentRow;
    private NuvioFocusableCard? _loadMoreBtn;
    private int _lastFocusedRow = -1;
    private int _lastFocusedCol = -1;
    private bool _loadingMore;

#pragma warning disable CS0067
    public event Action? BackRequested;
#pragma warning restore CS0067
    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;
    public event Action<CatalogRowData>? LoadMoreRequested;

    public CatalogSeeAllView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.FromHex("#2C2E33");
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        _titleLabel = new TextLabel
        {
            Position = new Position(PaddingLeft, 40f),
            Size = new Size(1420f, 54f),
            Text = "Catálogo",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 40f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_titleLabel, "bold");
        Add(_titleLabel);

        _countLabel = new TextLabel
        {
            Position = new Position(NuvioThemeTokens.ViewportWidth - 340f, 48f),
            Size = new Size(272f, 40f),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.56f),
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_countLabel, "medium");
        Add(_countLabel);

        _gridList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 122f, gap: 18f)
        {
            Position = new Position(0, 118f)
        };
        Add(_gridList);
    }

    public void BindCatalog(CatalogRowData row)
    {
        _currentRow = row;
        _loadingMore = false;
        _lastFocusedRow = 0;
        _lastFocusedCol = 0;
        UpdateHeader(row);
        RebuildGrid(focusFirst: true, preserveScroll: false);
    }

    public void RefreshCatalog(CatalogRowData updatedRow)
    {
        _currentRow = updatedRow;
        _loadingMore = false;
        UpdateHeader(updatedRow);
        RebuildGrid(focusFirst: false, preserveScroll: true);
    }

    public View GetPrimaryFocusView() =>
        _gridCards.Count > 0 && _gridCards[0].Count > 0 ? _gridCards[0][0] : _gridList;

    public View GetResumeFocusView()
    {
        if (_lastFocusedRow >= 0 && _lastFocusedRow < _gridCards.Count)
        {
            var row = _gridCards[_lastFocusedRow];
            if (row.Count > 0)
            {
                int col = Math.Clamp(Math.Max(0, _lastFocusedCol), 0, row.Count - 1);
                if (row[col].GetParent() is not null) return row[col];
            }
        }
        return GetPrimaryFocusView();
    }

    private void UpdateHeader(CatalogRowData row)
    {
        _titleLabel.Text = row.Title;
        _countLabel.Text = row.Items.Count == 1 ? "1 título" : $"{row.Items.Count} títulos";
    }

    private void RebuildGrid(bool focusFirst, bool preserveScroll)
    {
        foreach (var targets in _rowImageTargets)
        {
            foreach (var (img, _, _, _, _) in targets)
            {
                _imageCache.ReleaseFrom(img);
            }
        }

        _gridList.ClearEntries();
        _gridCards.Clear();
        _rowImageTargets.Clear();
        _cardRefsById.Clear();
        _hydratedRows.Clear();
        _loadMoreBtn = null;

        if (_currentRow is null) return;
        var items = _currentRow.Items;
        if (items.Count == 0)
        {
            return;
        }

        const bool isLandscape = false;
        int columns = 6;
        float cardW = isLandscape ? 384f : 262f;
        float cardH = isLandscape ? 216f : 390f;
        float gapX = isLandscape ? 44f : 38f;
        float padTop = 26f;
        float rowHeight = cardH + padTop + 34f;
        int imgW = (int)cardW;
        int imgH = (int)cardH;
        int logoW = isLandscape ? 260 : 218;
        int logoH = isLandscape ? 58 : 62;

        for (int start = 0; start < items.Count; start += columns)
        {
            int rowIdx = _gridCards.Count;
            var chunk = items.Skip(start).Take(columns).ToList();
            var rowContainer = new View
            {
                Position = new Position(0, 0),
                Size = new Size(NuvioThemeTokens.ViewportWidth, rowHeight),
                BackgroundColor = Color.Transparent
            };

            var rowCards = new List<NuvioFocusableCard>(chunk.Count);
            var rowTargets = new List<(ImageView, string?, bool, int, int)>(chunk.Count * 2);

            for (int c = 0; c < chunk.Count; c++)
            {
                var item = chunk[c];
                int colIdx = c;
                var (card, img, logoImg) = CreateHomeStylePosterCard(item, rowIdx, isLandscape, cardW, cardH, logoW, logoH);
                card.Position = new Position(PaddingLeft + c * (cardW + gapX), padTop);

                card.FocusGained += (_, _) =>
                {
                    _lastFocusedRow = rowIdx;
                    _lastFocusedCol = colIdx;
                    HydrateAroundRow(rowIdx);
                };

                rowContainer.Add(card);
                rowCards.Add(card);

                var artUrl = item.IsLandscapePoster ? null : item.Poster;
                rowTargets.Add((img, artUrl, isLandscape, imgW, imgH));
                var logoUrl = item.HasCleanTextlessPoster && !string.IsNullOrWhiteSpace(item.Logo) ? item.Logo : null;
                rowTargets.Add((logoImg, logoUrl, false, logoW, logoH));
            }

            _gridCards.Add(rowCards);
            _rowImageTargets.Add(rowTargets);
            _gridList.AddEntry(rowContainer, rowHeight, rowCards.Cast<View>().ToArray());
        }

        if (_currentRow.SupportsSkip && _currentRow.HasMore)
        {
            var loadContainer = new View
            {
                Position = new Position(0, 0),
                Size = new Size(NuvioThemeTokens.ViewportWidth, 106f),
                BackgroundColor = Color.Transparent
            };
            _loadMoreBtn = NuvioUiComponents.CreatePrimaryPillButton(
                x: (NuvioThemeTokens.ViewportWidth - 340f) / 2f,
                y: 18f,
                width: 340f,
                height: 62f,
                text: L.T("common.load_more"),
                leadingIconFile: null,
                out var loadLbl,
                out _);
            var captured = _currentRow;
            _loadMoreBtn.Activated += (_, _) =>
            {
                if (_loadingMore) return;
                _loadingMore = true;
                loadLbl.Text = L.T("common.loading");
                LoadMoreRequested?.Invoke(captured);
            };
            loadContainer.Add(_loadMoreBtn);
            _gridList.AddEntry(loadContainer, 106f, _loadMoreBtn);
        }

        for (int r = 0; r < _gridCards.Count; r++)
        {
            var row = _gridCards[r];
            for (int c = 0; c < row.Count; c++)
            {
                row[c].LeftFocusableView = c > 0 ? row[c - 1] : null;
                row[c].RightFocusableView = c + 1 < row.Count ? row[c + 1] : null;
                row[c].UpFocusableView = r > 0 ? _gridCards[r - 1][Math.Min(c, _gridCards[r - 1].Count - 1)] : row[c];
                row[c].DownFocusableView = r + 1 < _gridCards.Count
                    ? _gridCards[r + 1][Math.Min(c, _gridCards[r + 1].Count - 1)]
                    : _loadMoreBtn;
            }
        }

        if (_loadMoreBtn is not null && _gridCards.Count > 0)
        {
            _loadMoreBtn.UpFocusableView = _gridCards[^1][0];
            _loadMoreBtn.DownFocusableView = null;
        }


        int hydrateCenter = 0;
        if (preserveScroll && _lastFocusedRow >= 0 && _gridCards.Count > 0)
        {
            int r = Math.Clamp(_lastFocusedRow, 0, _gridCards.Count - 1);
            int c = Math.Clamp(Math.Max(0, _lastFocusedCol), 0, _gridCards[r].Count - 1);
            _lastFocusedRow = r;
            _lastFocusedCol = c;
            hydrateCenter = r;
            _gridList.ScrollToIndex(r, animate: false);
            if (Visibility)
            {
                FocusManager.Instance.SetCurrentFocusView(_gridCards[r][c]);
            }
        }
        else if (focusFirst)
        {
            _gridList.ScrollToIndex(0, animate: false);
            FocusManager.Instance.SetCurrentFocusView(GetPrimaryFocusView());
        }

        HydrateAroundRow(hydrateCenter);
    }

    private void HydrateAroundRow(int centerRow)
    {
        if (_rowImageTargets.Count == 0) return;
        int minRow = Math.Max(0, centerRow - 2);
        int maxRow = Math.Min(_rowImageTargets.Count - 1, centerRow + 3);

        for (int r = minRow; r <= maxRow; r++)
        {
            if (!_hydratedRows.Add(r)) continue;
            foreach (var (img, url, isBackdrop, w, h) in _rowImageTargets[r])
            {
                if (!string.IsNullOrWhiteSpace(url))
                {
                    _imageCache.LoadInto(img, url, isBackdrop: isBackdrop, desiredWidth: w, desiredHeight: h);
                }
            }
        }

        var toRelease = _hydratedRows.Where(r => r < centerRow - 4 || r > centerRow + 5).ToList();
        foreach (int r in toRelease)
        {
            _hydratedRows.Remove(r);
            foreach (var (img, _, _, _, _) in _rowImageTargets[r])
            {
                _imageCache.ReleaseFrom(img);
            }
        }
    }

    public void ApplyEnrichedItemsInPlace(IReadOnlyDictionary<string, CatalogItem> enrichedById)
    {
        if (enrichedById.Count == 0 || _cardRefsById.Count == 0) return;

        foreach (var (id, updated) in enrichedById)
        {
            if (!_cardRefsById.TryGetValue(id, out var refs)) continue;
            foreach (var r in refs)
            {
                bool rowHydrated = _hydratedRows.Contains(r.RowIdx);
                var artUrl = updated.Poster;
                if (!string.IsNullOrWhiteSpace(artUrl))
                {
                    UpdateRowTarget(r.RowIdx, r.PosterImg, artUrl, r.ImgW, r.ImgH);
                    if (rowHydrated)
                    {
                        _imageCache.LoadInto(r.PosterImg, artUrl, isBackdrop: false, desiredWidth: r.ImgW, desiredHeight: r.ImgH);
                    }
                }

                if (updated.HasCleanTextlessPoster)
                {
                    if (!string.IsNullOrWhiteSpace(updated.Logo))
                    {
                        r.FallbackTitleLbl.Hide();
                        r.LogoImg.Show();
                        r.LogoImg.RaiseToTop();
                        UpdateRowTarget(r.RowIdx, r.LogoImg, updated.Logo, r.LogoW, r.LogoH);
                        if (rowHydrated)
                        {
                            _imageCache.LoadInto(r.LogoImg, updated.Logo, isBackdrop: false, desiredWidth: r.LogoW, desiredHeight: r.LogoH);
                        }
                    }
                    else
                    {
                        UpdateRowTarget(r.RowIdx, r.LogoImg, null, r.LogoW, r.LogoH);
                        _imageCache.ReleaseFrom(r.LogoImg);
                        r.LogoImg.Hide();
                        r.FallbackTitleLbl.Text = updated.Name.ToUpperInvariant();
                        r.FallbackTitleLbl.Show();
                    }
                }
                else if (string.IsNullOrWhiteSpace(artUrl))
                {
                    UpdateRowTarget(r.RowIdx, r.LogoImg, null, r.LogoW, r.LogoH);
                    _imageCache.ReleaseFrom(r.LogoImg);
                    r.LogoImg.Hide();
                    r.FallbackTitleLbl.Text = updated.Name.ToUpperInvariant();
                    r.FallbackTitleLbl.Show();
                }
                else
                {
                    UpdateRowTarget(r.RowIdx, r.LogoImg, null, r.LogoW, r.LogoH);
                    _imageCache.ReleaseFrom(r.LogoImg);
                    r.LogoImg.Hide();
                    r.FallbackTitleLbl.Hide();
                }

                var cat = BuildCardCategory(updated);
                if (!string.IsNullOrWhiteSpace(cat))
                {
                    r.CategoryLbl.Text = cat;
                }
            }
        }
    }

    private void UpdateRowTarget(int rowIdx, ImageView targetImg, string? newUrl, int w, int h)
    {
        if (rowIdx < 0 || rowIdx >= _rowImageTargets.Count) return;
        var list = _rowImageTargets[rowIdx];
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i].Img, targetImg))
            {
                list[i] = (targetImg, newUrl, false, w, h);
                return;
            }
        }
    }

    private (NuvioFocusableCard Card, ImageView Img, ImageView LogoImg) CreateHomeStylePosterCard(
        CatalogItem item,
        int rowIdx,
        bool isLandscape,
        float cardW,
        float cardH,
        int logoW,
        int logoH)
    {
        var artUrl = item.IsLandscapePoster ? null : item.Poster;

        var card = new NuvioFocusableCard(
            width: cardW,
            height: cardH,
            normalBackground: Color.Black,
            focusedBackground: Color.Black,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.11f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var img = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(cardW, cardH),
            FittingMode = FittingModeType.ScaleToFill
        };
        NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
        card.Add(img);

        float bottomScrimY = isLandscape ? 106f : 250f;
        float bottomScrimH = isLandscape ? 110f : 140f;
        var bottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, bottomScrimY, cardW, bottomScrimH,
            NuvioThemeTokens.BottomRadius(NuvioUiComponents.CardCornerRadius),
            (0.0f, Color.Transparent),
            (0.60f, NuvioThemeTokens.FromHex("#000000", 0.74f)),
            (1.0f, Color.Black));
        card.Add(bottomScrim);

        var logoImg = new ImageView
        {
            Position = new Position(isLandscape ? 62 : 22, isLandscape ? 114 : 276),
            Size = new Size(logoW, logoH),
            FittingMode = FittingModeType.ShrinkToFit
        };
        card.Add(logoImg);

        var titleLbl = new TextLabel
        {
            Position = new Position(16, isLandscape ? 138 : 304),
            Size = new Size(cardW - 32f, 36),
            Text = item.Name.ToUpperInvariant(),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = isLandscape ? 21f : 22f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            TextShadow = new TextShadow(Color.Black, new Vector2(0f, 2f), 6f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        if (item.HasCleanTextlessPoster)
        {
            if (!string.IsNullOrWhiteSpace(item.Logo))
            {
                titleLbl.Hide();
            }
            else
            {
                logoImg.Hide();
            }
        }
        else if (string.IsNullOrWhiteSpace(artUrl))
        {
            logoImg.Hide();
        }
        else
        {
            logoImg.Hide();
            titleLbl.Hide();
        }

        var catLbl = new TextLabel
        {
            Position = new Position(16, isLandscape ? 178 : 348),
            Size = new Size(cardW - 32f, 26),
            Text = BuildCardCategory(item),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = isLandscape ? 17f : 18f,
            TextColor = NuvioUiComponents.CardSecondaryUnfocusedColor,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(catLbl, "semibold");
        card.Add(catLbl);
        card.FocusGained += (_, _) => catLbl.TextColor = Color.White;
        card.FocusLost += (_, _) => catLbl.TextColor = NuvioUiComponents.CardSecondaryUnfocusedColor;

        if (!string.IsNullOrWhiteSpace(item.Id))
        {
            if (!_cardRefsById.TryGetValue(item.Id, out var list))
            {
                list = new List<SeeAllCardRef>(1);
                _cardRefsById[item.Id] = list;
            }
            list.Add(new SeeAllCardRef(rowIdx, img, logoImg, titleLbl, catLbl, (int)cardW, (int)cardH, logoW, logoH));
        }

        card.Activated += (_, _) => ItemActivated?.Invoke(item);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(item);
        return (card, img, logoImg);
    }

    private static string BuildCardCategory(CatalogItem item)
    {
        if (item.Genres is { Count: > 0 } && !string.IsNullOrWhiteSpace(item.Genres[0]))
        {
            return item.Genres[0];
        }
        return item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme";
    }
}
