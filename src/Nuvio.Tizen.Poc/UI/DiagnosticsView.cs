using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-bleed 1920x1080 Nuvio TV Settings-styled Diagnostic tools screen matching SettingsView:
/// - Matte slate-lavender vertical gradient (#54566B -> #404254)
/// - Shadowless bold white-on-focus pills & clean frosted info cards
/// </summary>
public sealed class DiagnosticsView : View
{
    public const string SampleMp4Url = "https://commondatastorage.googleapis.com/gtv-videos-bucket/sample/BigBuckBunny.mp4";
    public const string SampleHlsUrl = "https://test-streams.mux.dev/x36xhzz/x36xhzz.m3u8";

    private readonly NuvioFocusableCard _backButton;
    private readonly TextLabel _statusBanner;
    private readonly TextLabel _remoteDiagLabel;
    private readonly TextLabel _playerDiagLabel;
    private readonly NuvioFocusableCard _firstAction;
    private readonly LocalStreamProxy _proxy;

    public event Action? BackRequested;

    public DiagnosticsView(
        LocalStreamProxy proxy,
        string lanUrl,
        string tizenVersion,
        Action<StreamPlaybackRequest> onPlaySample,
        Action onReplaySplash)
    {
        _proxy = proxy;
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.FromHex("#4B4D61");
        ClippingMode = ClippingModeType.ClipToBoundingBox;

        Add(PlayerVisualHelper.CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, NuvioThemeTokens.FromHex("#54566B")),
            (0.55f, NuvioThemeTokens.FromHex("#4A4C5F")),
            (1.0f, NuvioThemeTokens.FromHex("#404254"))));

        _backButton = CreatePillButton(L.T("common.back"), 184f, 54f, () => BackRequested?.Invoke());
        _backButton.Position = new Position(86, 48);
        Add(_backButton);

        var titleLbl = new TextLabel
        {
            Position = new Position(296, 48),
            Size = new Size(1538, 54),
            Text = L.F("diagnostics.title", tizenVersion),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 36f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        Add(titleLbl);

        var lanLbl = new TextLabel
        {
            Position = new Position(86, 118),
            Size = new Size(1748, 34),
            Text = $"Painel LAN: {lanUrl}   ·   LocalStreamProxy: {proxy.BaseUrl}",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(lanLbl, "bold");
        Add(lanLbl);

        _statusBanner = new TextLabel
        {
            Position = new Position(86, 156),
            Size = new Size(1748, 32),
            Text = L.T("diagnostics.subtitle"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = new Color(1f, 1f, 1f, 0.78f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(_statusBanner, "bold");
        Add(_statusBanner);

        var actionsRow = new View
        {
            Position = new Position(86, 206),
            Size = new Size(1748, 108),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(20, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Add(actionsRow);

        _firstAction = CreateActionCard("Sample MP4 Direto", "Big Buck Bunny 1080p (HW)", () =>
            onPlaySample(new StreamPlaybackRequest { Title = "Big Buck Bunny 1080p", Url = SampleMp4Url, UseProxy = false }));
        var hlsCard = CreateActionCard("HLS via LocalProxy", "127.0.0.1 + ArrayPool", () =>
            onPlaySample(new StreamPlaybackRequest
            {
                Title = "Sample HLS via Proxy",
                Url = SampleHlsUrl,
                UseProxy = true,
                Headers = new Dictionary<string, string> { ["X-Nuvio-Test"] = "Tizen9" }
            }));
        var lottieCard = CreateActionCard("Replay Splash Lottie", "Testar res/splash.json", onReplaySplash);

        actionsRow.Add(_firstAction);
        actionsRow.Add(hlsCard);
        actionsRow.Add(lottieCard);

        _backButton.DownFocusableView = _firstAction;
        _firstAction.UpFocusableView = _backButton;
        _firstAction.RightFocusableView = hlsCard;
        _firstAction.DownFocusableView = _firstAction;
        hlsCard.LeftFocusableView = _firstAction;
        hlsCard.UpFocusableView = _backButton;
        hlsCard.RightFocusableView = lottieCard;
        hlsCard.DownFocusableView = hlsCard;
        lottieCard.LeftFocusableView = hlsCard;
        lottieCard.UpFocusableView = _backButton;
        lottieCard.RightFocusableView = lottieCard;
        lottieCard.DownFocusableView = lottieCard;

        var remoteBox = new View
        {
            Position = new Position(86, 336),
            Size = new Size(860, 684),
            BackgroundColor = NuvioThemeTokens.FromHex("#737690", 0.42f),
            CornerRadius = NuvioThemeTokens.UniformRadius(28f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        Add(remoteBox);

        var remoteTitle = new TextLabel
        {
            Position = new Position(28, 22),
            Size = new Size(804, 34),
            Text = L.T("diagnostics.remote_title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = Color.White
        };
        NuvioUiComponents.ApplyFontWeight(remoteTitle, "bold");
        remoteBox.Add(remoteTitle);

        _remoteDiagLabel = new TextLabel
        {
            Position = new Position(28, 70),
            Size = new Size(804, 588),
            Text = L.T("diagnostics.waiting_keys"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.84f),
            MultiLine = true
        };
        NuvioUiComponents.ApplyFontWeight(_remoteDiagLabel, "bold");
        remoteBox.Add(_remoteDiagLabel);

        var playerBox = new View
        {
            Position = new Position(974, 336),
            Size = new Size(860, 684),
            BackgroundColor = NuvioThemeTokens.FromHex("#737690", 0.42f),
            CornerRadius = NuvioThemeTokens.UniformRadius(28f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        Add(playerBox);

        var playerTitle = new TextLabel
        {
            Position = new Position(28, 22),
            Size = new Size(804, 34),
            Text = L.T("diagnostics.telemetry_title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = Color.White
        };
        NuvioUiComponents.ApplyFontWeight(playerTitle, "bold");
        playerBox.Add(playerTitle);

        _playerDiagLabel = new TextLabel
        {
            Position = new Position(28, 70),
            Size = new Size(804, 588),
            Text = L.T("diagnostics.waiting_stream"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = new Color(1f, 1f, 1f, 0.84f),
            MultiLine = true
        };
        NuvioUiComponents.ApplyFontWeight(_playerDiagLabel, "bold");
        playerBox.Add(_playerDiagLabel);
    }

    public View GetPrimaryFocusView() => _firstAction;

    public void BindTopExitView(View? topNav) => _backButton.UpFocusableView = topNav ?? _backButton;

    public void SetStatus(string msg) => _statusBanner.Text = msg;

    public void UpdateKeys(IEnumerable<RemoteKeyRecord> keys)
    {
        var lines = keys.Take(12).Select(k =>
            $"{k.KeyName}  [{k.State}]  {(k.IsLongPress ? $"LONG {k.HeldMs}ms" : $"{k.HeldMs}ms")}");
        _remoteDiagLabel.Text = string.Join("\n", lines);
    }

    public void UpdateTelemetry(PlayerTelemetrySnapshot s)
    {
        var mb = s.ProxyBytesTransferred / (1024.0 * 1024.0);
        _playerDiagLabel.Text =
            $"Estado: {s.State}\n" +
            $"Vídeo: {s.VideoCodec} ({s.Resolution}) @ {s.Fps:0.##}fps\n" +
            $"Áudio: {s.AudioCodec} ({s.AudioChannels}ch) — {s.AudioTrackLabel}\n" +
            $"Legenda: {s.SubtitleTrackLabel}\n" +
            $"Proxy: {_proxy.BaseUrl}\n" +
            $"Throughput: {s.ProxyMbps:0.00} Mbps ({mb:0.00} MB)\n" +
            $"URL Resolvida: {s.ResolvedUrl ?? s.ActiveUrl ?? "-"}\n" +
            $"Erro: {s.LastError ?? "Nenhum"}";
    }

    private static NuvioFocusableCard CreatePillButton(string text, float width, float height, Action onActivated)
    {
        var btn = new NuvioFocusableCard(
            width: width, height: height,
            normalBackground: NuvioThemeTokens.FromHex("#737690", 0.56f),
            focusedBackground: NuvioThemeTokens.FromHex("#F2F2F7"),
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.04f,
            borderless: true,
            enableDepthShadow: false);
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
        NuvioUiComponents.ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);
        btn.FocusGained += (_, _) => lbl.TextColor = NuvioThemeTokens.FromHex("#1C1C1E");
        btn.FocusLost += (_, _) => lbl.TextColor = Color.White;
        btn.Activated += (_, _) => onActivated();
        return btn;
    }

    private static NuvioFocusableCard CreateActionCard(string title, string sub, Action onActivated)
    {
        var card = new NuvioFocusableCard(
            width: 440f, height: 96f,
            normalBackground: NuvioThemeTokens.FromHex("#737690", 0.56f),
            focusedBackground: NuvioThemeTokens.FromHex("#F2F2F7"),
            focusRingColor: Color.Transparent,
            cornerRadius: 24f,
            focusedScale: 1.04f,
            borderless: true,
            enableDepthShadow: false);

        var titleLbl = new TextLabel
        {
            Position = new Position(24, 16),
            Size = new Size(392, 34),
            Text = title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 23f,
            TextColor = Color.White,
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(titleLbl, "bold");
        card.Add(titleLbl);

        var subLbl = new TextLabel
        {
            Position = new Position(24, 52),
            Size = new Size(392, 28),
            Text = sub,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = new Color(1f, 1f, 1f, 0.76f),
            Ellipsis = true
        };
        NuvioUiComponents.ApplyFontWeight(subLbl, "bold");
        card.Add(subLbl);

        card.FocusGained += (_, _) =>
        {
            titleLbl.TextColor = NuvioThemeTokens.FromHex("#1C1C1E");
            subLbl.TextColor = NuvioThemeTokens.FromHex("#48484A");
        };
        card.FocusLost += (_, _) =>
        {
            titleLbl.TextColor = Color.White;
            subLbl.TextColor = new Color(1f, 1f, 1f, 0.76f);
        };
        card.Activated += (_, _) => onActivated();
        return card;
    }
}
