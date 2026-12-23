using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Compact Floating Left Sidebar Drawer:
/// - Zero outer border line; real GPU BackgroundBlur frosted capsule
/// - Opens & closes with smooth scale-up/scale-down pop animation (not horizontal slide)
/// - Monochrome larger SF-style SVG icons (no colored emojis) & prominent pure-WHITE focused pill
/// - Zero stray border lines on buttons (borderless: true)
/// - Strict D-Pad focus trapping at top, bottom, and left so focus never leaks into Home
/// - Compact 7-item menu (Descobrir, Addons & Conta moved cleanly into Ajustes)
/// </summary>
public sealed class NuvioSidebarOverlay : View
{
    private readonly View _scrim;
    private readonly View _drawer;
    private readonly NuvioFocusableCard _profileHeaderBtn;
    private readonly View _profileDot;
    private readonly TextLabel _profileInitials;
    private readonly TextLabel _profileNameLabel;
    private readonly TextLabel _clockLabel;
    private readonly List<NuvioFocusableCard> _navItems = new();
    private readonly Dictionary<string, (NuvioFocusableCard Card, View IconBg, ImageView Icon, TextLabel Label)> _navMap = new(StringComparer.OrdinalIgnoreCase);

    private string _activeKey = "Home";
    private Animation? _drawerAnim;
    private bool _isOpen;
    private bool _openedFromTopPill;
    private Position _originPosition = new(44f, 34f);
    private Vector3 _originScale = new(0.86f, 0.86f, 1f);

    private const float DrawerX = 44f;
    private const float DrawerY = 34f;
    private const float DrawerW = 368f;
    private const float DrawerH = 636f;

    public bool IsOpen => _isOpen;

    public event Action<string>? SectionSelected;
    public event Action? SwitchProfileRequested;
    public event Action? CloseRequested;

    public NuvioSidebarOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        // Very light ambient dim so the full-bleed Hero stays bright right through the frosted glass
        _scrim = NuvioUiComponents.CreateGlassScrim(0.14f);
        Add(_scrim);

        // Universal Nuvio TV Frosted Glass Capsule (#1C1C1E @ 0.78 + GPU blur 38 + ZERO outer border)
        _drawer = NuvioUiComponents.CreateFrostedGlassPanel(
            DrawerX, DrawerY, DrawerW, DrawerH,
            cornerRadius: NuvioUiComponents.GlassPanelCornerRadius,
            pivotPoint: Position.PivotPointTopLeft);
        Add(_drawer);

        // 1. Top Profile Avatar + Name + Live Clock (borderless: true so no stray border appears!)
        _profileHeaderBtn = new NuvioFocusableCard(
            width: 326f,
            height: 70f,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 35f,
            focusedScale: 1.04f,
            borderless: true)
        {
            Position = new Position(21, 20)
        };

        _profileDot = new View
        {
            Position = new Position(10, 11),
            Size = new Size(48, 48),
            BackgroundColor = NuvioThemeTokens.AccentOcean,
            CornerRadius = NuvioThemeTokens.UniformRadius(24f)
        };
        _profileInitials = new TextLabel
        {
            Size = new Size(48, 48),
            Text = "N",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_profileInitials, "bold");
        _profileDot.Add(_profileInitials);
        _profileHeaderBtn.Add(_profileDot);

