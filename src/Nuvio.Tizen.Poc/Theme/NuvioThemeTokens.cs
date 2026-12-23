using System.Globalization;
using Tizen.NUI;

namespace Nuvio.Tizen.Poc.Theme;

/// <summary>
/// Nuvio TV Color System & Design Tokens scaled for a 1920x1080 Samsung Tizen 9/10 TV viewport.
/// Strictly adheres to the Nuvio TV palette:
///   background=#121212, secondary=#1C1C1E, surface=#232323, primary=#000000, border=#3A3A3C,
///   accent/textPrimary=#FFFFFF, textSecondary=#A1A1A6, textMuted=#636366,
///   info=#64D2FF, success=#30D158, warning=#FFD60A, error=#FF453A.
/// </summary>
public static class NuvioThemeTokens
{
    public const int ViewportWidth = 1920;
    public const int ViewportHeight = 1080;

    // Official Nuvio TV Color System Tokens
    public static readonly Color Primary = FromHex("#000000");             // Nuvio TV Black
    public static readonly Color Secondary = FromHex("#1C1C1E");           // Nuvio TV Charcoal
    public static readonly Color Background = FromHex("#121212");          // Nuvio TV Deep Gray
    public static readonly Color SlateBackgroundTop = FromHex("#313644");  // Cool Slate Gray Top
    public static readonly Color SlateBackground = FromHex("#2B303D");     // Cool Slate Gray Base (tvOS catalog bg)
    public static readonly Color SlateBackgroundBottom = FromHex("#232733"); // Cool Slate Gray Bottom
    public static readonly Color Surface = FromHex("#232323");             // Nuvio TV Surface Gray
    public static readonly Color Border = FromHex("#3A3A3C");              // Nuvio TV Border Gray
    public static readonly Color Accent = FromHex("#FFFFFF");              // Nuvio TV White

    public static readonly Color TextPrimary = FromHex("#FFFFFF");         // Nuvio TV Text White
    public static readonly Color TextSecondary = FromHex("#A1A1A6");       // Nuvio TV Text Gray
    public static readonly Color TextMuted = FromHex("#636366");           // Nuvio TV Muted Gray
    public static readonly Color TextTertiary = TextMuted;

    public static readonly Color Info = FromHex("#64D2FF");                // Nuvio TV Info Blue
    public static readonly Color Success = FromHex("#30D158");             // Nuvio TV Success Green
    public static readonly Color Warning = FromHex("#FFD60A");             // Nuvio TV Warning Yellow
    public static readonly Color Error = FromHex("#FF453A");               // Nuvio TV Error Red

    // Semantic surface aliases strictly derived from the Nuvio TV palette
    public static readonly Color BackgroundElevated = Secondary;           // #1C1C1E
    public static readonly Color BackgroundCard = Surface;                 // #232323
    public static readonly Color SurfaceVariant = Secondary;               // #1C1C1E
    public static readonly Color PanelGlass = FromHex("#1C1C1E", 0.78f);   // Charcoal glass
    public static readonly Color PanelSolid = FromHex("#1C1C1E", 0.96f);   // Solid charcoal
    public static readonly Color ScrimDark = FromHex("#000000", 0.78f);    // Primary black scrim
    public static readonly Color FocusRing = Accent;                       // #FFFFFF
    public static readonly Color FocusBackground = FromHex("#3A3A3C");     // Border Gray highlight

    // Semantic accent aliases (always inside Nuvio TV Color System)
    public static Color AccentOcean = Info;                                // #64D2FF
    public static Color AccentOceanMuted = Secondary;                      // #1C1C1E

    // Component dimensions (1920x1080 TV layout)
    public const float SidebarWidth = 264f;
    public const float SidebarCornerRadius = 28f;
    public const float CardCornerRadius = 18f;
    public const float PosterCardWidth = 216f;
    public const float PosterCardHeight = 324f;
    public const float ActionCardWidth = 340f;
    public const float ActionCardHeight = 116f;
    public const float FocusedScale = 1.04f;
    public const float FocusedBorderWidth = 3f;

    public const string PrimaryFontFamily = "Inter";

    public static void ApplyAccentTheme(string? themeName)
    {
        // Keep accent strictly within the approved Nuvio TV Color System
        AccentOcean = (themeName ?? "ocean").Trim().ToLowerInvariant() switch
        {
            "crimson" => Error,     // #FF453A
            "emerald" => Success,   // #30D158
            "violet" => Accent,     // #FFFFFF
            _ => Info               // #64D2FF
        };
        AccentOceanMuted = Secondary;
    }

    public static Vector4 UniformRadius(float radius) => new(radius, radius, radius, radius);
    public static Vector4 TopRadius(float radius) => new(radius, radius, 0f, 0f);
    public static Vector4 BottomRadius(float radius) => new(0f, 0f, radius, radius);

    public static Color FromHex(string hex, float alpha = 1f)
    {
        var span = hex.AsSpan().TrimStart('#');
        if (span.Length == 6)
        {
            byte r = byte.Parse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte g = byte.Parse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte b = byte.Parse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new Color(r / 255f, g / 255f, b / 255f, alpha);
        }
        if (span.Length == 8)
        {
            byte a = byte.Parse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte r = byte.Parse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte g = byte.Parse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte b = byte.Parse(span[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new Color(r / 255f, g / 255f, b / 255f, (a / 255f) * alpha);
        }
        return Color.White;
    }
}
