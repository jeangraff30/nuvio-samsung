using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Nuvio TV Post-Play Movie End Screen:
/// - Full-bleed widescreen hero artwork with soft Nuvio TV cinema bottom-up & left vignette
/// - Minimalist uppercase eyebrow ("A SEGUIR"), bold title, compact metadata + concise 2-line overview
/// - Pure white Nuvio TV primary pill [▶ Assistir agora] + frosted glass [Detalhes] + circular [×]
/// - Bottom 16:9 landscape cards rail ("Relacionados") with depth shadows & strict 4-way focus trapping
/// </summary>
public sealed class PlayerPostPlayRecsOverlay : View
{
    private readonly PosterImageCache _imageCache;
    private readonly ImageView _backdrop;
    private readonly TextLabel _titleLabel;
    private readonly TextLabel _metaLabel;
    private readonly TextLabel _overviewLabel;
    private readonly NuvioFocusableCard _playBtn;
    private readonly NuvioFocusableCard _detailBtn;
    private readonly NuvioFocusableCard _closeBtn;
    private readonly NuvioScrollRow _recsRow;

    private CatalogItem? _focusedItem;
    private string _lastBgUrl = string.Empty;

    public event Action<CatalogItem>? PlayRecommendationRequested;
    public event Action<CatalogItem>? OpenDetailRequested;
    public event Action? CloseRequested;

    public PlayerPostPlayRecsOverlay(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Black;

        _backdrop = new ImageView
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            FittingMode = FittingModeType.ScaleToFill
        };
        Add(_backdrop);

