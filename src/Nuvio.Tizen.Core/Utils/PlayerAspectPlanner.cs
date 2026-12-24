namespace Nuvio.Tizen.Core.Utils;

public enum AspectStrategyKind
{
    LetterBox,
    Crop,
    Stretch,
    Zoom
}

public readonly record struct AspectStrategy(AspectStrategyKind Kind, double ZoomInset = 0.0);

public readonly record struct NormalizedVideoRoi(double X, double Y, double Width, double Height);

public readonly record struct LetterboxMargins(float TopBottomPx, float LeftRightPx);

/// <summary>
/// Pure aspect-ratio, source-ROI zoom/crop, and opaque black letterbox mask planner for Tizen MediaPlayer.
/// Guarantees every aspect mode maps to valid screen-filling or letterbox-masked geometry so the TV UI
/// behind the transparent NUI window can never leak through empty bars.
/// </summary>
public static class PlayerAspectPlanner
{
    public const int ModeFitOriginal = 0;
    public const int ModeCrop = 1;
    public const int ModeStretch = 2;
    public const int ModeZoomSoft = 3;
    public const int ModeZoomCinema = 4;
    public const int ModeFitHeight = 5;
    public const int ModeFitWidth = 6;

    public static AspectStrategy ResolveStrategy(int modeIndex, int videoW, int videoH, int screenW, int screenH)
    {
        double screenAspect = screenW > 0 && screenH > 0 ? (double)screenW / screenH : 16.0 / 9.0;
        bool hasVideoDims = videoW > 0 && videoH > 0;
        double videoAspect = hasVideoDims ? (double)videoW / videoH : screenAspect;

        return modeIndex switch
        {
            ModeFitOriginal => new AspectStrategy(AspectStrategyKind.LetterBox),
            ModeCrop => new AspectStrategy(AspectStrategyKind.Crop),
            ModeStretch => new AspectStrategy(AspectStrategyKind.Stretch),
            ModeZoomSoft => new AspectStrategy(AspectStrategyKind.Zoom, 0.065),
            ModeZoomCinema => new AspectStrategy(AspectStrategyKind.Zoom, 0.125),
            ModeFitHeight => hasVideoDims && videoAspect > screenAspect + 0.004
                // Ultrawide (21:9) em Ajustar Altura: preenche 100% da altura recortando as laterais
                ? new AspectStrategy(AspectStrategyKind.Crop)
                // 4:3 ou 16:9 em Ajustar Altura: preenche 100% da altura com tarjas pretas laterais se necessário
                : new AspectStrategy(AspectStrategyKind.LetterBox),
            ModeFitWidth => hasVideoDims && videoAspect < screenAspect - 0.004
                // 4:3 ou vertical em Ajustar Largura: preenche 100% da largura recortando topo/base
                ? new AspectStrategy(AspectStrategyKind.Crop)
                // 21:9 ou 16:9 em Ajustar Largura: preenche 100% da largura com tarjas pretas topo/base se necessário
                : new AspectStrategy(AspectStrategyKind.LetterBox),
            _ => new AspectStrategy(AspectStrategyKind.LetterBox)
        };
    }

    /// <summary>
    /// Computes a normalized [0..1] source crop rectangle whose aspect ratio matches the TV screen (16:9)
    /// so displaying it in FullScreen fills 100% of the screen with zero distortion and zero transparent bars.
    /// </summary>
    public static NormalizedVideoRoi ComputeScreenAlignedSourceRoi(
        int videoW,
        int videoH,
        int screenW,
        int screenH,
        double zoomInset)
    {
        double baseSpan = Math.Clamp(1.0 - Math.Max(0.0, zoomInset) * 2.0, 0.2, 1.0);
        double roiW = baseSpan;
        double roiH = baseSpan;

        if (videoW > 0 && videoH > 0 && screenW > 0 && screenH > 0)
        {
            double screenAspect = (double)screenW / screenH;
            double videoAspect = (double)videoW / videoH;

            if (videoAspect > screenAspect + 0.004)
            {
                // Ultrawide: recorta a largura proporcionalmente para o recorte ter exatamente a proporção da TV
                roiH = baseSpan;
                roiW = Math.Clamp(roiH * (screenAspect / videoAspect), 0.1, 1.0);
            }
            else if (videoAspect < screenAspect - 0.004)
            {
                // 4:3 / vertical: recorta a altura proporcionalmente para o recorte ter exatamente a proporção da TV
                roiW = baseSpan;
                roiH = Math.Clamp(roiW * (videoAspect / screenAspect), 0.1, 1.0);
            }
        }

        double x = Math.Clamp((1.0 - roiW) / 2.0, 0.0, 1.0 - roiW);
        double y = Math.Clamp((1.0 - roiH) / 2.0, 0.0, 1.0 - roiH);
        return new NormalizedVideoRoi(x, y, roiW, roiH);
    }

    /// <summary>
    /// Computes opaque black letterbox/pillarbox bar thickness in UI pixels (1920x1080)
    /// whenever the hardware video plane is effectively displaying letterboxed content.
    /// </summary>
    public static LetterboxMargins ComputeLetterboxMargins(
        int videoW,
        int videoH,
        float screenW,
        float screenH,
        bool effectiveHasLetterbox)
    {
        if (!effectiveHasLetterbox || videoW <= 0 || videoH <= 0 || screenW <= 0f || screenH <= 0f)
        {
            return new LetterboxMargins(0f, 0f);
        }

        float screenAspect = screenW / screenH;
        float videoAspect = (float)videoW / videoH;

        if (MathF.Abs(videoAspect - screenAspect) < 0.0005f)
        {
            return new LetterboxMargins(0f, 0f);
        }

        if (videoAspect > screenAspect)
        {
            float fitH = screenW / videoAspect;
            return new LetterboxMargins(MathF.Max(0f, (screenH - fitH) / 2f), 0f);
        }

        float fitW = screenH * videoAspect;
        return new LetterboxMargins(0f, MathF.Max(0f, (screenW - fitW) / 2f));
    }
}