        _profileNameLabel = new TextLabel
        {
            Position = new Position(70, 0),
            Size = new Size(154, 70),
            Text = L.T("nav.primary_profile"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_profileNameLabel, "semibold");
        _profileHeaderBtn.Add(_profileNameLabel);

        _clockLabel = new TextLabel
        {
            Position = new Position(226, 0),
            Size = new Size(82, 70),
            Text = DateTime.Now.ToString("HH:mm"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(1f, 1f, 1f, 0.80f),
            HorizontalAlignment = HorizontalAlignment.End,
            VerticalAlignment = VerticalAlignment.Center
        };
        _profileHeaderBtn.Add(_clockLabel);

        _profileHeaderBtn.FocusGained += (_, _) =>
        {
            _profileNameLabel.TextColor = Color.Black;
            _clockLabel.TextColor = new Color(0f, 0f, 0f, 0.68f);
        };
        _profileHeaderBtn.FocusLost += (_, _) =>
        {
            _profileNameLabel.TextColor = Color.White;
            _clockLabel.TextColor = new Color(1f, 1f, 1f, 0.80f);
        };
        _profileHeaderBtn.Activated += (_, _) => SwitchProfileRequested?.Invoke();
        _profileHeaderBtn.KeyEvent += (s, e) => OnDrawerKey(e, isTop: true, isBottom: false);
        _drawer.Add(_profileHeaderBtn);

        // 2. Compact 7-item Nuvio TV Navigation List (monochrome SVG icons, larger white focus pill)
        (string Key, string IconFile, string Label)[] items =
        {
            ("Search", "ic_nav_search.svg", L.T("nav.search")),
            ("Home", "ic_nav_home.svg", L.T("nav.home")),
            ("Series", "ic_nav_series.svg", L.T("nav.series")),
            ("Movies", "ic_nav_movies.svg", L.T("nav.movies")),
            ("Collections", "ic_nav_collections.svg", L.T("nav.collections")),
            ("Library", "ic_nav_library.svg", L.T("nav.library")),
            ("Settings", "ic_nav_settings.svg", L.T("nav.settings"))
        };

        float y = 112f;
        const float itemH = 66f;
        const float gap = 6f;

        for (int i = 0; i < items.Length; i++)
        {
            var (key, iconFile, label) = items[i];
            bool isLast = i == items.Length - 1;
            var card = CreateNavItem(key, iconFile, label, y, itemH, isLast);
            _navItems.Add(card);
            _drawer.Add(card);
            y += itemH + gap;
        }

        // Strict Focus Trapping: stop cleanly at Top, Bottom, and Left — NEVER escape into Home!
        _profileHeaderBtn.UpFocusableView = _profileHeaderBtn;
        _profileHeaderBtn.LeftFocusableView = _profileHeaderBtn;
        _profileHeaderBtn.DownFocusableView = _navItems[0];

        _navItems[0].UpFocusableView = _profileHeaderBtn;
        for (int i = 0; i < _navItems.Count; i++)
        {
            _navItems[i].LeftFocusableView = _navItems[i];
            if (i > 0) _navItems[i].UpFocusableView = _navItems[i - 1];
            _navItems[i].DownFocusableView = i + 1 < _navItems.Count ? _navItems[i + 1] : _navItems[i];
        }

        SetItemsFocusable(false);
        Hide();
    }

    private void SetItemsFocusable(bool enabled)
    {
        _profileHeaderBtn.Focusable = enabled;
        foreach (var item in _navItems) item.Focusable = enabled;
    }

    public void RefreshLocalizedLabels()
    {
        var map = new (string Key, string ResourceKey)[]
        {
            ("Search", "nav.search"),
            ("Home", "nav.home"),
            ("Series", "nav.series"),
            ("Movies", "nav.movies"),
            ("Collections", "nav.collections"),
            ("Library", "nav.library"),
            ("Settings", "nav.settings")
        };
        foreach (var (key, resKey) in map)
        {
            if (_navMap.TryGetValue(key, out var entry))
            {
                entry.Label.Text = L.T(resKey);
            }
        }
    }

    public void UpdateProfileAndAddons(AppPersistedState state)
    {
        var activeProfile = state.Profiles.FirstOrDefault(p => p.Id == state.ActiveProfileId);
        var name = activeProfile?.Name ?? (state.AuthSession?.IsAuthenticated == true ? $"Perfil {state.ActiveProfileId}" : "Visitante");
        var initials = name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();
        _profileNameLabel.Text = name;
        _profileInitials.Text = initials;
        _profileDot.BackgroundColor = activeProfile is not null
            ? NuvioThemeTokens.FromHex(activeProfile.AvatarColorHex)
            : NuvioThemeTokens.AccentOcean;
        _clockLabel.Text = DateTime.Now.ToString("HH:mm");
    }

    public void Open(
        string activeScreenKey,
        bool fromTopPill = false,
        float originX = DrawerX,
        float originY = DrawerY,
        float originWidth = 164f,
        float originHeight = 52f)
    {
        _isOpen = true;
        _activeKey = activeScreenKey;
        _openedFromTopPill = fromTopPill;
        if (fromTopPill)
        {
            _originPosition = new Position(originX, originY);
            float sx = Math.Clamp(originWidth / DrawerW, 0.36f, 0.68f);
            float sy = Math.Clamp(originHeight / DrawerH, 0.08f, 0.16f);
            _originScale = new Vector3(sx, sy, 1f);
        }
        else
        {
            _originPosition = new Position(DrawerX, DrawerY);
            _originScale = new Vector3(0.86f, 0.86f, 1f);
        }

        _clockLabel.Text = DateTime.Now.ToString("HH:mm");
        RefreshSelectedPills();

        SetItemsFocusable(true);
        Show();
        UiAnimationHelper.FadeIn(_scrim, 180);
        AnimateDrawerOpenScale();

        if (_navMap.TryGetValue(activeScreenKey, out var entry))
        {
            FocusManager.Instance.SetCurrentFocusView(entry.Card);
        }
        else if (_navItems.Count > 1)
        {
            FocusManager.Instance.SetCurrentFocusView(_navItems[1]);
        }
    }

    public void Close(bool notifyCaller = true)
    {
        if (!_isOpen && !Visibility) return;
        _isOpen = false;
        SetItemsFocusable(false);
        UiAnimationHelper.FadeOutAndHide(_scrim, 160);
        AnimateDrawerCloseScale(() =>
        {
            Hide();
            _scrim.Opacity = 1f;
            _scrim.Show();
            _drawer.Position = new Position(DrawerX, DrawerY);
            _drawer.Opacity = 1f;
            _drawer.Scale = new Vector3(1f, 1f, 1f);
            if (notifyCaller) CloseRequested?.Invoke();
        });
    }

    private void AnimateDrawerOpenScale()
    {
        try
        {
            _drawerAnim?.Stop();
            _drawerAnim?.Dispose();
            _drawer.Position = _originPosition;
            _drawer.Opacity = _openedFromTopPill ? 0.45f : 0.02f;
            _drawer.Scale = _originScale;
            var anim = new Animation(_openedFromTopPill ? 270 : 210)
            {
                DefaultAlphaFunction = new AlphaFunction(new Vector2(0.18f, 0.92f), new Vector2(0.24f, 1.0f))
            };
            anim.AnimateTo(_drawer, "PositionX", DrawerX);
            anim.AnimateTo(_drawer, "PositionY", DrawerY);
            anim.AnimateTo(_drawer, "Opacity", 1.0f);
            anim.AnimateTo(_drawer, "Scale", new Vector3(1f, 1f, 1f));
            _drawerAnim = anim;
            anim.Finished += (_, _) =>
            {
                if (ReferenceEquals(_drawerAnim, anim)) _drawerAnim = null;
                try { anim.Dispose(); } catch { }
            };
            anim.Play();
        }
        catch
        {
            _drawer.Position = new Position(DrawerX, DrawerY);
            _drawer.Opacity = 1.0f;
            _drawer.Scale = new Vector3(1f, 1f, 1f);
        }
    }

    private void AnimateDrawerCloseScale(Action onDone)
    {
        try
        {
            _drawerAnim?.Stop();
            _drawerAnim?.Dispose();
            var anim = new Animation(_openedFromTopPill ? 190 : 160)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut)
            };
            if (_openedFromTopPill)
            {
                anim.AnimateTo(_drawer, "PositionX", _originPosition.X);
                anim.AnimateTo(_drawer, "PositionY", _originPosition.Y);
            }
            anim.AnimateTo(_drawer, "Opacity", 0.0f);
            anim.AnimateTo(_drawer, "Scale", _originScale);
            _drawerAnim = anim;
            anim.Finished += (_, _) =>
            {
                if (ReferenceEquals(_drawerAnim, anim)) _drawerAnim = null;
                try { anim.Dispose(); } catch { }
                onDone();
            };
            anim.Play();
        }
        catch
        {
            onDone();
        }
    }

    private NuvioFocusableCard CreateNavItem(string key, string iconFile, string label, float y, float h, bool isBottom)
    {
        var card = new NuvioFocusableCard(
            width: 326f,
            height: h,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: h / 2f,
            focusedScale: 1.04f,
            borderless: true)
        {
            Position = new Position(21, y)
        };

        var iconBg = new View
        {
            Position = new Position(14, (h - 44f) / 2f),
            Size = new Size(44, 44),
            BackgroundColor = new Color(1f, 1f, 1f, 0.14f),
            CornerRadius = NuvioThemeTokens.UniformRadius(22f)
        };
        card.Add(iconBg);

        var iconImg = NuvioUiComponents.CreateMonochromeIcon(iconFile, 9f, 9f, 26f, Color.White);
        iconBg.Add(iconImg);

        var textLbl = new TextLabel
        {
            Position = new Position(74, 0),
            Size = new Size(236, h),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 25f,
            TextColor = new Color(1f, 1f, 1f, 0.92f),
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(textLbl, "medium");
        card.Add(textLbl);

        card.FocusGained += (_, _) =>
        {
            iconBg.BackgroundColor = new Color(0f, 0f, 0f, 0.08f);
            iconImg.Color = Color.Black;
            textLbl.TextColor = Color.Black;
            NuvioUiComponents.ApplyFontWeight(textLbl, "semibold");
        };
        card.FocusLost += (_, _) =>
        {
            bool isSel = string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase);
            iconBg.BackgroundColor = new Color(1f, 1f, 1f, isSel ? 0.22f : 0.14f);
            iconImg.Color = Color.White;
            textLbl.TextColor = isSel ? Color.White : new Color(1f, 1f, 1f, 0.88f);
            NuvioUiComponents.ApplyFontWeight(textLbl, isSel ? "semibold" : "medium");
        };
        card.Activated += (_, _) =>
        {
            _activeKey = key;
            Close(notifyCaller: false);
            SectionSelected?.Invoke(key);
        };
        card.KeyEvent += (_, e) => OnDrawerKey(e, isTop: false, isBottom: isBottom);

        _navMap[key] = (card, iconBg, iconImg, textLbl);
        return card;
    }

    private void RefreshSelectedPills()
    {
        foreach (var (key, entry) in _navMap)
        {
            bool isSel = string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase);
            entry.Card.SetNormalBackground(isSel ? new Color(1f, 1f, 1f, 0.14f) : Color.Transparent);
            entry.IconBg.BackgroundColor = new Color(1f, 1f, 1f, isSel ? 0.22f : 0.14f);
            entry.Icon.Color = Color.White;
            entry.Label.TextColor = isSel ? Color.White : new Color(1f, 1f, 1f, 0.88f);
            NuvioUiComponents.ApplyFontWeight(entry.Label, isSel ? "semibold" : "medium");
        }
    }

    private bool OnDrawerKey(KeyEventArgs e, bool isTop, bool isBottom)
    {
        if (e.Key.State != Key.StateType.Down) return false;
        var key = e.Key.KeyPressedName;

        if (string.Equals(key, "Right", StringComparison.OrdinalIgnoreCase))
        {
            Close(notifyCaller: true);
            return true;
        }
        // Stop cleanly at bounds so D-Pad focus NEVER escapes onto Home behind the menu!
        if (string.Equals(key, "Left", StringComparison.OrdinalIgnoreCase)) return true;
        if (isTop && string.Equals(key, "Up", StringComparison.OrdinalIgnoreCase)) return true;
        if (isBottom && string.Equals(key, "Down", StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }
}
