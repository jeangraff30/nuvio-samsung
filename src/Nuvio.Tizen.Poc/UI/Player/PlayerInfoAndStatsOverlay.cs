using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Faithful DALi port of NuvioTV Android StreamInfoOverlay.kt:
/// - PlayerOverlayScaffold 3-layer scrim
/// - Bottom-Left 5 uppercase technical sections (FONTE, ARQUIVO, VÍDEO, ÁUDIO, LEGENDA)
/// - Bottom-Right "HUD Debug: Ligado/Desligado" toggle button
/// </summary>
public sealed class PlayerStreamInfoOverlay : View
{
    private readonly TextLabel _sourceValue;
    private readonly TextLabel _fileValue;
    private readonly TextLabel _videoValue;
    private readonly TextLabel _audioValue;
    private readonly TextLabel _subtitleValue;
    private readonly NuvioFocusableCard _debugHudBtn;
    private readonly View _debugDot;
    private readonly TextLabel _debugBtnLabel;

    public event Action? ToggleDebugStatsRequested;

    public PlayerStreamInfoOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        Add(PlayerVisualHelper.CreateOverlayScaffoldBackground());

        Add(new TextLabel
        {
            Position = new Position(96, 190),
            Size = new Size(1200, 72),
            Text = "Informações do Stream",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 44f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center
        });

        _sourceValue = AddSection("FONTE", 288);
        _fileValue = AddSection("ARQUIVO", 422);
        _videoValue = AddSection("VÍDEO", 556);
        _audioValue = AddSection("ÁUDIO", 690);
        _subtitleValue = AddSection("LEGENDA", 824);

        // Bottom-Right HUD Debug Toggle Pill
        _debugHudBtn = new NuvioFocusableCard(
            width: 310f,
            height: 60f,
            normalBackground: new Color(1f, 1f, 1f, 0.12f),
            focusedBackground: Color.White,
            focusRingColor: Color.White,
            cornerRadius: 16f,
            focusedScale: 1.02f)
        {
            Position = new Position(1514, 948)
        };
        _debugDot = new View
        {
            Position = new Position(22, 22),
            Size = new Size(16, 16),
            BackgroundColor = NuvioThemeTokens.TextTertiary,
            CornerRadius = NuvioThemeTokens.UniformRadius(8f)
        };
        _debugHudBtn.Add(_debugDot);

        _debugBtnLabel = new TextLabel
        {
            Position = new Position(50, 0),
            Size = new Size(240, 60),
            Text = "HUD Debug: Desligado",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = Color.White,
            VerticalAlignment = VerticalAlignment.Center
        };
        _debugHudBtn.Add(_debugBtnLabel);
        _debugHudBtn.FocusGained += (_, _) => _debugBtnLabel.TextColor = Color.Black;
        _debugHudBtn.FocusLost += (_, _) => _debugBtnLabel.TextColor = Color.White;
        _debugHudBtn.Activated += (_, _) => ToggleDebugStatsRequested?.Invoke();
        Add(_debugHudBtn);

