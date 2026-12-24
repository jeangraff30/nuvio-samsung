using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Universal Nuvio TV (tvOS 18 Liquid Glass) UI Components & Typography Module:
/// - Monochrome SVG icon loader (pure #FFFFFF SVGs tinted cleanly to White or Black)
/// - Inter variable font weight helper (bold / semibold / medium / regular)
/// - Exact Photo 1 Hero buttons: Primary White/Glass Pill, Centered Circular Icon (+ / i), Bare Floating Chevron (›)
/// - Exact Photos 2 & 3 Section Headers and continuous Nuvio TV card radii (18px)
/// </summary>
public static class NuvioUiComponents
{
    public const float CardCornerRadius = 18f;

    private static string? _iconsDir;
    public static string IconsDir =>
        _iconsDir ??= System.IO.Path.Combine(global::Tizen.Applications.Application.Current.DirectoryInfo.Resource, "icons");

    public static string IconPath(string fileName) => System.IO.Path.Combine(IconsDir, fileName);

    /// <summary>
    /// Applies real GPU-rounded corners directly onto a DALi View or ImageView (since parent ClipToBoundingBox
    /// clips only to a sharp rectangle and does NOT round child ImageViews), plus continuous Nuvio squircle corners
    /// on Tizen 10+ (via reflection so Tizen 9 API 12 remains 100% compatible).
    /// </summary>
    public static void ApplyRoundedCorners(View view, float radius = CardCornerRadius)
    {
        view.CornerRadiusPolicy = VisualTransformPolicyType.Absolute;
        view.CornerRadius = NuvioThemeTokens.UniformRadius(radius);
        TryApplySquircle(view, 0.55f);
    }

    public static void ApplyTopRoundedCorners(View view, float radius = CardCornerRadius)
    {
        view.CornerRadiusPolicy = VisualTransformPolicyType.Absolute;
        view.CornerRadius = NuvioThemeTokens.TopRadius(radius);
        TryApplySquircle(view, 0.55f);
    }

    public static void ApplyBottomRoundedCorners(View view, float radius = CardCornerRadius)
    {
        view.CornerRadiusPolicy = VisualTransformPolicyType.Absolute;
        view.CornerRadius = NuvioThemeTokens.BottomRadius(radius);
        TryApplySquircle(view, 0.55f);
    }

    public static void ApplyDepthShadow(View view, float blurRadius = 38f, float opacity = 0.52f, float offsetY = 20f, float extents = -4f)
    {
        try
        {
            view.BoxShadow = new Shadow(
                blurRadius,
                NuvioThemeTokens.FromHex("#000000", opacity),
                new Vector2(0f, offsetY),
                new Vector2(extents, extents));
        }
        catch
        {
            // Safe fallback if platform ignores BoxShadow.
        }
    }

    private static void TryApplySquircle(View view, float squareness)
    {
        try
        {
            var prop = view.GetType().GetProperty("CornerSquareness");
            if (prop is not null && prop.CanWrite && prop.PropertyType == typeof(Vector4))
            {
                prop.SetValue(view, new Vector4(squareness, squareness, squareness, squareness));
            }
        }
        catch
        {
            // Standard circular corners on Tizen 9 (API 12).
        }
    }

    public static void ApplyFontWeight(TextLabel label, string weight)
    {
        try
        {
            var style = new PropertyMap();
            style.Add("weight", new PropertyValue(weight));
            label.FontStyle = style;
        }
        catch
        {
            // Ignore if platform font weight map is unsupported.
        }
    }

    public static ImageView CreateMonochromeIcon(string iconFileName, float x, float y, float size, Color tint)
    {
        return new ImageView
        {
            Position = new Position(x, y),
            Size = new Size(size, size),
            ResourceUrl = IconPath(iconFileName),
            FittingMode = FittingModeType.ShrinkToFit,
            Color = tint
        };
    }

    public static readonly Color SectionHeaderFocusedColor = Color.White;
    public static readonly Color SectionHeaderUnfocusedColor = new Color(1f, 1f, 1f, 0.54f);
    public static readonly Color CardSecondaryFocusedColor = Color.White;
    public static readonly Color CardSecondaryUnfocusedColor = new Color(1f, 1f, 1f, 0.64f);

