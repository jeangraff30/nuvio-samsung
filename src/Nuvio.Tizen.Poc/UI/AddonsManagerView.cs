using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Server;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Nuvio TV (tvOS 18) styled Addons Manager matching SettingsView:
/// - Matte slate-lavender background (#54566B -> #404254)
/// - Rounded Nuvio TV action pills turning crisp white on focus
/// - Clean padded addon rows with priority reorder (↑/↓) & remove controls
/// </summary>
public sealed class AddonsManagerView : View
{
    private readonly NuvioFocusableCard _syncBtn;
    private readonly NuvioFocusableCard _addCinemetaBtn;
    private readonly NuvioFocusableCard _addOpenSubsBtn;
    private readonly TextLabel _subHeader;
    private readonly TextLabel _statusLabel;
    private readonly NuvioVerticalList _list;
    private readonly List<(NuvioFocusableCard UpBtn, NuvioFocusableCard DownBtn, NuvioFocusableCard RemoveBtn)> _rowActionButtons = new();
    private View? _topNavReturnTarget;

    public event Action? SyncAddonsRequested;
    public event Action<string>? QuickAddAddonRequested;
    public event Action<string, int>? MoveAddonRequested;
    public event Action<string>? RemoveAddonRequested;

    public AddonsManagerView(LanServerStateSnapshot initialLanState)
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        NuvioUiComponents.ApplyAppPageBackground(this);
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        _subHeader = new TextLabel
        {
            Position = new Position(104, 108),
            Size = new Size(1712, 32),
            Text = string.Empty,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_subHeader, "bold");
        Add(_subHeader);
        UpdateLanState(initialLanState);