        Hide();
    }

    public void Open(PlayerTelemetrySnapshot snap, bool debugHudOn)
    {
        UpdateData(snap, debugHudOn);
        Show();
        FocusManager.Instance.SetCurrentFocusView(_debugHudBtn);
    }

    public void UpdateData(PlayerTelemetrySnapshot snap, bool debugHudOn)
    {
        var addon = string.IsNullOrWhiteSpace(snap.StreamAddonName) ? "Direto" : snap.StreamAddonName;
        var streamName = string.IsNullOrWhiteSpace(snap.StreamName) ? snap.RouteLabel : snap.StreamName;
        _sourceValue.Text = $"{addon}  •  {streamName}  •  Engine: {snap.EngineName}  •  Rota: {snap.RouteLabel}";

        var fileName = !string.IsNullOrWhiteSpace(snap.StreamDescription)
            ? snap.StreamDescription.Replace('\n', ' ').Trim()
            : (snap.ResolvedUrl ?? snap.ActiveUrl ?? "-");
        if (fileName.Length > 105) fileName = fileName[..105] + "...";
        _fileValue.Text = $"{fileName}   |   Tamanho: {PlayerVisualHelper.FormatFileSize(snap.FileSizeBytes)}";

        var vBitrate = snap.VideoBitrateKbps > 0 ? $"{snap.VideoBitrateKbps / 1000.0:0.0} Mbps" : (snap.ProxyMbps > 0 ? $"{snap.ProxyMbps:0.0} Mbps (proxy)" : "-");
        var fpsStr = snap.Fps > 0 ? $"{snap.Fps:0.###} fps" : "-";
        _videoValue.Text = $"Codec: {snap.VideoCodec}   |   Resolução: {snap.Resolution}   |   FPS: {fpsStr}   |   Bitrate: {vBitrate}   |   Proporção: {snap.DisplayMode}";

        var sampleStr = snap.AudioSampleRateHz > 0 ? $"{snap.AudioSampleRateHz / 1000.0:0.#} kHz" : "-";
        var aBitrate = snap.AudioBitrateKbps > 0 ? $"{snap.AudioBitrateKbps} kbps" : "-";
        _audioValue.Text = $"Codec: {snap.AudioCodec}   |   Canais: {(snap.AudioChannels > 0 ? $"{snap.AudioChannels} ch" : "-")}   |   Sample Rate: {sampleStr}   |   Bitrate: {aBitrate}   |   Faixa: {snap.AudioTrackLabel}";

        _subtitleValue.Text = $"Ativa: {snap.SubtitleTrackLabel}   |   Formato: {snap.SubtitleFormat}   |   Origem: {snap.SubtitleSource}   |   Atraso: {PlayerVisualHelper.FormatDelayShort(snap.SubtitleDelayMs)}";

        _debugDot.BackgroundColor = debugHudOn ? NuvioThemeTokens.Success : NuvioThemeTokens.TextTertiary;
        _debugBtnLabel.Text = debugHudOn ? "HUD Debug: Ligado" : "HUD Debug: Desligado";
    }

    private TextLabel AddSection(string title, float y)
    {
        Add(new TextLabel
        {
            Position = new Position(96, y),
            Size = new Size(1600, 28),
            Text = title,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 20f,
            TextColor = NuvioThemeTokens.TextTertiary
        });
        var val = new TextLabel
        {
            Position = new Position(96, y + 32),
            Size = new Size(1680, 76),
            Text = "-",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = Color.White,
            MultiLine = true,
            Ellipsis = true
        };
        Add(val);
        return val;
    }
}

/// <summary>
/// Faithful DALi port of NuvioTV Android PlayerDebugStatsOverlay.kt:
/// Compact translucent top-left live stats box (#99000000, 16px radius, polled 1Hz)
/// </summary>
public sealed class PlayerDebugStatsOverlay : View
{
    private readonly TextLabel _statsText;

    public PlayerDebugStatsOverlay()
    {
        Position = new Position(48, 48);
        Size = new Size(560, 286);
        BackgroundColor = new Color(0f, 0f, 0f, 0.65f);
        CornerRadius = NuvioThemeTokens.UniformRadius(16f);
        BorderlineWidth = 1f;
        BorderlineColor = new Color(1f, 1f, 1f, 0.14f);

        _statsText = new TextLabel
        {
            Position = new Position(22, 16),
            Size = new Size(516, 254),
            Text = "Aguardando telemetria...",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 18f,
            TextColor = NuvioThemeTokens.FromHex("#F0F0F0"),
            MultiLine = true
        };
        Add(_statsText);

        Hide();
    }

    public void UpdateStats(PlayerTelemetrySnapshot s)
    {
        if (!Visibility) return;
        long aheadSec = s.BufferedPositionMs > s.PositionMs ? (s.BufferedPositionMs - s.PositionMs) / 1000 : 0;
        double proxyMb = s.ProxyBytesTransferred / (1024.0 * 1024.0);
        _statsText.Text =
            $"engine   {s.EngineName}\n" +
            $"rota     {s.RouteLabel}\n" +
            $"vídeo    {s.VideoCodec} • {s.Resolution} @ {s.Fps:0.##}fps\n" +
            $"áudio    {s.AudioCodec} ({s.AudioChannels}ch) • {(s.AudioSampleRateHz > 0 ? $"{s.AudioSampleRateHz / 1000.0:0.#}kHz" : "-")}\n" +
            $"buffer   {aheadSec}s à frente ({s.BufferingPercent}%)\n" +
            $"proxy    {s.ProxyMbps:0.00} Mbps ({proxyMb:0.0} MB)\n" +
            $"veloc.   {s.PlaybackSpeed:0.##}x  •  aspect: {s.DisplayMode}\n" +
            $"atraso   legenda {PlayerVisualHelper.FormatDelayShort(s.SubtitleDelayMs)}  •  uptime {s.PlaybackUptimeSec}s\n" +
            $"estado   {s.State}{(string.IsNullOrWhiteSpace(s.LastError) ? string.Empty : $"  •  {s.LastError}")}";
    }
}
