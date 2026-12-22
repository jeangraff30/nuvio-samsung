using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Faithful Nuvio TV tvOS "Quem está assistindo?" profile selector matching the reference design:
/// matte slate-lavender backdrop, centered heading, clean circular photo/initials avatars,
/// trailing "+" tile, and a subtle loading spinner while the chosen profile's Home loads.
/// </summary>
public sealed class ProfilePickerOverlay : View
{
    private readonly PosterImageCache _imageCache;
    private readonly View _avatarsContainer;
    private readonly View _loadingSpinner;
    private readonly List<NuvioFocusableCard> _avatarCards = new();
    private Animation? _spinnerAnim;
    private int _displayedProfileCount;
    private string _displayedSignature = string.Empty;
    private int _lastActiveIdx;
    private bool _isClosing;
    private bool _isLoadingSelection;

    public int DisplayedProfileCount => _displayedProfileCount;
    public string DisplayedSignature => _displayedSignature;

    public event Action<int>? ProfileChosen;
    public event Action? ManageAccountRequested;

    public ProfilePickerOverlay(string _, PosterImageCache imageCache)
    {
        _imageCache = imageCache;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.FromHex("#4B4D60");

        // Matte tvOS slate-lavender vertical gradient matching reference photo
        Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#54566B", 0.98f)),
            (0.55f, NuvioThemeTokens.FromHex("#4A4C5F", 0.98f)),
            (1.0f, NuvioThemeTokens.FromHex("#404254", 0.98f))));

        var titleLbl = new TextLabel
        {
            Position = new Position(160, 316),
            Size = new Size(1600, 64),
            Text = L.T("profile.who_is_watching"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 44f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "semibold");
        Add(titleLbl);

        _avatarsContainer = new View
        {
            Position = new Position(0, 412),
            Size = new Size(NuvioThemeTokens.ViewportWidth, 310),
            BackgroundColor = Color.Transparent
        };
        Add(_avatarsContainer);

        _loadingSpinner = PlayerLoadingOverlay.CreateNuvioActivitySpinner(52f);
        _loadingSpinner.Position = new Position((NuvioThemeTokens.ViewportWidth - 52f) / 2f, 764f);
        _loadingSpinner.Hide();
        Add(_loadingSpinner);

        Hide();
    }

    public static string BuildProfilesSignature(IReadOnlyList<NuvioProfile> profiles)
    {
        if (profiles.Count == 0) return string.Empty;
        return string.Join("|", profiles.Select(p => $"{p.Id}:{p.Name}:{p.AvatarColorHex}:{p.AvatarUrl}"));
    }

    public void Open(AppPersistedState state)
    {
        _isClosing = false;
        _isLoadingSelection = false;
        StopSpinner();
        _loadingSpinner.Hide();

        ClearAvatars();

        var profiles = state.Profiles.Count > 0
            ? state.Profiles
            : new List<NuvioProfile> { new() { Id = 1, Name = L.T("nav.primary_profile"), AvatarColorHex = "#8E94B8" } };
        _displayedProfileCount = profiles.Count;
        _displayedSignature = BuildProfilesSignature(profiles);

        int totalSlots = profiles.Count + 1; // profiles + "Adicionar perfil" (+)
        const float itemW = 216f;
        const float gap = 46f;
        float totalW = totalSlots * itemW + (totalSlots - 1) * gap;
        float startX = Math.Max(64f, (NuvioThemeTokens.ViewportWidth - totalW) / 2f);

        int activeIdx = 0;
        for (int i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            if (p.Id == state.ActiveProfileId) activeIdx = i;
            float x = startX + i * (itemW + gap);
            var avatarCol = NuvioThemeTokens.FromHex(
                string.IsNullOrWhiteSpace(p.AvatarColorHex) ? "#9CA3C4" : p.AvatarColorHex);
            var initials = BuildInitials(p.Name);

            int pid = p.Id;
            var card = CreateProfileTile(
                x, itemW, p.Name, initials, p.AvatarUrl, avatarCol,
                isAddTile: false,
                () =>
                {
                    if (_isLoadingSelection) return;
                    BeginLoadingProfile();
                    ProfileChosen?.Invoke(pid);
                });
            _avatarCards.Add(card);
        }

        // Trailing "+" circle ("Adicionar perfil" -> opens Account & Sync)
        float manageX = startX + profiles.Count * (itemW + gap);
        var manageCard = CreateProfileTile(
            manageX, itemW, "Adicionar perfil", "+", null,
            NuvioThemeTokens.FromHex("#737690"),
            isAddTile: true,
            () =>
            {
                if (_isLoadingSelection) return;
                Dismiss(() => ManageAccountRequested?.Invoke());
            });
        _avatarCards.Add(manageCard);

        for (int i = 0; i < _avatarCards.Count; i++)
        {
            var c = _avatarCards[i];
            c.LeftFocusableView = i > 0 ? _avatarCards[i - 1] : c;
            c.RightFocusableView = i + 1 < _avatarCards.Count ? _avatarCards[i + 1] : c;
            c.UpFocusableView = c;
            c.DownFocusableView = c;
            int idx = i;
            c.KeyEvent += (_, e) =>
            {
                if (e.Key.State != Key.StateType.Down) return false;
                var k = e.Key.KeyPressedName;
                if (k is "Up" or "Down") return true;
                if (idx == 0 && k == "Left") return true;
                if (idx == _avatarCards.Count - 1 && k == "Right") return true;
                return false;
            };
        }

        _lastActiveIdx = activeIdx;
        Show();
        Opacity = 1f;
        EnsureFocus();
    }

    public void BeginLoadingProfile()
    {
        _isLoadingSelection = true;
        foreach (var c in _avatarCards)
        {
            c.Focusable = false;
        }
        _loadingSpinner.Show();
        StopSpinner();
        _spinnerAnim = PlayerLoadingOverlay.StartSpinnerRotation(_loadingSpinner);
    }

    public void Dismiss(Action? onFinished = null)
    {
        if (!Visibility || _isClosing) return;
        _isClosing = true;
        _isLoadingSelection = false;
        StopSpinner();
        _loadingSpinner.Hide();

        foreach (var c in _avatarCards)
        {
            c.Focusable = false;
        }
        Hide();
        Opacity = 1f;
        _isClosing = false;
        onFinished?.Invoke();
    }

    public void EnsureFocus()
    {
        if (!Visibility || _isClosing || _isLoadingSelection || _avatarCards.Count == 0) return;
        var current = FocusManager.Instance.GetCurrentFocusView();
        if (current is not null && _avatarCards.Contains(current)) return;
        var focusTarget = _avatarCards[Math.Clamp(_lastActiveIdx, 0, _avatarCards.Count - 1)];
        FocusManager.Instance.SetCurrentFocusView(focusTarget);
    }

    private NuvioFocusableCard CreateProfileTile(
        float x,
        float tileWidth,
        string label,
        string initials,
        string? avatarUrl,
        Color circleColor,
        bool isAddTile,
        Action onActivated)
    {
        var holder = new View
        {
            Position = new Position(x, 0),
            Size = new Size(tileWidth, 304),
            BackgroundColor = Color.Transparent
        };
        _avatarsContainer.Add(holder);

        const float circleSize = 184f;
        var avatarBtn = new NuvioFocusableCard(
            width: circleSize,
            height: circleSize,
            normalBackground: circleColor,
            focusedBackground: circleColor,
            focusRingColor: Color.Transparent,
            cornerRadius: circleSize / 2f,
            focusedScale: 1.24f,
            borderless: true,
            enableDepthShadow: false)
        {
            Position = new Position((tileWidth - circleSize) / 2f, 28f),
            ClippingMode = ClippingModeType.ClipToBoundingBox
        };

        avatarBtn.Add(new TextLabel
        {
            Size = new Size(circleSize, circleSize),
            Text = initials,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = isAddTile ? 78f : 64f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });

        if (!string.IsNullOrWhiteSpace(avatarUrl))
        {
            var avatarImg = new ImageView
            {
                Position = new Position(0, 0),
                Size = new Size(circleSize, circleSize),
                FittingMode = FittingModeType.ScaleToFill
            };
            NuvioUiComponents.ApplyRoundedCorners(avatarImg, circleSize / 2f);
            avatarBtn.Add(avatarImg);
            _imageCache.LoadInto(avatarImg, avatarUrl, isBackdrop: false, desiredWidth: 230, desiredHeight: 230);
        }
        holder.Add(avatarBtn);

        var nameLbl = new TextLabel
        {
            Position = new Position(0, 248),
            Size = new Size(tileWidth, 38),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        holder.Add(nameLbl);

        avatarBtn.FocusGained += (_, _) =>
        {
            holder.RaiseToTop();
            nameLbl.TextColor = Color.White;
            NuvioUiComponents.ApplyFontWeight(nameLbl, "semibold");
        };
        avatarBtn.FocusLost += (_, _) =>
        {
            nameLbl.TextColor = new Color(1f, 1f, 1f, 0.72f);
            NuvioUiComponents.ApplyFontWeight(nameLbl, "regular");
        };
        avatarBtn.Activated += (_, _) => onActivated();
        return avatarBtn;
    }

    private void StopSpinner()
    {
        try
        {
            _spinnerAnim?.Stop();
            _spinnerAnim?.Dispose();
            _spinnerAnim = null;
        }
        catch { }
    }

    private void ClearAvatars()
    {
        _avatarCards.Clear();
        while (_avatarsContainer.ChildCount > 0)
        {
            var c = _avatarsContainer.GetChildAt(0);
            _avatarsContainer.Remove(c);
            c.Dispose();
        }
    }

    private static string BuildInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "N";
        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
        return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
    }
}
