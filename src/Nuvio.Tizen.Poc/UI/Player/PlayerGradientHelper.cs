using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Shared visual helpers matching NuvioTV Android Player tokens (scaled 2x from 960x540dp to 1920x1080px):
/// - True DALi GPU GradientVisual scrims (PlayerOverlayScaffold 3-layer scrim, HUD top/bottom scrims)
/// - Exact circular 96x96px ControlButton (Transparent+White icon unfocused -> White+Black icon focused)
/// - Media badge chips & formatting utilities
/// </summary>
public static class PlayerVisualHelper
{
    public static readonly Color PanelElevated = NuvioThemeTokens.FromHex("#1A1A1A");
    public static readonly Color CardSurface = NuvioThemeTokens.FromHex("#242424");
    public static readonly Color SurfaceVariant = NuvioThemeTokens.FromHex("#2D2D2D");
    public static readonly Color BorderSubtle = NuvioThemeTokens.FromHex("#333333");

    public static View CreateVerticalGradient(float x, float y, float w, float h, params (float Offset, Color Color)[] stops)
        => CreateVerticalGradient(x, y, w, h, cornerRadius: null, stops);

    public static View CreateVerticalGradient(float x, float y, float w, float h, Vector4? cornerRadius, params (float Offset, Color Color)[] stops)
    {
        var view = new View
        {
            Position = new Position(x, y),
            Size = new Size(w, h),
            BackgroundColor = Color.Transparent
        };
        ApplyLinearGradient(view, new Vector2(0f, -0.5f), new Vector2(0f, 0.5f), cornerRadius, stops);
        return view;
    }

    public static View CreateHorizontalGradient(float x, float y, float w, float h, params (float Offset, Color Color)[] stops)
    {
        var view = new View
        {
            Position = new Position(x, y),
            Size = new Size(w, h),
            BackgroundColor = Color.Transparent
        };
        ApplyLinearGradient(view, new Vector2(-0.5f, 0f), new Vector2(0.5f, 0f), null, stops);
        return view;
    }

    public static void ApplyLinearGradient(View target, Vector2 start, Vector2 end, params (float Offset, Color Color)[] stops)
        => ApplyLinearGradient(target, start, end, null, stops);

    public static void ApplyLinearGradient(View target, Vector2 start, Vector2 end, Vector4? cornerRadius, params (float Offset, Color Color)[] stops)
    {
        try
        {
            var offsetArr = new PropertyArray();
            var colorArr = new PropertyArray();
            foreach (var (offset, col) in stops)
            {
                offsetArr.PushBack(new PropertyValue(offset));
                colorArr.PushBack(new PropertyValue(new Vector4(col.R, col.G, col.B, col.A)));
            }

            var gv = new GradientVisual
            {
                StartPosition = start,
                EndPosition = end,
                StopOffset = offsetArr,
                StopColor = colorArr,
                Units = GradientVisualUnitsType.ObjectBoundingBox
            };
            // Apply CornerRadius directly on GradientVisual BEFORE OutputVisualMap so Tizen 9 (API 12)
            // never corrupts or hides the gradient shader!
            if (cornerRadius is not null)
            {
                gv.CornerRadiusPolicy = VisualTransformPolicyType.Absolute;
                gv.CornerRadius = cornerRadius;
            }
            target.Background = gv.OutputVisualMap;
        }
        catch
        {
            if (stops.Length > 0)
            {
                target.BackgroundColor = stops[stops.Length / 2].Color;
                if (cornerRadius is not null)
                {
                    target.CornerRadiusPolicy = VisualTransformPolicyType.Absolute;
                    target.CornerRadius = cornerRadius;
                }
            }
        }
    }

