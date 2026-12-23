using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV Actor / Creator Profile Page (1920x1080):
/// - Top centered circular portrait (236x236) + bold Name + 3-line biography (clickable to view full bio)
/// - Separated horizontal poster rails: "Filmes" and "Programas"
/// - Clicking any poster opens that Movie or Series in DetailView
/// </summary>
public sealed class PersonDetailView : View
{
    private readonly PosterImageCache _imageCache;
    private readonly View _avatarCircle;
    private readonly TextLabel _avatarInitials;
    private readonly ImageView _avatarPhoto;
    private readonly TextLabel _nameLabel;
    private readonly NuvioFocusableCard _bioCard;
    private readonly TextLabel _bioLabel;
    private readonly TextLabel _bioMoreBadge;
    private readonly TextLabel _statusLabel;
    private readonly NuvioVerticalList _rowsList;

    // Full biography frosted-glass modal when user clicks "MAIS"
    private readonly View _bioModalOverlay;
    private readonly View _bioModalBox;
    private readonly TextLabel _bioModalTitle;
    private readonly TextLabel _bioModalText;
    private readonly NuvioFocusableCard _bioModalCloseBtn;

    private readonly List<NuvioScrollRow> _rows = new();
    private string _fullBio = string.Empty;
    private View? _primaryFocus;
    private View? _lastFocusedCard;

    public event Action<CatalogItem>? ItemActivated;
    public event Action<CatalogItem>? ItemLongPressed;

    public bool IsBioModalOpen => _bioModalOverlay.Visibility;