        var actionsRow = new View
        {
            Position = new Position(104, 152),
            Size = new Size(1712, 68),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(18, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Add(actionsRow);

        _syncBtn = CreateNuvioPill("Puxar da Conta Nuvio", 280f, () => SyncAddonsRequested?.Invoke());
        _addCinemetaBtn = CreateNuvioPill("+ Cinemeta Padrão", 240f, () => QuickAddAddonRequested?.Invoke("https://v3-cinemeta.strem.io"));
        _addOpenSubsBtn = CreateNuvioPill("+ OpenSubtitles v3", 240f, () => QuickAddAddonRequested?.Invoke("https://opensubtitles-v3.strem.io"));

        actionsRow.Add(_syncBtn);
        actionsRow.Add(_addCinemetaBtn);
        actionsRow.Add(_addOpenSubsBtn);

        _syncBtn.RightFocusableView = _addCinemetaBtn;
        _addCinemetaBtn.LeftFocusableView = _syncBtn;
        _addCinemetaBtn.RightFocusableView = _addOpenSubsBtn;
        _addOpenSubsBtn.LeftFocusableView = _addCinemetaBtn;

        _statusLabel = new TextLabel
        {
            Position = new Position(104, 232),
            Size = new Size(1712, 28),
            Text = L.T("addons.loading"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.70f)
        };
        NuvioUiComponents.ApplyFontWeight(_statusLabel, "bold");
        Add(_statusLabel);

        _list = new NuvioVerticalList(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight - 274f, gap: 6f)
        {
            Position = new Position(0, 274)
        };
        Add(_list);
    }

    public void UpdateLanState(LanServerStateSnapshot state)
    {
        _subHeader.Text = state.IsRunning
            ? L.F("addons.subtitle_active", state.BaseUrl, state.FormattedPin)
            : L.T("addons.subtitle_off");
    }

    public View GetPrimaryFocusView() =>
        _rowActionButtons.Count > 0 ? _rowActionButtons[0].UpBtn : _syncBtn;

    public void BindTopExitView(View? topNav)
    {
        _topNavReturnTarget = topNav;
        _syncBtn.UpFocusableView = topNav;
        _addCinemetaBtn.UpFocusableView = topNav;
        _addOpenSubsBtn.UpFocusableView = topNav;
    }

    public void SetStatus(string status) => _statusLabel.Text = status;

    public void BindAddons(AppPersistedState state, IReadOnlyList<AddonManifest> manifests)
    {
        _list.ClearEntries();
        _rowActionButtons.Clear();

        _statusLabel.Text = $"{state.AddonUrls.Count} addons instalados · a ordem define a prioridade na Home e nas fontes";

        for (int i = 0; i < state.AddonUrls.Count; i++)
        {
            var url = state.AddonUrls[i];
            state.AddonNames.TryGetValue(url, out var knownName);
            var manifest = manifests.FirstOrDefault(m => string.Equals(m.BaseUrl, url, StringComparison.OrdinalIgnoreCase));
            var displayName = manifest?.Name ?? knownName ?? url;

            var badges = new List<string>();
            if (manifest is not null)
            {
                if (manifest.Catalogs.Count > 0) badges.Add($"{manifest.Catalogs.Count} catálogos");
                if (manifest.Resources.Contains("stream", StringComparer.OrdinalIgnoreCase)) badges.Add("Streams");
                if (manifest.Resources.Contains("meta", StringComparer.OrdinalIgnoreCase)) badges.Add("Meta");
                if (manifest.Resources.Contains("subtitles", StringComparer.OrdinalIgnoreCase)) badges.Add("Legendas");
            }
            else
            {
                badges.Add("Sem manifest");
            }

            var holder = new View
            {
                Size = new Size(NuvioThemeTokens.ViewportWidth, 108f),
                BackgroundColor = Color.Transparent
            };

            var row = new View
            {
                Position = new Position(104, 10),
                Size = new Size(1712, 88),
                BackgroundColor = NuvioUiComponents.SettingsPillNormalBg,
                CornerRadius = NuvioThemeTokens.UniformRadius(24f)
            };
            holder.Add(row);

            var titleLbl = new TextLabel
            {
                Position = new Position(28, 14),
                Size = new Size(1240, 32),
                Text = $"{i + 1}.  {displayName}   ·   {string.Join(" · ", badges)}",
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 22f,
                TextColor = Color.White,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
            row.Add(titleLbl);

            var urlLbl = new TextLabel
            {
                Position = new Position(28, 48),
                Size = new Size(1240, 26),
                Text = url,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 17f,
                TextColor = new Color(1f, 1f, 1f, 0.72f),
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(urlLbl, "bold");
            row.Add(urlLbl);

            var capturedUrl = url;
            var upBtn = CreateMiniNuvioButton("↑", 1320f, 18f, 84f, () => MoveAddonRequested?.Invoke(capturedUrl, -1));
            var downBtn = CreateMiniNuvioButton("↓", 1416f, 18f, 84f, () => MoveAddonRequested?.Invoke(capturedUrl, +1));
            var removeBtn = CreateMiniNuvioButton("Remover", 1516f, 18f, 168f, () => RemoveAddonRequested?.Invoke(capturedUrl), destructive: true);

            upBtn.RightFocusableView = downBtn;
            downBtn.LeftFocusableView = upBtn;
            downBtn.RightFocusableView = removeBtn;
            removeBtn.LeftFocusableView = downBtn;

            row.Add(upBtn);
            row.Add(downBtn);
            row.Add(removeBtn);

            _rowActionButtons.Add((upBtn, downBtn, removeBtn));
            _list.AddEntry(holder, 108f, upBtn, downBtn, removeBtn);
        }

        for (int i = 0; i < _rowActionButtons.Count; i++)
        {
            var cur = _rowActionButtons[i];
            if (i == 0)
            {
                cur.UpBtn.UpFocusableView = _syncBtn;
                cur.DownBtn.UpFocusableView = _addCinemetaBtn;
                cur.RemoveBtn.UpFocusableView = _addOpenSubsBtn;
                _syncBtn.DownFocusableView = cur.UpBtn;
                _addCinemetaBtn.DownFocusableView = cur.DownBtn;
                _addOpenSubsBtn.DownFocusableView = cur.RemoveBtn;
            }
            else
            {
                var prev = _rowActionButtons[i - 1];
                cur.UpBtn.UpFocusableView = prev.UpBtn;
                cur.DownBtn.UpFocusableView = prev.DownBtn;
                cur.RemoveBtn.UpFocusableView = prev.RemoveBtn;
            }

            if (i + 1 < _rowActionButtons.Count)
            {
                var next = _rowActionButtons[i + 1];
                cur.UpBtn.DownFocusableView = next.UpBtn;
                cur.DownBtn.DownFocusableView = next.DownBtn;
                cur.RemoveBtn.DownFocusableView = next.RemoveBtn;
            }
        }
    }

    private static NuvioFocusableCard CreateNuvioPill(string text, float width, Action onClick)
    {
        var btn = new NuvioFocusableCard(
            width: width, height: 52f,
            normalBackground: NuvioUiComponents.SettingsPillNormalBg,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: 26f, focusedScale: 1.05f, borderless: true, enableDepthShadow: false);
        var lbl = new TextLabel
        {
            Size = new Size(width, 52),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => lbl.TextColor = NuvioThemeTokens.FromHex("#1C1C1E");
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;
        btn.Activated += (_, _) => onClick();
        return btn;
    }

    private static NuvioFocusableCard CreateMiniNuvioButton(string text, float x, float y, float width, Action onClick, bool destructive = false)
    {
        var normalBg = destructive
            ? NuvioThemeTokens.FromHex("#B83B48", 0.72f)
            : new Color(1f, 1f, 1f, 0.16f);
        var focusedBg = destructive
            ? NuvioThemeTokens.FromHex("#FF453A")
            : NuvioThemeTokens.FromHex("#F2F2F7");

        var btn = new NuvioFocusableCard(
            width: width, height: 52f,
            normalBackground: normalBg,
            focusedBackground: focusedBg,
            focusRingColor: Color.Transparent,
            cornerRadius: 26f, focusedScale: 1.06f, borderless: true, enableDepthShadow: false)
        {
            Position = new Position(x, y)
        };
        var lbl = new TextLabel
        {
            Size = new Size(width, 52),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => lbl.TextColor = destructive ? Color.White : NuvioThemeTokens.FromHex("#1C1C1E");
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;
        btn.Activated += (_, _) => onClick();
        return btn;
    }
}