        // Soft Nuvio TV left editorial scrim
        Add(PlayerVisualHelper.CreateHorizontalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, new Color(0f, 0f, 0f, 0.84f)),
            (0.45f, new Color(0f, 0f, 0f, 0.42f)),
            (1.0f, new Color(0f, 0f, 0f, 0.14f))));

        // Deep Nuvio TV bottom-up vignette for the 16:9 related rail
        Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 440f, NuvioThemeTokens.ViewportWidth, 640f,
            (0.0f, Color.Transparent),
            (0.42f, new Color(0f, 0f, 0f, 0.68f)),
            (1.0f, new Color(0f, 0f, 0f, 0.96f))));

        var eyebrow = new TextLabel
        {
            Position = new Position(84, 290),
            Size = new Size(640, 30),
            Text = L.T("player.up_next"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.66f)
        };
        NuvioUiComponents.ApplyFontWeight(eyebrow, "bold");
        Add(eyebrow);

        _titleLabel = new TextLabel
        {
            Position = new Position(84, 326),
            Size = new Size(1040, 74),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 54f,
            TextColor = Color.White,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_titleLabel, "bold");
        Add(_titleLabel);

        _metaLabel = new TextLabel
        {
            Position = new Position(84, 408),
            Size = new Size(920, 32),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.80f)
        };
        Add(_metaLabel);

        _overviewLabel = new TextLabel
        {
            Position = new Position(84, 450),
            Size = new Size(840, 86),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            MultiLine = true,
            Ellipsis = true
        };
        Add(_overviewLabel);

        // Nuvio TV action pills row
        _playBtn = NuvioUiComponents.CreatePrimaryPillButton(
            84f, 560f, 276f, 58f,
            text: L.T("common.watch_now"),
            leadingIconFile: "ic_nuvio_play.svg",
            out _,
            out _);
        _playBtn.Activated += (_, _) =>
        {
            if (_focusedItem is not null)
            {
                Hide();
                PlayRecommendationRequested?.Invoke(_focusedItem);
            }
        };
        Add(_playBtn);

        _detailBtn = CreateNuvioGlassPill(380f, 560f, 200f, 58f, "Detalhes", () =>
        {
            if (_focusedItem is not null)
            {
                Hide();
                OpenDetailRequested?.Invoke(_focusedItem);
            }
        });
        Add(_detailBtn);

        _closeBtn = NuvioUiComponents.CreateCircularIconButton(
            600f, 560f,
            iconFile: "ic_player_close.svg",
            out _,
            diameter: 58f,
            iconSize: 24f);
        _closeBtn.Activated += (_, _) =>
        {
            Hide();
            CloseRequested?.Invoke();
        };
        Add(_closeBtn);

        // Strict horizontal + top focus trap on action row
        _playBtn.UpFocusableView = _playBtn;
        _playBtn.LeftFocusableView = _playBtn;
        _playBtn.RightFocusableView = _detailBtn;

        _detailBtn.UpFocusableView = _detailBtn;
        _detailBtn.LeftFocusableView = _playBtn;
        _detailBtn.RightFocusableView = _closeBtn;

        _closeBtn.UpFocusableView = _closeBtn;
        _closeBtn.LeftFocusableView = _detailBtn;
        _closeBtn.RightFocusableView = _closeBtn;

        var railHeader = new TextLabel
        {
            Position = new Position(84, 676),
            Size = new Size(700, 34),
            Text = "Relacionados",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = new Color(1f, 1f, 1f, 0.92f)
        };
        NuvioUiComponents.ApplyFontWeight(railHeader, "semibold");
        Add(railHeader);

        // Nuvio TV 16:9 widescreen landscape cards rail
        _recsRow = new NuvioScrollRow(NuvioThemeTokens.ViewportWidth, 276f, itemWidth: 360f, gap: 28f, paddingLeft: 84f)
        {
            Position = new Position(0, 722)
        };
        Add(_recsRow);

        Hide();
    }

    public void Open(IReadOnlyList<CatalogItem> recs)
    {
        _recsRow.ClearItems();
        _lastBgUrl = string.Empty;
        _imageCache.ReleaseFrom(_backdrop);

        var items = recs.Take(10).ToList();
        if (items.Count == 0) return;

        var cards = new List<NuvioFocusableCard>();
        foreach (var item in items)
        {
            var card = new NuvioFocusableCard(
                width: 360f,
                height: 202f,
                normalBackground: NuvioThemeTokens.Surface,
                focusedBackground: NuvioThemeTokens.Surface,
                focusRingColor: Color.Transparent,
                cornerRadius: NuvioUiComponents.CardCornerRadius,
                focusedScale: 1.07f,
                borderless: true,
                enableDepthShadow: true);
            NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

            var img = new ImageView
            {
                Size = new Size(360, 202),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(img, NuvioUiComponents.CardCornerRadius);
            card.Add(img);

            var cardArt = !string.IsNullOrWhiteSpace(item.Background) ? item.Background : item.Poster;
            if (!string.IsNullOrWhiteSpace(cardArt))
            {
                _imageCache.LoadInto(img, cardArt, isBackdrop: true, desiredWidth: 360, desiredHeight: 202);
            }

            // Bottom gradient scrim + title inside the 16:9 Nuvio TV card
            var scrim = PlayerVisualHelper.CreateVerticalGradient(
                0f, 102f, 360f, 100f,
                (0.0f, Color.Transparent),
                (0.55f, new Color(0f, 0f, 0f, 0.58f)),
                (1.0f, new Color(0f, 0f, 0f, 0.90f)));
            card.Add(scrim);

            var titleLbl = new TextLabel
            {
                Position = new Position(16, 148),
                Size = new Size(328, 28),
                Text = item.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 20f,
                TextColor = Color.White,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "semibold");
            card.Add(titleLbl);

            var subText = !string.IsNullOrWhiteSpace(item.ReleaseInfo)
                ? (item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? $"Série · {item.ReleaseInfo}" : $"Filme · {item.ReleaseInfo}")
                : (item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme");
            card.Add(new TextLabel
            {
                Position = new Position(16, 175),
                Size = new Size(328, 22),
                Text = subText,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 15f,
                TextColor = new Color(1f, 1f, 1f, 0.72f),
                Ellipsis = true
            });

            var captured = item;
            card.FocusGained += (_, _) => HighlightItem(captured, animate: true);
            card.Activated += (_, _) =>
            {
                Hide();
                PlayRecommendationRequested?.Invoke(captured);
            };
            cards.Add(card);
            _recsRow.AddItem(card);
        }

        _playBtn.DownFocusableView = _recsRow.FirstItem;
        _detailBtn.DownFocusableView = _recsRow.FirstItem;
        _closeBtn.DownFocusableView = _recsRow.FirstItem;
        _recsRow.BindVerticalNeighbors(_playBtn, null);

        // Strict focus trap on bottom rail so focus never escapes behind the overlay
        if (cards.Count > 0)
        {
            cards[0].LeftFocusableView = cards[0];
            cards[^1].RightFocusableView = cards[^1];
            foreach (var c in cards)
            {
                c.DownFocusableView = c;
            }
        }

        HighlightItem(items[0], animate: false);
        UiAnimationHelper.FadeIn(this, 260);
        FocusManager.Instance.SetCurrentFocusView(_playBtn);
    }

    private void HighlightItem(CatalogItem item, bool animate)
    {
        _focusedItem = item;
        _titleLabel.Text = item.Name;

        var parts = new List<string> { item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Série" : "Filme" };
        if (!string.IsNullOrWhiteSpace(item.ReleaseInfo)) parts.Add(item.ReleaseInfo!);
        if (!string.IsNullOrWhiteSpace(item.ImdbRating)) parts.Add($"★ {item.ImdbRating}");
        _metaLabel.Text = string.Join("  ·  ", parts);
        _overviewLabel.Text = !string.IsNullOrWhiteSpace(item.Description)
            ? item.Description!
            : "Selecione Assistir agora para iniciar este título.";

        var bg = !string.IsNullOrWhiteSpace(item.Background) ? item.Background : item.Poster;
        if (!string.IsNullOrWhiteSpace(bg) && !string.Equals(bg, _lastBgUrl, StringComparison.OrdinalIgnoreCase))
        {
            _lastBgUrl = bg!;
            _imageCache.LoadInto(_backdrop, bg, isBackdrop: true, desiredWidth: 1280, desiredHeight: 720, clearBeforeLoad: !animate, fadeInOnLoad: true);
        }
    }

    private static NuvioFocusableCard CreateNuvioGlassPill(float x, float y, float w, float h, string text, Action onClick)
    {
        var btn = new NuvioFocusableCard(w, h, new Color(1f, 1f, 1f, 0.16f), Color.White, Color.Transparent, h / 2f, 1.05f, borderless: true, enableDepthShadow: true)
        {
            Position = new Position(x, y)
        };
        var lbl = new TextLabel
        {
            Size = new Size(w, h),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        btn.Add(lbl);
        btn.FocusGained += (_, _) => lbl.TextColor = Color.Black;
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;
        btn.Activated += (_, _) => onClick();
        return btn;
    }
}