    public PersonDetailView(PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.SlateBackground;
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        // Subtle Nuvio TV slate gradient backdrop
        Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#313644", 0.96f)),
            (0.55f, NuvioThemeTokens.FromHex("#2B303D", 0.99f)),
            (1.0f, NuvioThemeTokens.FromHex("#232733", 1.0f))));

        // 1. Centered Circular Portrait (matching Nuvio TV Actor screen)
        _avatarCircle = new View
        {
            Position = new Position(436, 56),
            Size = new Size(236, 236),
            BackgroundColor = NuvioThemeTokens.Surface,
            CornerRadius = NuvioThemeTokens.UniformRadius(118f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 0f
        };
        NuvioUiComponents.ApplyDepthShadow(_avatarCircle, blurRadius: 34f, opacity: 0.45f, offsetY: 14f, extents: 2f);
        Add(_avatarCircle);

        _avatarInitials = new TextLabel
        {
            Size = new Size(236, 236),
            Text = "?",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 68f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_avatarInitials, "bold");
        _avatarCircle.Add(_avatarInitials);

        _avatarPhoto = new ImageView
        {
            Size = new Size(236, 236),
            FittingMode = FittingModeType.ScaleToFill,
            CornerRadius = NuvioThemeTokens.UniformRadius(118f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        _avatarPhoto.Hide();
        _avatarCircle.Add(_avatarPhoto);

        // 2. Actor Name + Biography (altura 78px garante folga total para Inter Bold 48px sem colapsar para "...")
        _nameLabel = new TextLabel
        {
            Position = new Position(724, 82),
            Size = new Size(920, 78),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 48f,
            TextColor = Color.White,
            MultiLine = false,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_nameLabel, "bold");
        Add(_nameLabel);

        _bioCard = new NuvioFocusableCard(
            width: 840f,
            height: 112f,
            normalBackground: Color.Transparent,
            focusedBackground: new Color(1f, 1f, 1f, 0.10f),
            focusRingColor: Color.Transparent,
            cornerRadius: 16f,
            focusedScale: 1.02f,
            borderless: true)
        {
            Position = new Position(712, 168)
        };
        _bioLabel = new TextLabel
        {
            Position = new Position(12, 8),
            Size = new Size(816, 94),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = new Color(1f, 1f, 1f, 0.86f),
            MultiLine = true,
            Ellipsis = true
        };
        _bioCard.Add(_bioLabel);

        _bioMoreBadge = new TextLabel
        {
            Position = new Position(744, 78),
            Size = new Size(84, 28),
            Text = "MAIS",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_bioMoreBadge, "bold");
        _bioMoreBadge.Hide();
        _bioCard.Add(_bioMoreBadge);
        _bioCard.Activated += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_fullBio))
            {
                OpenBioModal();
            }
        };
        Add(_bioCard);

        _statusLabel = new TextLabel
        {
            Position = new Position(76, 336),
            Size = new Size(1760, 40),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = new Color(1f, 1f, 1f, 0.72f)
        };
        Add(_statusLabel);

        // 3. Scrollable Filmography Rows ("Filmes" + "Programas")
        _rowsList = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, 748f, gap: 28f)
        {
            Position = new Position(0, 326)
        };
        Add(_rowsList);

        // 4. Full Biography Modal (Nuvio TV Liquid Glass card floating over page)
        _bioModalOverlay = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = new Color(0f, 0f, 0f, 0.24f)
        };

        _bioModalBox = new View
        {
            Position = new Position(460, 260),
            Size = new Size(1000, 560),
            BackgroundColor = NuvioThemeTokens.FromHex("#2C2E36", 0.82f),
            CornerRadius = NuvioThemeTokens.UniformRadius(42f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1.4f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.22f),
            PivotPoint = Position.PivotPointCenter
        };
        UiAnimationHelper.TryApplyBackgroundBlur(_bioModalBox, 42f);
        NuvioUiComponents.ApplyDepthShadow(_bioModalBox, blurRadius: 48f, opacity: 0.65f, offsetY: 20f, extents: 8f);
        _bioModalOverlay.Add(_bioModalBox);

        _bioModalTitle = new TextLabel
        {
            Position = new Position(56, 42),
            Size = new Size(888, 56),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 32f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_bioModalTitle, "bold");
        _bioModalBox.Add(_bioModalTitle);

        _bioModalText = new TextLabel
        {
            Position = new Position(56, 102),
            Size = new Size(888, 360),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(1f, 1f, 1f, 0.94f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            MultiLine = true,
            Ellipsis = true
        };
        _bioModalBox.Add(_bioModalText);

        // Invisible focus trap so OK/Enter or Back dismisses cleanly without a cluttered footer button
        _bioModalCloseBtn = new NuvioFocusableCard(
            width: 4f,
            height: 4f,
            normalBackground: Color.Transparent,
            focusedBackground: Color.Transparent,
            focusRingColor: Color.Transparent,
            cornerRadius: 2f,
            focusedScale: 1.0f,
            borderless: true)
        {
            Position = new Position(0, 0),
            Opacity = 0f
        };
        _bioModalCloseBtn.Activated += (_, _) => CloseBioModal();
        _bioModalCloseBtn.UpFocusableView = _bioModalCloseBtn;
        _bioModalCloseBtn.DownFocusableView = _bioModalCloseBtn;
        _bioModalCloseBtn.LeftFocusableView = _bioModalCloseBtn;
        _bioModalCloseBtn.RightFocusableView = _bioModalCloseBtn;
        _bioModalBox.Add(_bioModalCloseBtn);

        _bioModalOverlay.Hide();
        Add(_bioModalOverlay);
    }

    public View? GetPrimaryFocusView() => _lastFocusedCard ?? _primaryFocus ?? _bioCard;

    public void ShowLoading(CastMemberItem member)
    {
        CloseBioModal();
        _lastFocusedCard = null;
        _primaryFocus = null;
        _fullBio = string.Empty;
        _rowsList.ClearEntries();
        _rows.Clear();

        _nameLabel.Text = member.Name;
        _avatarInitials.Text = BuildInitials(member.Name);
        if (!string.IsNullOrWhiteSpace(member.ProfileUrl))
        {
            _avatarPhoto.Show();
            _imageCache.LoadInto(_avatarPhoto, member.ProfileUrl, isBackdrop: false);
        }
        else
        {
            _avatarPhoto.Hide();
        }

        _bioLabel.Text = !string.IsNullOrWhiteSpace(member.Character)
            ? $"Personagem: {member.Character}"
            : string.Empty;
        _bioMoreBadge.Hide();
        _statusLabel.Text = L.F("person.loading", member.Name);
        _statusLabel.Show();
        FocusManager.Instance.SetCurrentFocusView(_bioCard);
    }

    public void BindPerson(PersonDetail person)
    {
        CloseBioModal();
        _rowsList.ClearEntries();
        _rows.Clear();
        _lastFocusedCard = null;

        _nameLabel.Text = person.Name;
        _avatarInitials.Text = BuildInitials(person.Name);
        if (!string.IsNullOrWhiteSpace(person.ProfileUrl))
        {
            _avatarPhoto.Show();
            _imageCache.LoadInto(_avatarPhoto, person.ProfileUrl, isBackdrop: false);
        }
        else
        {
            _avatarPhoto.Hide();
        }

        _fullBio = (person.Biography ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(_fullBio))
        {
            _bioLabel.Text = L.T("person.bio_unavailable");
            _bioMoreBadge.Hide();
            _bioCard.Focusable = false;
        }
        else
        {
            _bioLabel.Text = _fullBio;
            _bioCard.Focusable = _fullBio.Length > 180;
            if (_fullBio.Length > 180) _bioMoreBadge.Show();
            else _bioMoreBadge.Hide();
        }

        if (person.Movies.Count == 0 && person.Series.Count == 0)
        {
            _statusLabel.Text = L.T("person.no_credits");
            _statusLabel.Show();
            _primaryFocus = _bioCard.Focusable ? _bioCard : null;
            return;
        }

        _statusLabel.Hide();

        void AddRail(string headerTitle, IReadOnlyList<CatalogItem> items, bool isSeries)
        {
            if (items.Count == 0) return;

            const float sectionH = 442f;
            var container = new View
            {
                Size = new Size(NuvioThemeTokens.ViewportWidth, sectionH),
                BackgroundColor = Color.Transparent
            };

            container.Add(NuvioUiComponents.CreateSectionHeader(headerTitle, x: 76f, y: 2f, pixelSize: 32f));

            var scrollRow = new NuvioScrollRow(
                NuvioThemeTokens.ViewportWidth,
                386f,
                itemWidth: 244f,
                gap: 24f,
                paddingLeft: 76f,
                paddingTop: 18f)
            {
                Position = new Position(0, 50)
            };
            container.Add(scrollRow);

            var observed = new List<View>();
            foreach (var item in items.Take(25))
            {
                var card = CreatePosterCard(item, isSeries);
                scrollRow.AddItem(card);
                observed.Add(card);
            }

            _rows.Add(scrollRow);
            _rowsList.AddEntry(container, sectionH, observed.ToArray());
        }

        AddRail("Filmes", person.Movies, isSeries: false);
        AddRail("Programas", person.Series, isSeries: true);

        for (int i = 0; i < _rows.Count; i++)
        {
            View? up = i > 0 ? _rows[i - 1].FirstItem : (_bioCard.Focusable ? _bioCard : null);
            View? down = i + 1 < _rows.Count ? _rows[i + 1].FirstItem : null;
            _rows[i].BindVerticalNeighbors(up, down);
        }

        var firstPoster = _rows.Count > 0 ? _rows[0].FirstItem : null;
        if (_bioCard.Focusable)
        {
            _bioCard.DownFocusableView = firstPoster;
            _bioCard.UpFocusableView = _bioCard;
        }

        _primaryFocus = firstPoster ?? (_bioCard.Focusable ? _bioCard : null);
        if (_primaryFocus is not null)
        {
            FocusManager.Instance.SetCurrentFocusView(_primaryFocus);
        }
    }

    public bool HandleBackKey()
    {
        if (_bioModalOverlay.Visibility)
        {
            CloseBioModal();
            return true;
        }
        return false;
    }

    private void OpenBioModal()
    {
        _bioModalTitle.Text = _nameLabel.Text;
        _bioModalText.Text = _fullBio;

        const float padX = 56f;
        const float padTop = 42f;
        const float titleH = 56f;
        const float titleGap = 16f;
        const float padBottom = 44f;
        const float maxBoxH = 820f;
        const float maxTextH = maxBoxH - padTop - titleH - titleGap - padBottom;

        // Ajusta largura do modal proporcionalmente ao tamanho do texto e mede a altura real
        float boxW = _fullBio.Length < 280 ? 780f : (_fullBio.Length < 600 ? 920f : 1040f);
        float textW = boxW - (padX * 2f);

        _bioModalTitle.Position = new Position(padX, padTop);
        _bioModalTitle.Size = new Size(textW, titleH);
        _bioModalText.Position = new Position(padX, padTop + titleH + titleGap);

        float measuredTextH = 0f;
        try
        {
            measuredTextH = _bioModalText.GetHeightForWidth(textW);
        }
        catch { /* fallback abaixo */ }

        if (measuredTextH <= 1f)
        {
            int charsPerLine = Math.Max(30, (int)(textW / 12.2f));
            int lines = 0;
            foreach (var para in _fullBio.Split('\n'))
            {
                lines += Math.Max(1, (int)Math.Ceiling(para.Length / (double)charsPerLine));
            }
            measuredTextH = lines * 31f;
        }

        float textH = Math.Clamp(measuredTextH + 8f, 44f, maxTextH);
        float boxH = padTop + titleH + titleGap + textH + padBottom;

        _bioModalText.Size = new Size(textW, textH);
        _bioModalBox.Size = new Size(boxW, boxH);
        _bioModalBox.Position = new Position(
            (NuvioThemeTokens.ViewportWidth - boxW) / 2f,
            (NuvioThemeTokens.ViewportHeight - boxH) / 2f);

        _bioModalOverlay.Show();
        _bioModalOverlay.RaiseToTop();
        UiAnimationHelper.FadeIn(_bioModalOverlay, 160);
        UiAnimationHelper.ScaleFadeIn(_bioModalBox, 220);
        FocusManager.Instance.SetCurrentFocusView(_bioModalCloseBtn);
    }

    private void CloseBioModal()
    {
        if (!_bioModalOverlay.Visibility) return;
        _bioModalOverlay.Hide();
        if (_bioCard.Focusable)
        {
            FocusManager.Instance.SetCurrentFocusView(_bioCard);
        }
        else if (_primaryFocus is not null)
        {
            FocusManager.Instance.SetCurrentFocusView(_primaryFocus);
        }
    }

    private NuvioFocusableCard CreatePosterCard(CatalogItem item, bool isSeries)
    {
        const float w = 244f;
        const float h = 354f;

        var card = new NuvioFocusableCard(
            width: w,
            height: h,
            normalBackground: NuvioThemeTokens.Surface,
            focusedBackground: NuvioThemeTokens.Surface,
            focusRingColor: Color.Transparent,
            cornerRadius: NuvioUiComponents.CardCornerRadius,
            focusedScale: 1.09f,
            borderless: true,
            enableDepthShadow: true);
        NuvioUiComponents.ApplyRoundedCorners(card, NuvioUiComponents.CardCornerRadius);

        var poster = new ImageView
        {
            Position = new Position(0, 0),
            Size = new Size(w, h),
            FittingMode = FittingModeType.ScaleToFill,
            BackgroundColor = NuvioThemeTokens.Secondary
        };
        NuvioUiComponents.ApplyRoundedCorners(poster, NuvioUiComponents.CardCornerRadius);
        card.Add(poster);
        _imageCache.LoadInto(poster, item.Poster, isBackdrop: false);

        var bottomScrim = PlayerVisualHelper.CreateVerticalGradient(
            0f, h - 92f, w, 92f,
            (0.0f, Color.Transparent),
            (1.0f, new Color(0f, 0f, 0f, 0.86f)));
        NuvioUiComponents.ApplyBottomRoundedCorners(bottomScrim, NuvioUiComponents.CardCornerRadius);
        bottomScrim.Hide();
        card.Add(bottomScrim);

        var subtitleParts = new List<string> { isSeries ? "Série" : "Filme" };
        if (!string.IsNullOrWhiteSpace(item.ReleaseInfo)) subtitleParts.Add(item.ReleaseInfo!);
        if (!string.IsNullOrWhiteSpace(item.ImdbRating)) subtitleParts.Add($"★ {item.ImdbRating}");

        var metaLbl = new TextLabel
        {
            Position = new Position(14, h - 38f),
            Size = new Size(w - 28f, 26f),
            Text = string.Join(" · ", subtitleParts),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 17f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(metaLbl, "semibold");
        metaLbl.Hide();
        card.Add(metaLbl);

        card.FocusGained += (_, _) =>
        {
            _lastFocusedCard = card;
            bottomScrim.Show();
            metaLbl.Show();
        };
        card.FocusLost += (_, _) =>
        {
            bottomScrim.Hide();
            metaLbl.Hide();
        };
        card.Activated += (_, _) => ItemActivated?.Invoke(item);
        card.LongPressed += (_, _) => ItemLongPressed?.Invoke(item);
        return card;
    }

    private static string BuildInitials(string name)
    {
        var parts = (name ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        if (parts.Length == 1) return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();
        return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }
}
