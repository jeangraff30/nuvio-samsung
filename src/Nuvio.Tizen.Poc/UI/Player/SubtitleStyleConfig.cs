namespace Nuvio.Tizen.Poc.UI.Player;

public sealed record SubtitleStyleConfig(
    int FontSize,
    string ColorHex,
    float BackgroundAlpha,
    bool Bold,
    bool OutlineEnabled,
    string OutlineColorHex,
    float TextOpacity,
    int BottomOffset,
    bool FilterSdh = false,
    string FontFamilyKey = "sans",
    float ShadowStrength = 1.0f);
