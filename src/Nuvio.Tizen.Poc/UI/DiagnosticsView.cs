using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Full-width diagnostic tools screen (sample MP4/HLS streams, Lottie replay,
/// Samsung Smart Remote key monitor, and LocalStreamProxy metrics).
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
        Size = new Size(1920, 1004);
        Position = new Position(0, 0);
        BackgroundColor = NuvioThemeTokens.Background;

        _backButton = new NuvioFocusableCard(160f, 52f, NuvioThemeTokens.SurfaceVariant, NuvioThemeTokens.FocusBackground, NuvioThemeTokens.FocusRing, 12f)
        {
            Position = new Position(56, 12)
        };
        _backButton.Add(new TextLabel
        {
            Size = new Size(160, 52),
            Text = L.T("common.back"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = NuvioThemeTokens.TextPrimary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        _backButton.Activated += (_, _) => BackRequested?.Invoke();
        Add(_backButton);

        Add(new TextLabel
        {
            Position = new Position(236, 14),
            Size = new Size(1628, 46),
            Text = L.F("diagnostics.title", tizenVersion),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 34f,
            TextColor = NuvioThemeTokens.TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        });

        Add(new TextLabel
        {
            Position = new Position(56, 76),
            Size = new Size(1808, 34),
            Text = $"Painel LAN (celular/PC): {lanUrl}   •   LocalStreamProxy: {proxy.BaseUrl}",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 22f,
            TextColor = NuvioThemeTokens.AccentOcean
        });

        _statusBanner = new TextLabel
        {
            Position = new Position(56, 114),
            Size = new Size(1808, 32),
            Text = "Use os testes abaixo para validar decodificação Hardware AVPlay, Proxy 127.0.0.1, Lottie e Controle Remoto.",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = NuvioThemeTokens.TextSecondary
        };
        Add(_statusBanner);

        var actionsRow = new View
        {
            Position = new Position(56, 162),
            Size = new Size(1808, 120),
            Layout = new LinearLayout
            {
                LinearOrientation = LinearLayout.Orientation.Horizontal,
                CellPadding = new Size2D(20, 0),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Add(actionsRow);

        _firstAction = CreateActionCard("▶ Sample MP4 Direto", "Big Buck Bunny 1080p (HW)", () =>
            onPlaySample(new StreamPlaybackRequest { Title = "Big Buck Bunny 1080p", Url = SampleMp4Url, UseProxy = false }));
        var hlsCard = CreateActionCard("▶ HLS via LocalProxy", "127.0.0.1 + ArrayPool", () =>
            onPlaySample(new StreamPlaybackRequest
            {
                Title = "Sample HLS via Proxy",
                Url = SampleHlsUrl,
                UseProxy = true,
                Headers = new Dictionary<string, string> { ["X-Nuvio-Test"] = "Tizen9" }
            }));
        var lottieCard = CreateActionCard("✨ Replay Lottie", "Testar res/splash.json", onReplaySplash);

        actionsRow.Add(_firstAction);
        actionsRow.Add(hlsCard);
        actionsRow.Add(lottieCard);

        _backButton.DownFocusableView = _firstAction;
        _firstAction.UpFocusableView = _backButton;
        _firstAction.RightFocusableView = hlsCard;
        hlsCard.LeftFocusableView = _firstAction;
        hlsCard.UpFocusableView = _backButton;
        hlsCard.RightFocusableView = lottieCard;
        lottieCard.LeftFocusableView = hlsCard;
        lottieCard.UpFocusableView = _backButton;

        var remoteBox = new View
        {
            Position = new Position(56, 304),
            Size = new Size(888, 676),
            BackgroundColor = NuvioThemeTokens.Surface,
            CornerRadius = NuvioThemeTokens.UniformRadius(16f),
            BorderlineWidth = 1f,
            BorderlineColor = NuvioThemeTokens.Border
        };
        Add(remoteBox);

        remoteBox.Add(new TextLabel
        {
            Position = new Position(24, 20),
            Size = new Size(840, 34),
            Text = L.T("diagnostics.remote_title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = NuvioThemeTokens.AccentOcean
        });

        _remoteDiagLabel = new TextLabel
        {
            Position = new Position(24, 68),
            Size = new Size(840, 584),
            Text = L.T("diagnostics.waiting_keys"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = NuvioThemeTokens.TextSecondary,
            MultiLine = true
        };
        remoteBox.Add(_remoteDiagLabel);

        var playerBox = new View
        {
            Position = new Position(976, 304),
            Size = new Size(888, 676),
            BackgroundColor = NuvioThemeTokens.Surface,
            CornerRadius = NuvioThemeTokens.UniformRadius(16f),
            BorderlineWidth = 1f,
            BorderlineColor = NuvioThemeTokens.Border
        };
        Add(playerBox);

        playerBox.Add(new TextLabel
        {
            Position = new Position(24, 20),
            Size = new Size(840, 34),
            Text = L.T("diagnostics.telemetry_title"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = NuvioThemeTokens.AccentOcean
        });

        _playerDiagLabel = new TextLabel
        {
            Position = new Position(24, 68),
            Size = new Size(840, 584),
            Text = L.T("diagnostics.waiting_stream"),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = NuvioThemeTokens.TextSecondary,
            MultiLine = true
        };
        playerBox.Add(_playerDiagLabel);
    }

    public View GetPrimaryFocusView() => _firstAction;

    public void BindTopExitView(View? topNav) => _backButton.UpFocusableView = topNav;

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

    private static NuvioFocusableCard CreateActionCard(string title, string sub, Action onActivated)
    {
        var card = new NuvioFocusableCard(440f, 108f, NuvioThemeTokens.BackgroundCard, NuvioThemeTokens.AccentOceanMuted, NuvioThemeTokens.AccentOcean, 14f);
        card.Add(new TextLabel
        {
            Position = new Position(20, 18),
            Size = new Size(400, 36),
            Text = title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = NuvioThemeTokens.TextPrimary,
            Ellipsis = true
        });
        card.Add(new TextLabel
        {
            Position = new Position(20, 58),
            Size = new Size(400, 30),
            Text = sub,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = NuvioThemeTokens.TextSecondary,
            Ellipsis = true
        });
        card.Activated += (_, _) => onActivated();
        return card;
    }
}
