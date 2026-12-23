using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Nuvio TV Settings-styled Account & Profiles screen matching SettingsView:
/// - Matte slate-lavender vertical gradient (#54566B -> #404254)
/// - Large outline user icon + live auth/sync/code summary on the left
/// - Shadowless bold white-on-focus pills on the right (Actions, Profiles, Debrid & Addons status)
/// </summary>
public sealed class AccountAddonsView : View
{
    private readonly ImageView _leftIcon;
    private readonly TextLabel _accountInfoLabel;
    private readonly TextLabel _codeDisplayLabel;
    private readonly TextLabel _codeUrlLabel;
    private readonly TextLabel _debridInfoLabel;
    private readonly TextLabel _addonsListLabel;
    private readonly NuvioFocusableCard _loginButton;
    private readonly NuvioFocusableCard _syncButton;
    private readonly NuvioFocusableCard _logoutButton;
    private readonly NuvioScrollRow _profilesRow;
    private View? _topReturnTarget;

    public event Action? StartTvLoginRequested;
    public event Action? SyncNowRequested;
    public event Action? LogoutRequested;
    public event Action<int>? ProfileSelected;

    public AccountAddonsView()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.FromHex("#4B4D61");
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#54566B")),
            (0.55f, NuvioThemeTokens.FromHex("#4A4C5F")),
            (1.0f, NuvioThemeTokens.FromHex("#404254"))));

        // Left column: large outline user emblem + live account/code summary
        _leftIcon = new ImageView
        {
            Position = new Position(210, 176),
            Size = new Size(280, 280),
            FittingMode = FittingModeType.ShrinkToFit,
            ResourceUrl = EnsureUserOutlineSvg()
        };
        Add(_leftIcon);

        _codeDisplayLabel = new TextLabel
        {
            Position = new Position(86, 480),
            Size = new Size(560, 66),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 42f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(_codeDisplayLabel, "bold");
        Add(_codeDisplayLabel);

        _accountInfoLabel = new TextLabel
        {
            Position = new Position(86, 558),
            Size = new Size(560, 160),
            Text = L.T("account.checking_session"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.86f),
            HorizontalAlignment = HorizontalAlignment.Center,
            MultiLine = true
        };
        NuvioUiComponents.ApplyFontWeight(_accountInfoLabel, "bold");
        Add(_accountInfoLabel);

        _codeUrlLabel = new TextLabel
        {
            Position = new Position(86, 728),
            Size = new Size(560, 100),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            HorizontalAlignment = HorizontalAlignment.Center,
            MultiLine = true
        };
        NuvioUiComponents.ApplyFontWeight(_codeUrlLabel, "bold");
        Add(_codeUrlLabel);

        // Right column: shadowless bold tvOS pills matching SettingsView
        const float rightX = 760f;
        const float rightW = 1040f;

        var titleLbl = new TextLabel
        {
            Position = new Position(rightX, 92),
            Size = new Size(rightW, 50),
            Text = L.T("settings.profiles_account"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 38f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        Add(titleLbl);

        var actionsSection = CreateSectionLabel("CONTA", rightX, 158, rightW);
        Add(actionsSection);

        _loginButton = CreatePillRow("Conectar com Código TV", rightX, 196, rightW, destructive: false, () => StartTvLoginRequested?.Invoke());
        _syncButton = CreatePillRow("Sincronizar Tudo Agora", rightX, 272, rightW, destructive: false, () => SyncNowRequested?.Invoke());
        _logoutButton = CreatePillRow("Sair da Conta", rightX, 348, rightW, destructive: true, () => LogoutRequested?.Invoke());
        Add(_loginButton);
        Add(_syncButton);
        Add(_logoutButton);

        _loginButton.DownFocusableView = _syncButton;
        _syncButton.UpFocusableView = _loginButton;
        _syncButton.DownFocusableView = _logoutButton;
        _logoutButton.UpFocusableView = _syncButton;

        Add(CreateSectionLabel("PERFIS", rightX, 434, rightW));

        _profilesRow = new NuvioScrollRow(rightW + 24f, 82f, itemWidth: 256f, gap: 16f, paddingLeft: 4f, paddingTop: 10f)
        {
            Position = new Position(rightX - 4f, 470)
        };
        Add(_profilesRow);

        Add(CreateSectionLabel("DEBRID E ADDONS ATIVOS", rightX, 574, rightW));

        var detailsCard = new View
        {
            Position = new Position(rightX, 612),
            Size = new Size(rightW, 388),
            BackgroundColor = NuvioThemeTokens.FromHex("#737690", 0.42f),
            CornerRadius = NuvioThemeTokens.UniformRadius(26f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        Add(detailsCard);

        _debridInfoLabel = new TextLabel
        {
            Position = new Position(28, 22),
            Size = new Size(rightW - 56f, 40),
            Text = L.T("account.debrid_checking"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = Color.White,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_debridInfoLabel, "bold");
        detailsCard.Add(_debridInfoLabel);

        _addonsListLabel = new TextLabel
        {
            Position = new Position(28, 72),
            Size = new Size(rightW - 56f, 294),
            Text = L.T("account.addons_loading"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.80f),
            MultiLine = true,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_addonsListLabel, "bold");
        detailsCard.Add(_addonsListLabel);
    }

    public View GetPrimaryFocusView() => _loginButton;

    public void BindTopExitView(View? topNav)
    {
        _topReturnTarget = topNav;
        _loginButton.LeftFocusableView = null;
        _loginButton.UpFocusableView = topNav;
    }

    public void UpdateState(AppPersistedState state, string lanUrl, DeviceLoginSession? pendingLogin, string? loginStatus)
    {
        var activeProfile = state.Profiles.FirstOrDefault(p => p.Id == state.ActiveProfileId);
        var profileLabel = activeProfile?.Name ?? $"Perfil #{state.ActiveProfileId}";

        var authTxt = state.AuthSession is { IsAuthenticated: true }
            ? $"{state.AuthSession.Email}\nPerfil ativo: {profileLabel}"
            : "Não conectado\nUse 'Conectar com Código TV' para entrar.";

        var syncTime = state.LastSyncAtUtc is { } dt
            ? $"Último sync: {dt.LocalDateTime:dd/MM HH:mm}\n{state.LibraryItems.Count} biblioteca · {state.Collections.Count} coleções · {state.WatchProgress.Count} progresso"
            : "Ainda não sincronizado";

        _accountInfoLabel.Text = $"{authTxt}\n\n{syncTime}";

        if (pendingLogin is not null && state.AuthSession?.IsAuthenticated != true)
        {
            _codeDisplayLabel.Text = pendingLogin.UserCode;
            _codeUrlLabel.Text = $"{pendingLogin.VerificationUriComplete}\n{loginStatus ?? "Aguardando aprovação..."}";
        }
        else
        {
            _codeDisplayLabel.Text = state.AuthSession?.IsAuthenticated == true ? "CONTA CONECTADA" : "NUVIO ACCOUNT";
            _codeUrlLabel.Text = !string.IsNullOrWhiteSpace(loginStatus)
                ? loginStatus
                : $"Painel LAN: {lanUrl}";
        }

        // Update Profiles Row (shadowless bold tvOS pills)
        _profilesRow.ClearItems();
        foreach (var profile in state.Profiles)
        {
            bool isActive = profile.Id == state.ActiveProfileId;
            var card = new NuvioFocusableCard(
                width: 256f,
                height: 60f,
                normalBackground: isActive ? NuvioThemeTokens.FromHex("#8A8EB0", 0.72f) : NuvioThemeTokens.FromHex("#737690", 0.56f),
                focusedBackground: NuvioThemeTokens.FromHex("#F2F2F7"),
                focusRingColor: Color.Transparent,
                cornerRadius: 30f,
                focusedScale: 1.04f,
                borderless: true,
                enableDepthShadow: false);

            var dot = new View
            {
                Position = new Position(16, 16),
                Size = new Size(28, 28),
                BackgroundColor = NuvioThemeTokens.FromHex(profile.AvatarColorHex),
                CornerRadius = NuvioThemeTokens.UniformRadius(14f)
            };
            card.Add(dot);

            var nameLbl = new TextLabel
            {
                Position = new Position(54, 0),
                Size = new Size(188, 60),
                Text = isActive ? $"✓ {profile.Name}" : profile.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = Color.White,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(nameLbl, "bold");
            card.Add(nameLbl);

            card.FocusGained += (_, _) => nameLbl.TextColor = NuvioThemeTokens.FromHex("#1C1C1E");
            card.FocusLost += (_, _) => nameLbl.TextColor = Color.White;

            int pid = profile.Id;
            card.Activated += (_, _) => ProfileSelected?.Invoke(pid);
            _profilesRow.AddItem(card);
        }

        _profilesRow.BindLeftExitView(null);
        _profilesRow.BindVerticalNeighbors(_logoutButton, null);
        _logoutButton.DownFocusableView = _profilesRow.FirstItem ?? _logoutButton;
        _loginButton.UpFocusableView = _topReturnTarget;

        string Badge(string name, string key) => !string.IsNullOrWhiteSpace(key) ? $"{name}: Ativo" : $"{name}: Vazio";
        _debridInfoLabel.Text =
            $"{Badge("TorBox", state.DebridKeys.TorboxApiKey)}   ·   " +
            $"{Badge("Premiumize", state.DebridKeys.PremiumizeApiKey)}   ·   " +
            $"{Badge("Real-Debrid", state.DebridKeys.RealDebridApiKey)}";

        var addonLines = state.AddonUrls.Select((u, idx) =>
        {
            state.AddonNames.TryGetValue(u, out var name);
            return string.IsNullOrWhiteSpace(name) ? $"{idx + 1}. {u}" : $"{idx + 1}. {name} — {u}";
        });
        _addonsListLabel.Text = $"Addons instalados ({state.AddonUrls.Count}):\n" + string.Join("\n", addonLines);
    }

    private static TextLabel CreateSectionLabel(string text, float x, float y, float width)
    {
        var lbl = new TextLabel
        {
            Position = new Position(x + 20f, y),
            Size = new Size(width - 20f, 30),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.72f),
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        return lbl;
    }

    private static NuvioFocusableCard CreatePillRow(string text, float x, float y, float width, bool destructive, Action onClick)
    {
        var normalBg = destructive
            ? NuvioThemeTokens.FromHex("#B83B48", 0.68f)
            : NuvioThemeTokens.FromHex("#737690", 0.56f);
        var focusedBg = destructive
            ? NuvioThemeTokens.FromHex("#FF453A")
            : NuvioThemeTokens.FromHex("#F2F2F7");

        var card = new NuvioFocusableCard(
            width: width,
            height: 64f,
            normalBackground: normalBg,
            focusedBackground: focusedBg,
            focusRingColor: Color.Transparent,
            cornerRadius: 32f,
            focusedScale: 1.03f,
            borderless: true,
            enableDepthShadow: false)
        {
            Position = new Position(x, y)
        };

        var titleLbl = new TextLabel
        {
            Position = new Position(28, 0),
            Size = new Size(width - 80f, 64),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        var chevLbl = new TextLabel
        {
            Position = new Position(width - 48f, 0),
            Size = new Size(34, 64),
            Text = "›",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 28f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(chevLbl, "bold");
        card.Add(chevLbl);

        card.FocusGained += (_, _) =>
        {
            titleLbl.TextColor = destructive ? Color.White : NuvioThemeTokens.FromHex("#1C1C1E");
            chevLbl.TextColor = destructive ? Color.White : NuvioThemeTokens.FromHex("#48484A");
        };
        card.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            chevLbl.TextColor = new Color(1f, 1f, 1f, 0.78f);
        };
        card.Activated += (_, _) => onClick();
        return card;
    }

    private static string EnsureUserOutlineSvg()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nuvio_tvos_settings_user.svg");
        if (System.IO.File.Exists(path)) return path;

        const string svg =
            "<svg xmlns='http://www.w3.org/2000/svg' width='240' height='240' viewBox='0 0 240 240'>" +
            "<circle cx='120' cy='84' r='38' fill='none' stroke='#B8BCD8' stroke-width='9'/>" +
            "<path d='M48 196 C48 152 80 132 120 132 C160 132 192 152 192 196' fill='none' stroke='#B8BCD8' stroke-width='9' stroke-linecap='round'/>" +
            "<circle cx='120' cy='120' r='104' fill='none' stroke='#B8BCD8' stroke-width='9'/></svg>";
        System.IO.File.WriteAllText(path, svg);
        return path;
    }
}