    public static TextLabel CreateSectionHeader(string text, float x = 68f, float y = 2f, float width = 1400f, float pixelSize = 33f)
    {
        var lbl = new TextLabel
        {
            Position = new Position(x, y),
            Size = new Size(width, 44f),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = pixelSize,
            TextColor = SectionHeaderUnfocusedColor,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        ApplyFontWeight(lbl, "bold");
        return lbl;
    }

    public static void AnimateSectionHeaderFocus(
        TextLabel header,
        bool isFocused,
        float unfocusedY,
        float focusedY,
        ref Animation? anim) =>
        AnimateSectionHeaderState(header, isRowActive: isFocused, isLifted: isFocused, unfocusedY, focusedY, ref anim);

    public static void AnimateSectionHeaderState(
        TextLabel header,
        bool isRowActive,
        bool isLifted,
        float unfocusedY,
        float focusedY,
        ref Animation? anim)
    {
        header.TextColor = isRowActive ? SectionHeaderFocusedColor : SectionHeaderUnfocusedColor;
        float targetY = isLifted ? focusedY : unfocusedY;
        try
        {
            if (anim is null)
            {
                anim = new Animation(210)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
            }
            else
            {
                anim.Stop();
                anim.Clear();
            }
            anim.AnimateTo(header, "PositionY", targetY);
            anim.Play();
        }
        catch
        {
            header.PositionY = targetY;
        }
    }

    /// <summary>
    /// Nuvio TV Primary Pill Button (Photo 1: [▶ Reproduzir]):
    /// - Focused: pure WHITE background, BLACK play triangle SVG + BLACK SemiBold text
    /// - Unfocused: frosted dark glass background, WHITE icon + WHITE text, zero stray border
    /// </summary>
    public static NuvioFocusableCard CreatePrimaryPillButton(
        float x,
        float y,
        float width,
        float height,
        string text,
        string? leadingIconFile,
        out TextLabel labelOut,
        out ImageView? iconOut)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.80f),
            focusedBackground: NuvioThemeTokens.Accent,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.06f,
            borderless: true,
            enableDepthShadow: true,
            animateBackgroundFill: true)
        {
            Position = new Position(x, y)
        };
        // 60 FPS optimization: translucent charcoal glass (0 FBO blur passes per button!)

        ImageView? icon = null;
        float textX = 0f;
        float textW = width;
        if (!string.IsNullOrWhiteSpace(leadingIconFile))
        {
            const float iconSize = 24f;
            const float gap = 8f;
            float estTextW = EstimateBoldTextWidth(text, 24f);
            float maxContentW = width - 28f;
            float contentW = Math.Min(maxContentW, iconSize + gap + estTextW);
            // Compensate ic_nuvio_play.svg internal left whitespace (~4px) so [▶ Text] is optically centered
            float iconX = Math.Max(14f, (width - contentW) / 2f - 4f);
            icon = CreateMonochromeIcon(leadingIconFile!, iconX, (height - iconSize) / 2f, iconSize, Color.White);
            btn.Add(icon);
            textX = iconX + iconSize + gap;
            textW = Math.Max(40f, width - textX - 12f);
        }

        var lbl = new TextLabel
        {
            Position = new Position(textX, 0f),
            Size = new Size(textW, height),
            Text = text,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 24f,
            TextColor = Color.White,
            HorizontalAlignment = string.IsNullOrWhiteSpace(leadingIconFile) ? HorizontalAlignment.Center : HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center,
            Ellipsis = true
        };
        ApplyFontWeight(lbl, "bold");
        btn.Add(lbl);

        btn.FocusGained += (_, _) =>
        {
            lbl.TextColor = Color.Black;
            if (icon is not null) icon.Color = Color.Black;
        };
        btn.FocusLost += (_, _) =>
        {
            lbl.TextColor = Color.White;
            if (icon is not null) icon.Color = Color.White;
        };

        labelOut = lbl;
        iconOut = icon;
        return btn;
    }

    public static float EstimateBoldTextWidth(string? text, float pixelSize)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        float units = 0f;
        foreach (char ch in text)
        {
            units += ch switch
            {
                ' ' => 0.30f,
                '·' or 'i' or 'l' or 'I' or 'í' or 'Í' or '!' or '.' or ',' or ':' or ';' or '|' => 0.34f,
                'f' or 'j' or 'r' or 't' or '/' => 0.42f,
                '★' => 0.90f,
                'm' or 'w' or 'M' or 'W' => 0.86f,
                _ when char.IsUpper(ch) => 0.70f,
                _ when char.IsDigit(ch) => 0.62f,
                _ => 0.58f
            };
        }
        return units * pixelSize;
    }

    public static View CreateAgeRatingBadge(string certification, float x, float y, float height = 26f)
    {
        var label = certification.Trim().ToUpperInvariant();
        if (label.StartsWith("A") && label.Length >= 2 && char.IsDigit(label[1]))
        {
            label = label[1..];
        }
        var bg = label switch
        {
            "L" or "AL" or "G" or "TV-G" or "TV-Y" => NuvioThemeTokens.FromHex("#199E3D"),
            "10" => NuvioThemeTokens.FromHex("#1D9BF0"),
            "12" or "PG" or "TV-PG" => NuvioThemeTokens.FromHex("#F5C518"),
            "14" or "PG-13" or "TV-14" => NuvioThemeTokens.FromHex("#F57C00"),
            "16" => NuvioThemeTokens.FromHex("#E53935"),
            "18" or "R" or "TV-MA" or "NC-17" => NuvioThemeTokens.FromHex("#141416"),
            _ => NuvioThemeTokens.FromHex("#3A3A3C")
        };
        bool darkText = label is "12" or "PG" or "TV-PG";
        float w = Math.Max(height + 4f, label.Length * 11f + 14f);
        var chip = new View
        {
            Position = new Position(x, y),
            Size = new Size(w, height),
            BackgroundColor = bg,
            CornerRadius = NuvioThemeTokens.UniformRadius(6f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = label is "18" or "R" or "TV-MA" or "NC-17" ? 1.2f : 0f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.55f)
        };
        var txt = new TextLabel
        {
            Size = new Size(w, height),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 15f,
            TextColor = darkText ? Color.Black : Color.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyFontWeight(txt, "bold");
        chip.Add(txt);
        return chip;
    }

    /// <summary>
    /// Nuvio TV Circular Action Button (Photo 1: centered bold [+] or [ⓘ]):
    /// - Dead-center monochrome SVG (30x30 inside 64x64 circle)
    /// - Subtle inner glass rim when unfocused (hides cleanly on focus — zero stray border bug)
    /// - Pure WHITE with BLACK icon on focus
    /// </summary>
    public static NuvioFocusableCard CreateCircularIconButton(
        float x,
        float y,
        string iconFile,
        out ImageView iconOut,
        float diameter = 64f,
        float iconSize = 30f)
    {
        var btn = new NuvioFocusableCard(
            width: diameter,
            height: diameter,
            normalBackground: NuvioThemeTokens.FromHex("#1C1C1E", 0.76f),
            focusedBackground: NuvioThemeTokens.Accent,
            focusRingColor: Color.Transparent,
            cornerRadius: diameter / 2f,
            focusedScale: 1.06f,
            borderless: true,
            enableDepthShadow: true,
            animateBackgroundFill: true)
        {
            Position = new Position(x, y)
        };
        // 60 FPS optimization: translucent charcoal glass (0 FBO blur passes per button!)

        var subtleRim = new View
        {
            Position = new Position(0, 0),
            Size = new Size(diameter, diameter),
            BackgroundColor = Color.Transparent,
            CornerRadius = NuvioThemeTokens.UniformRadius(diameter / 2f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1.2f,
            BorderlineColor = NuvioThemeTokens.Border
        };
        btn.Add(subtleRim);

        float offset = (diameter - iconSize) / 2f;
        var icon = CreateMonochromeIcon(iconFile, offset, offset, iconSize, Color.White);
        btn.Add(icon);

        btn.FocusGained += (_, _) =>
        {
            subtleRim.Hide();
            icon.Color = Color.Black;
        };
        btn.FocusLost += (_, _) =>
        {
            subtleRim.Show();
            icon.Color = Color.White;
        };

        iconOut = icon;
        return btn;
    }

    /// <summary>
    /// Nuvio TV Bare Floating Chevron Button (Photo 1: › with NOTHING around it when unfocused;
    /// circular frosted highlight appears ONLY when focused!).
    /// </summary>
    public static NuvioFocusableCard CreateBareChevronButton(
        float x,
        float y,
        string iconFile,
        out ImageView iconOut,
        float diameter = 60f,
        float iconSize = 28f)
    {
        var btn = new NuvioFocusableCard(
            width: diameter,
            height: diameter,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: diameter / 2f,
            focusedScale: 1.06f,
            borderless: true,
            animateBackgroundFill: true)
        {
            Position = new Position(x, y)
        };

        float offset = (diameter - iconSize) / 2f;
        var icon = CreateMonochromeIcon(iconFile, offset, offset, iconSize, new Color(1f, 1f, 1f, 0.90f));
        btn.Add(icon);

        btn.FocusGained += (_, _) => icon.Color = Color.Black;
        btn.FocusLost += (_, _) => icon.Color = new Color(1f, 1f, 1f, 0.90f);

        iconOut = icon;
        return btn;
    }

    // ── Universal Nuvio TV Page Background & Liquid Glass Menu/Popup System ──
    // Concentric outer corner radius matching inner pill radius (30–32px) + 14–16px inset padding
    public const float GlassPanelCornerRadius = 46f;
    public const float GlassBlurRadius = 38f;
    public static readonly Color GlassPanelBackground = NuvioThemeTokens.FromHex("#1C1C1E", 0.78f);
    public static readonly Color SettingsPillNormalBg = new Color(1f, 1f, 1f, 0.14f);

    /// <summary>
    /// Applies the single unified TV cool slate-gray page background (#2B303D) used across
    /// Home catalogs, Continue Watching, Settings, Actor Detail, Library, Search, Collections, Addons and Account.
    /// </summary>
    public static void ApplyAppPageBackground(View view)
    {
        view.BackgroundColor = NuvioThemeTokens.SlateBackground;
    }

    /// <summary>
    /// Creates a universal frosted-glass container matching NuvioSidebarOverlay's exact blur & tint:
    /// #1C1C1E @ 0.78, real GPU BackgroundBlur(38f), continuous squircle corners (40px),
    /// subtle thin hairline border (or 0f on sidebar), and soft ambient depth shadow.
    /// </summary>
    public static View CreateFrostedGlassPanel(
        float x,
        float y,
        float width,
        float height,
        float cornerRadius = GlassPanelCornerRadius,
        Position? pivotPoint = null,
        float borderWidth = 1.0f)
    {
        var panel = new View
        {
            Position = new Position(x, y),
            Size = new Size(width, height),
            BackgroundColor = GlassPanelBackground,
            PivotPoint = pivotPoint ?? Position.PivotPointCenter
        };
        ApplyFrostedGlassStyle(panel, cornerRadius, borderWidth);
        return panel;
    }

    /// <summary>
    /// Applies true circular rounded corners (without squircle distortion) so concentric frosted glass menus
    /// remain mathematically parallel to semicircular inner selection pills (outerRadius = innerPillRadius + padding).
    /// </summary>
    public static void ApplyCircularRoundedCorners(View view, float radius)
    {
        view.CornerRadiusPolicy = VisualTransformPolicyType.Absolute;
        view.CornerRadius = NuvioThemeTokens.UniformRadius(radius);
    }

    /// <summary>
    /// Applies the exact universal Liquid Glass recipe to any existing View with pure circular concentric corners
    /// matching the semicircular inner selection pill.
    /// </summary>
    public static void ApplyFrostedGlassStyle(View view, float cornerRadius = GlassPanelCornerRadius, float borderWidth = 1.0f)
    {
        view.BackgroundColor = GlassPanelBackground;
        view.BorderlineWidth = borderWidth;
        if (borderWidth > 0f)
        {
            view.BorderlineColor = new Color(1f, 1f, 1f, 0.22f);
        }
        ApplyCircularRoundedCorners(view, cornerRadius);
        UiAnimationHelper.TryApplyBackgroundBlur(view, GlassBlurRadius);
        ApplyDepthShadow(view, blurRadius: 34f, opacity: 0.62f, offsetY: 16f, extents: 6f);
    }

    /// <summary>
    /// Creates the subtle ambient scrim behind floating frosted-glass menus & popups
    /// so the underlying screen stays softly visible through the GPU blur (matching NuvioSidebarOverlay).
    /// </summary>
    public static View CreateGlassScrim(float opacity = 0.16f)
    {
        return new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = new Color(0f, 0f, 0f, opacity)
        };
    }

    /// <summary>
    /// Universal context-menu option pill keeping the original compact icon & label proportions:
    /// clean 24x24 icon at x=18 (no circle background), 21px text at x=56, transparent unfocused -> pure WHITE focused.
    /// </summary>
    public static NuvioFocusableCard CreateGlassMenuItem(
        float x,
        float y,
        float width,
        float height,
        string label,
        string iconFile,
        Action onActivated,
        bool isDestructive = false)
    {
        var btn = new NuvioFocusableCard(
            width: width,
            height: height,
            normalBackground: Color.Transparent,
            focusedBackground: Color.White,
            focusRingColor: Color.Transparent,
            cornerRadius: height / 2f,
            focusedScale: 1.015f,
            borderless: true)
        {
            Position = new Position(x, y)
        };

        var normalTint = isDestructive ? NuvioThemeTokens.Error : Color.White;
        var iconImg = CreateMonochromeIcon(iconFile, 18f, (height - 24f) / 2f, 24f, normalTint);
        btn.Add(iconImg);

        var lbl = new TextLabel
        {
            Position = new Position(56f, 0f),
            Size = new Size(width - 74f, height),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 21f,
            TextColor = normalTint,
            VerticalAlignment = VerticalAlignment.Center,
            MultiLine = true,
            Ellipsis = true
        };
        ApplyFontWeight(lbl, "medium");
        btn.Add(lbl);

        btn.FocusGained += (_, _) =>
        {
            var fc = isDestructive ? NuvioThemeTokens.Error : NuvioThemeTokens.Primary;
            iconImg.Color = fc;
            lbl.TextColor = fc;
            ApplyFontWeight(lbl, "semibold");
        };
        btn.FocusLost += (_, _) =>
        {
            iconImg.Color = normalTint;
            lbl.TextColor = normalTint;
            ApplyFontWeight(lbl, "medium");
        };
        btn.Activated += (_, _) => onActivated();
        return btn;
    }

    // ── Universal Nuvio Clean Technical Symbol Badges (4K, 1080p, WEB-DL, Dolby Vision, Dolby Atmos, CC, SDH, 5.1) ──

    /// <summary>
    /// Creates a crisp tvOS-style technical symbol badge matching the reference photo:
    /// - filled=true (e.g. [4K], [1080p]): solid light rounded box with dark bold text (inverts cleanly on white focused cards)
    /// - filled=false (e.g. [WEB-DL], [REMUX], [HDR10+], [HEVC], [5.1], [CC], [SDH]): clean rounded outline box with crisp bold text
    /// Returns the badge View, its computed width, and a focus-state callback for card focus inversion.
    /// </summary>
    public static (View Badge, float Width, Action<bool> SetCardFocused) CreateTechSpecBadge(
        string text,
        float x,
        float y,
        bool filled = false,
        Color? accentColor = null,
        float height = 26f)
    {
        var label = text.Trim();
        float pixelSize = label.Length >= 8 ? 13.5f : 14.5f;
        float textW = EstimateBoldTextWidth(label, pixelSize);
        float width = MathF.Max(height + 12f, MathF.Ceiling(textW) + 16f);

        Color normalBg;
        Color normalBorder;
        Color normalFg;
        float normalBorderW;

        if (accentColor is { } ac)
        {
            normalBg = new Color(ac.R, ac.G, ac.B, 0.16f);
            normalBorder = new Color(ac.R, ac.G, ac.B, 0.85f);
            normalFg = ac;
            normalBorderW = 1.2f;
        }
        else if (filled)
        {
            normalBg = new Color(1f, 1f, 1f, 0.88f);
            normalBorder = Color.Transparent;
            normalFg = NuvioThemeTokens.FromHex("#111113");
            normalBorderW = 0f;
        }
        else
        {
            normalBg = Color.Transparent;
            normalBorder = new Color(1f, 1f, 1f, 0.78f);
            normalFg = new Color(1f, 1f, 1f, 0.94f);
            normalBorderW = 1.4f;
        }

        var box = new View
        {
            Position = new Position(x, y),
            Size = new Size(width, height),
            BackgroundColor = normalBg,
            CornerRadius = NuvioThemeTokens.UniformRadius(6f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = normalBorderW,
            BorderlineColor = normalBorder
        };

        var lbl = new TextLabel
        {
            Size = new Size(width, height),
            Text = label,
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = pixelSize,
            TextColor = normalFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyFontWeight(lbl, "extraBold");
        box.Add(lbl);

        void ApplyFocus(bool cardFocused)
        {
            if (accentColor is { } acFocus)
            {
                if (cardFocused)
                {
                    box.BackgroundColor = acFocus;
                    box.BorderlineWidth = 0f;
                    lbl.TextColor = Color.Black;
                }
                else
                {
                    box.BackgroundColor = normalBg;
                    box.BorderlineWidth = normalBorderW;
                    box.BorderlineColor = normalBorder;
                    lbl.TextColor = acFocus;
                }
                return;
            }

            if (filled)
            {
                box.BackgroundColor = cardFocused ? NuvioThemeTokens.FromHex("#1C1C1E") : normalBg;
                lbl.TextColor = cardFocused ? Color.White : normalFg;
            }
            else
            {
                box.BackgroundColor = Color.Transparent;
                box.BorderlineColor = cardFocused ? NuvioThemeTokens.FromHex("#2C2C2E") : normalBorder;
                lbl.TextColor = cardFocused ? NuvioThemeTokens.FromHex("#111113") : normalFg;
            }
        }

        return (box, width, ApplyFocus);
    }

    /// <summary>
    /// Creates a crisp two-line monochrome Nuvio-style Dolby mark using pure native DALi GPU rounded
    /// Double-D geometry + "Dolby" over "VISION" or "ATMOS" (zero SVG/temp-file dependency, razor-sharp at 4K),
    /// inverting cleanly between white (unfocused) and black (focused card).
    /// </summary>
    public static (View Badge, float Width, Action<bool> SetCardFocused) CreateDolbyWordmarkBadge(
        string subtitle,
        float x,
        float y,
        float height = 28f)
    {
        const float width = 76f;
        var host = new View
        {
            Position = new Position(x, y),
            Size = new Size(width, height),
            BackgroundColor = Color.Transparent
        };

        var normalColor = new Color(1f, 1f, 1f, 0.94f);
        var focusedColor = NuvioThemeTokens.FromHex("#111113");

        // Native GPU Double-D emblem: left D (flat left, curved right) + right mirrored D (curved left, flat right)
        var leftD = new View
        {
            Position = new Position(3, 2),
            Size = new Size(8, 12),
            BackgroundColor = normalColor,
            CornerRadius = new Vector4(0f, 6f, 6f, 0f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        var rightD = new View
        {
            Position = new Position(12, 2),
            Size = new Size(8, 12),
            BackgroundColor = normalColor,
            CornerRadius = new Vector4(6f, 0f, 0f, 6f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute
        };
        host.Add(leftD);
        host.Add(rightD);

        var topLbl = new TextLabel
        {
            Position = new Position(23, 0),
            Size = new Size(width - 23f, 15f),
            Text = "Dolby",
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 14f,
            TextColor = normalColor,
            HorizontalAlignment = HorizontalAlignment.Begin,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyFontWeight(topLbl, "extraBold");
        host.Add(topLbl);

        var subLbl = new TextLabel
        {
            Position = new Position(0, 14f),
            Size = new Size(width, 13f),
            Text = subtitle.ToUpperInvariant(),
            FontFamily = NuvioThemeTokens.PrimaryFontFamily,
            PixelSize = 10.5f,
            TextColor = normalColor,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ApplyFontWeight(subLbl, "bold");
        host.Add(subLbl);

        void ApplyFocus(bool cardFocused)
        {
            var c = cardFocused ? focusedColor : normalColor;
            leftD.BackgroundColor = c;
            rightD.BackgroundColor = c;
            topLbl.TextColor = c;
            subLbl.TextColor = c;
        }

        return (host, width, ApplyFocus);
    }
}
