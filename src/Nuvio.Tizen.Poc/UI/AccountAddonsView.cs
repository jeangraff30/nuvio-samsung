using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-width Nuvio Account (Supabase TV Code Login + Sync), Interactive Profile Switcher,
/// & Debrid/Addons summary view.
/// </summary>
public sealed class AccountAddonsView : View
{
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
        Size = new Size(1920, 1004);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.Background;

        Add(new TextLabel
        {
            Position = new Position(56, 12),
            Size = new Size(1808, 42),
            Text = L.T("account.title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 34f,
            TextColor = NuvioThemeTokens.TextPrimary
        });

        // 1. Account Card
        var accountCard = new View
        {
            Position = new Position(56, 66),
            Size = new Size(1808, 304),
            BackgroundColor = NuvioThemeTokens.BackgroundElevated,
            CornerRadius = NuvioThemeTokens.UniformRadius(18f),
            BorderlineWidth = 1f,
            BorderlineColor = NuvioThemeTokens.Border
        };
        Add(accountCard);

        _accountInfoLabel = new TextLabel
        {
            Position = new Position(28, 18),
            Size = new Size(1752, 64),
            Text = L.T("account.checking_session"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = NuvioThemeTokens.TextPrimary,
            MultiLine = true
        };
        accountCard.Add(_accountInfoLabel);

        _codeDisplayLabel = new TextLabel
        {
            Position = new Position(28, 90),
            Size = new Size(780, 68),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 48f,
            TextColor = NuvioThemeTokens.AccentOcean
        };
        accountCard.Add(_codeDisplayLabel);

        _codeUrlLabel = new TextLabel
        {
            Position = new Position(28, 164),
            Size = new Size(1752, 38),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = NuvioThemeTokens.TextSecondary,
            Ellipsis = true
        };
        accountCard.Add(_codeUrlLabel);

        var btnRow = new View
        {
            Position = new Position(28, 218),
            Size = new Size(1752, 68),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(18, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        accountCard.Add(btnRow);

        _loginButton = CreateBtn("🔑 Conectar com Código TV", 380f, NuvioThemeTokens.AccentOceanMuted, NuvioThemeTokens.AccentOcean);
        _loginButton.Activated += (_, _) => StartTvLoginRequested?.Invoke();
        btnRow.Add(_loginButton);

        _syncButton = CreateBtn("🔄 Sincronizar Tudo Agora", 380f, NuvioThemeTokens.BackgroundCard, NuvioThemeTokens.FocusRing);
        _syncButton.Activated += (_, _) => SyncNowRequested?.Invoke();
        btnRow.Add(_syncButton);

        _logoutButton = CreateBtn("🚪 Sair da Conta", 250f, NuvioThemeTokens.FromHex("#3B1618"), NuvioThemeTokens.Error);
        _logoutButton.Activated += (_, _) => LogoutRequested?.Invoke();
        btnRow.Add(_logoutButton);

        _loginButton.RightFocusableView = _syncButton;
        _syncButton.LeftFocusableView = _loginButton;
        _syncButton.RightFocusableView = _logoutButton;
        _logoutButton.LeftFocusableView = _syncButton;

        // 2. Profile Switcher Row
        Add(new TextLabel
        {
            Position = new Position(56, 384),
            Size = new Size(1808, 28),
            Text = "Perfis Nuvio (clique OK para alternar perfil ativo e sincronizar addons/coleções/progresso):",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = NuvioThemeTokens.AccentOcean
        });

        _profilesRow = new NuvioScrollRow(1808f, 76f, itemWidth: 260f, gap: 16f, paddingLeft: 4f)
        {
            Position = new Position(56, 416)
        };
        Add(_profilesRow);

        // 3. Debrid + Addons Card
        var detailsCard = new View
        {
            Position = new Position(56, 506),
            Size = new Size(1808, 474),
            BackgroundColor = NuvioThemeTokens.Surface,
            CornerRadius = NuvioThemeTokens.UniformRadius(18f),
            BorderlineWidth = 1f,
            BorderlineColor = NuvioThemeTokens.Border
        };
        Add(detailsCard);

        detailsCard.Add(new TextLabel
        {
            Position = new Position(28, 18),
            Size = new Size(1752, 32),
            Text = L.T("account.debrid_addons_title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = NuvioThemeTokens.AccentOcean
        });

        _debridInfoLabel = new TextLabel
        {
            Position = new Position(28, 58),
            Size = new Size(1752, 38),
            Text = "Debrid: verificando...",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = NuvioThemeTokens.Success
        };
        detailsCard.Add(_debridInfoLabel);

        _addonsListLabel = new TextLabel
        {
            Position = new Position(28, 104),
            Size = new Size(1752, 352),
            Text = "Addons: carregando...",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = NuvioThemeTokens.TextSecondary,
            MultiLine = true
        };
        detailsCard.Add(_addonsListLabel);
    }

    public View GetPrimaryFocusView() => _loginButton;

    public void BindTopExitView(View? topNav)
    {
        _topReturnTarget = topNav;
        _loginButton.LeftFocusableView = null;
        _loginButton.UpFocusableView = topNav;
        _syncButton.UpFocusableView = topNav;
        _logoutButton.UpFocusableView = topNav;
    }

    public void UpdateState(AppPersistedState state, string lanUrl, DeviceLoginSession? pendingLogin, string? loginStatus)
    {
        var srvReady = !string.IsNullOrWhiteSpace(state.ServerConfig.BackendUrl) &&
                       !string.IsNullOrWhiteSpace(state.ServerConfig.PublishableKey);
        var activeProfile = state.Profiles.FirstOrDefault(p => p.Id == state.ActiveProfileId);
        var profileLabel = activeProfile?.Name ?? $"Perfil #{state.ActiveProfileId}";

        var authTxt = state.AuthSession is { IsAuthenticated: true }
            ? $"Conectado: {state.AuthSession.Email}  (Perfil: {profileLabel})"
            : "Não conectado — clique em 'Conectar com Código TV' para entrar com código ou QR Code.";

        var syncTime = state.LastSyncAtUtc is { } dt
            ? $"Último Sync: {dt.LocalDateTime:dd/MM HH:mm:ss} • {state.LibraryItems.Count} biblioteca • {state.Collections.Count} coleções • {state.WatchProgress.Count} progresso"
            : "Ainda não sincronizado";

        _accountInfoLabel.Text =
            $"Servidor Supabase: {(srvReady ? state.ServerConfig.BackendUrl : "Não configurado")}  •  {syncTime}\n{authTxt}";

        if (pendingLogin is not null && state.AuthSession?.IsAuthenticated != true)
        {
            _codeDisplayLabel.Text = $"CÓDIGO: {pendingLogin.UserCode}";
            _codeUrlLabel.Text = $"Acesse no celular/PC: {pendingLogin.VerificationUriComplete}   ({loginStatus ?? "Aguardando aprovação..."})";
        }
        else
        {
            _codeDisplayLabel.Text = state.AuthSession?.IsAuthenticated == true ? "✓ CONTA CONECTADA" : string.Empty;
            _codeUrlLabel.Text = !string.IsNullOrWhiteSpace(loginStatus)
                ? loginStatus
                : "Use 'Conectar com Código TV' para entrar com código ou QR Code.";
        }

        // Update Profiles Row
        _profilesRow.ClearItems();
        foreach (var profile in state.Profiles)
        {
            bool isActive = profile.Id == state.ActiveProfileId;
            var card = new NuvioFocusableCard(
                width: 260f,
                height: 58f,
                normalBackground: isActive ? NuvioThemeTokens.AccentOceanMuted : NuvioThemeTokens.BackgroundCard,
                focusedBackground: NuvioThemeTokens.FocusBackground,
                focusRingColor: isActive ? NuvioThemeTokens.AccentOcean : NuvioThemeTokens.FocusRing,
                cornerRadius: 12f);

            var dot = new View
            {
                Position = new Position(14, 15),
                Size = new Size(28, 28),
                BackgroundColor = NuvioThemeTokens.FromHex(profile.AvatarColorHex),
                CornerRadius = NuvioThemeTokens.UniformRadius(14f)
            };
            card.Add(dot);

            card.Add(new TextLabel
            {
                Position = new Position(52, 0),
                Size = new Size(196, 58),
                Text = isActive ? $"✓ {profile.Name}" : profile.Name,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = NuvioThemeTokens.TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                Ellipsis = true
            });

            int pid = profile.Id;
            card.Activated += (_, _) => ProfileSelected?.Invoke(pid);
            _profilesRow.AddItem(card);
        }

        _profilesRow.BindLeftExitView(null);
        _profilesRow.BindVerticalNeighbors(_loginButton, null);
        _loginButton.DownFocusableView = _profilesRow.FirstItem;
        _syncButton.DownFocusableView = _profilesRow.FirstItem;
        _logoutButton.DownFocusableView = _profilesRow.FirstItem;
        _loginButton.UpFocusableView = _topReturnTarget;
        _syncButton.UpFocusableView = _topReturnTarget;
        _logoutButton.UpFocusableView = _topReturnTarget;

        string Badge(string name, string key) => !string.IsNullOrWhiteSpace(key) ? $"{name}: ✓ Ativo" : $"{name}: Vazio";
        _debridInfoLabel.Text =
            $"Chaves Debrid:   {Badge("TorBox", state.DebridKeys.TorboxApiKey)}   |   " +
            $"{Badge("Premiumize", state.DebridKeys.PremiumizeApiKey)}   |   " +
            $"{Badge("Real-Debrid", state.DebridKeys.RealDebridApiKey)}";

        var addonLines = state.AddonUrls.Select((u, idx) =>
        {
            state.AddonNames.TryGetValue(u, out var name);
            return string.IsNullOrWhiteSpace(name) ? $"{idx + 1}. {u}" : $"{idx + 1}. [{name}]  {u}";
        });
        _addonsListLabel.Text = $"Addons instalados ({state.AddonUrls.Count}):\n" + string.Join("\n", addonLines);
    }

    private static NuvioFocusableCard CreateBtn(string text, float width, Color bg, Color ring)
    {
        var card = new NuvioFocusableCard(
            width: width,
            height: 60f,
            normalBackground: bg,
            focusedBackground: NuvioThemeTokens.FocusBackground,
            focusRingColor: ring,
            cornerRadius: 12f);

        card.Add(new TextLabel
        {
            Size = new Size(width, 60f),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = NuvioThemeTokens.TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        return card;
    }
}