    /// <summary>
    /// Exact 3-layer scrim from Android PlayerOverlayScaffold.kt:
    /// 1) Horizontal #000000@0.88 -> Transparent
    /// 2) Flat #000000@0.34
    /// 3) Vertical 0.0:0.60 -> 0.3:0.40 -> 0.6:0.20 -> 1.0:0.0
    /// </summary>
    public static View CreateOverlayScaffoldBackground()
    {
        var container = new View
        {
            Position = new Position(0, 0),
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            BackgroundColor = new Color(0f, 0f, 0f, 0.34f)
        };

        container.Add(CreateHorizontalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, new Color(0f, 0f, 0f, 0.88f)),
            (0.55f, new Color(0f, 0f, 0f, 0.42f)),
            (1.0f, new Color(0f, 0f, 0f, 0.0f))));

        container.Add(CreateVerticalGradient(
            0f, 0f, NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight,
            (0.0f, new Color(0f, 0f, 0f, 0.60f)),
            (0.30f, new Color(0f, 0f, 0f, 0.40f)),
            (0.60f, new Color(0f, 0f, 0f, 0.20f)),
            (1.0f, new Color(0f, 0f, 0f, 0.0f))));

        return container;
    }

    public static View CreateBadgeChip(string text, Color? bg = null, Color? fg = null, Color? border = null)
    {
        float width = Math.Clamp(text.Length * 13f + 26f, 56f, 220f);
        var chip = new View
        {
            Size = new Size(width, 36f),
            BackgroundColor = bg ?? NuvioThemeTokens.FromHex("#0A0C0C", 0.86f),
            CornerRadius = NuvioThemeTokens.UniformRadius(10f),
            BorderlineWidth = 1f,
            BorderlineColor = border ?? new Color(1f, 1f, 1f, 0.16f)
        };
        chip.Add(new TextLabel
        {
            Size = new Size(width, 36f),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 19f,
            TextColor = fg ?? Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        return chip;
    }

    public static List<(string Label, Color? Bg, Color? Fg)> ExtractMediaBadges(
        StreamPlaybackRequest? req,
        PlayerTelemetrySnapshot? snap)
    {
        var list = new List<(string, Color?, Color?)>();
        var raw = $"{req?.StreamName} {req?.StreamDescription} {req?.Title} {snap?.VideoCodec} {snap?.AudioCodec} {snap?.Resolution}".ToUpperInvariant();

        if (raw.Contains("2160") || raw.Contains("4K") || raw.Contains("UHD") || raw.Contains("3840X"))
            list.Add(("4K UHD", NuvioThemeTokens.FromHex("#1A2736", 0.92f), NuvioThemeTokens.FromHex("#38BDF8")));
        else if (raw.Contains("1080") || raw.Contains("1920X"))
            list.Add(("1080P", null, null));
        else if (raw.Contains("720") || raw.Contains("1280X"))
            list.Add(("720P", null, null));

        if (raw.Contains("DOLBY VISION") || raw.Contains("DV ") || raw.Contains(".DV.") || raw.Contains("DOVI"))
            list.Add(("Dolby Vision", NuvioThemeTokens.FromHex("#2A1B3D", 0.92f), NuvioThemeTokens.FromHex("#C084FC")));
        else if (raw.Contains("HDR10+"))
            list.Add(("HDR10+", NuvioThemeTokens.FromHex("#33240F", 0.92f), NuvioThemeTokens.FromHex("#FBBF24")));
        else if (raw.Contains("HDR"))
            list.Add(("HDR10", NuvioThemeTokens.FromHex("#33240F", 0.92f), NuvioThemeTokens.FromHex("#FBBF24")));

        if (raw.Contains("HEVC") || raw.Contains("H265") || raw.Contains("X265") || raw.Contains("H.265"))
            list.Add(("HEVC", null, null));
        else if (raw.Contains("AV1"))
            list.Add(("AV1", null, null));
        else if (raw.Contains("AVC") || raw.Contains("H264") || raw.Contains("X264"))
            list.Add(("H.264", null, null));

        if (raw.Contains("ATMOS"))
            list.Add(("Atmos", NuvioThemeTokens.FromHex("#142C29", 0.92f), NuvioThemeTokens.FromHex("#34D399")));
        else if (snap?.AudioChannels >= 6 || raw.Contains("5.1") || raw.Contains("7.1"))
            list.Add((snap?.AudioChannels >= 8 || raw.Contains("7.1") ? "7.1" : "5.1", null, null));

        if (req?.FileSizeBytes is > 0)
            list.Add((FormatFileSize(req.FileSizeBytes), null, NuvioThemeTokens.TextSecondary));

        return list.Take(6).ToList();
    }

    public static string FormatDuration(long ms)
    {
        if (ms <= 0) return "0:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes}:{ts.Seconds:00}";
    }

    public static string FormatFileSize(long? bytes)
    {
        if (bytes is null or <= 0) return "-";
        double gb = bytes.Value / (1024.0 * 1024.0 * 1024.0);
        if (gb >= 1.0) return $"{gb:0.00} GB";
        double mb = bytes.Value / (1024.0 * 1024.0);
        if (mb >= 1.0) return $"{mb:0.0} MB";
        return $"{bytes.Value / 1024.0:0} KB";
    }

    public static string FormatDelaySeconds(int delayMs)
    {
        double sec = delayMs / 1000.0;
        return delayMs >= 0 ? $"+{sec:0.000}s" : $"{sec:0.000}s";
    }

    public static string FormatDelayShort(int delayMs)
    {
        if (delayMs == 0) return "0ms";
        return delayMs > 0 ? $"+{delayMs}ms" : $"{delayMs}ms";
    }
}

/// <summary>
/// Exact NuvioTV Android circular HUD ControlButton (96x96px CircleShape):
/// Unfocused: Transparent circle + pure white 48x48px SVG icon
/// Focused: Pure white (#FFFFFF) circle + pure black (#000000) SVG icon
/// Supports both short OK press (Activated) and long OK press >= 600ms (LongPressed).
/// </summary>
public sealed class NuvioPlayerIconButton : View
{
    private readonly ImageView _iconView;
    private readonly TextLabel? _fallbackLabel;
    private long _pressDownTicks;

    public event Action? Activated;
    public event Action? LongPressed;

    public NuvioPlayerIconButton(string iconPath, string fallbackGlyph, float diameter = 92f)
    {
        Size = new Size(diameter, diameter);
        CornerRadius = NuvioThemeTokens.UniformRadius(diameter / 2f);
        BackgroundColor = Color.Transparent;
        BorderlineWidth = 0f;
        Focusable = true;
        FocusableInTouch = true;
        PivotPoint = Position.PivotPointCenter;

        float iconSize = diameter * 0.50f;
        float offset = (diameter - iconSize) / 2f;
        _iconView = new ImageView
        {
            Position = new Position(offset, offset),
            Size = new Size(iconSize, iconSize),
            FittingMode = FittingModeType.ScaleToFill,
            Color = Color.White
        };

        if (File.Exists(iconPath))
        {
            _iconView.ResourceUrl = iconPath;
            Add(_iconView);
        }
        else
        {
            _fallbackLabel = new TextLabel
            {
                Size = new Size(diameter, diameter),
                Text = fallbackGlyph,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 34f,
                TextColor = Color.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Add(_fallbackLabel);
        }

        FocusGained += (_, _) => ApplyVisualState(focused: true);
        FocusLost += (_, _) =>
        {
            _pressDownTicks = 0;
            ApplyVisualState(focused: false);
        };
        KeyEvent += OnKey;
    }

    public void SetIcon(string iconPath, string fallbackGlyph)
    {
        if (File.Exists(iconPath))
        {
            _iconView.ResourceUrl = iconPath;
        }
        else if (_fallbackLabel is not null)
        {
            _fallbackLabel.Text = fallbackGlyph;
        }
    }

    private void ApplyVisualState(bool focused)
    {
        BackgroundColor = focused ? Color.White : Color.Transparent;
        var fg = focused ? Color.Black : Color.White;
        _iconView.Color = fg;
        if (_fallbackLabel is not null)
        {
            _fallbackLabel.TextColor = fg;
        }
    }

    private bool OnKey(object source, KeyEventArgs e)
    {
        if (e.Key.KeyPressedName is not ("Return" or "KP_Enter" or "Select"))
        {
            return false;
        }

        if (e.Key.State == Key.StateType.Down)
        {
            if (_pressDownTicks == 0) _pressDownTicks = Environment.TickCount64;
            return true;
        }

        if (e.Key.State == Key.StateType.Up)
        {
            if (_pressDownTicks == 0) return false;
            long heldMs = Environment.TickCount64 - _pressDownTicks;
            _pressDownTicks = 0;

            if (heldMs >= 600) LongPressed?.Invoke();
            else Activated?.Invoke();
            return true;
        }

        return false;
    }
}
