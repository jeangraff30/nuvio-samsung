using Nuvio.Tizen.Core.Utils;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class PlayerAspectPlannerTests
{
    [Fact]
    public void FitHeight_CropsUltrawide_AndLetterboxesFourByThree()
    {
        var ultra = PlayerAspectPlanner.ResolveStrategy(PlayerAspectPlanner.ModeFitHeight, 1920, 800, 1920, 1080);
        Assert.Equal(AspectStrategyKind.Crop, ultra.Kind);

        var classic = PlayerAspectPlanner.ResolveStrategy(PlayerAspectPlanner.ModeFitHeight, 1440, 1080, 1920, 1080);
        Assert.Equal(AspectStrategyKind.LetterBox, classic.Kind);
    }

    [Fact]
    public void FitWidth_LetterboxesUltrawide_AndCropsFourByThree()
    {
        var ultra = PlayerAspectPlanner.ResolveStrategy(PlayerAspectPlanner.ModeFitWidth, 3840, 1600, 1920, 1080);
        Assert.Equal(AspectStrategyKind.LetterBox, ultra.Kind);

        var classic = PlayerAspectPlanner.ResolveStrategy(PlayerAspectPlanner.ModeFitWidth, 1440, 1080, 1920, 1080);
        Assert.Equal(AspectStrategyKind.Crop, classic.Kind);
    }

    [Fact]
    public void ComputeScreenAlignedSourceRoi_MatchesTvAspectOnUltrawideAndFourByThree()
    {
        // 1920x800 (2.40:1) center-cropped to 16:9 -> roiH = 1.0, roiW = (16/9) / 2.4 = 0.7407
        var ultraCrop = PlayerAspectPlanner.ComputeScreenAlignedSourceRoi(1920, 800, 1920, 1080, 0.0);
        Assert.InRange(ultraCrop.Height, 0.999, 1.0);
        Assert.InRange(ultraCrop.Width, 0.740, 0.742);
        Assert.InRange(ultraCrop.X, 0.129, 0.130);
        Assert.Equal(0.0, ultraCrop.Y, 4);

        // 1440x1080 (4:3) center-cropped to 16:9 -> roiW = 1.0, roiH = (4/3)/(16/9) = 0.75
        var classicCrop = PlayerAspectPlanner.ComputeScreenAlignedSourceRoi(1440, 1080, 1920, 1080, 0.0);
        Assert.InRange(classicCrop.Width, 0.999, 1.0);
        Assert.InRange(classicCrop.Height, 0.749, 0.751);
        Assert.Equal(0.0, classicCrop.X, 4);
        Assert.InRange(classicCrop.Y, 0.124, 0.126);

        // 16:9 zoom 1.15x (inset=0.065) -> 0.87 x 0.87 centered
        var zoomSoft = PlayerAspectPlanner.ComputeScreenAlignedSourceRoi(1920, 1080, 1920, 1080, 0.065);
        Assert.InRange(zoomSoft.Width, 0.869, 0.871);
        Assert.InRange(zoomSoft.Height, 0.869, 0.871);
        Assert.InRange(zoomSoft.X, 0.064, 0.066);
        Assert.InRange(zoomSoft.Y, 0.064, 0.066);
    }

    [Fact]
    public void ComputeLetterboxMargins_CoversExactBarsWhenEffectiveLetterboxActive()
    {
        // 1920x800 em 1920x1080 -> 140px em cima e embaixo
        var ultra = PlayerAspectPlanner.ComputeLetterboxMargins(1920, 800, 1920f, 1080f, effectiveHasLetterbox: true);
        Assert.InRange(ultra.TopBottomPx, 139.9f, 140.1f);
        Assert.Equal(0f, ultra.LeftRightPx);

        // 1440x1080 (4:3) em 1920x1080 -> 240px na esquerda e direita
        var classic = PlayerAspectPlanner.ComputeLetterboxMargins(1440, 1080, 1920f, 1080f, effectiveHasLetterbox: true);
        Assert.Equal(0f, classic.TopBottomPx);
        Assert.InRange(classic.LeftRightPx, 239.9f, 240.1f);

        // 720p (1280x720 = 16:9) -> 0px (nunca encolhe para janela pequena!)
        var hd = PlayerAspectPlanner.ComputeLetterboxMargins(1280, 720, 1920f, 1080f, effectiveHasLetterbox: true);
        Assert.Equal(0f, hd.TopBottomPx);
        Assert.Equal(0f, hd.LeftRightPx);

        // Quando Crop/Stretch/Zoom efetivo está ativo, não precisa de tarja
        var none = PlayerAspectPlanner.ComputeLetterboxMargins(1920, 800, 1920f, 1080f, effectiveHasLetterbox: false);
        Assert.Equal(0f, none.TopBottomPx);
        Assert.Equal(0f, none.LeftRightPx);
    }
}
