using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class LibassLookaheadPolicyTests
{
    [Fact]
    public void IsFrameExpired_DropsImmediatelyAtHardSceneCut()
    {
        // Close-up phone mask ended at 1331000ms -> scene cut to wide shot
        Assert.False(LibassLookaheadPolicy.IsFrameExpired(
            livePtsMs: 1330999,
            hasImage: true,
            isLargeTypesetting: true,
            maxActiveEndMs: 1331000,
            minActiveEndMs: 1331000));

        Assert.True(LibassLookaheadPolicy.IsFrameExpired(
            livePtsMs: 1331000,
            hasImage: true,
            isLargeTypesetting: true,
            maxActiveEndMs: 1331000,
            minActiveEndMs: 1331000));
    }

    [Fact]
    public void IsFrameExpired_DropsLargeTypesettingWhenMaskLayerEndsBeforeDialogue()
    {
        // Phone cover mask ends at 1331000ms while a dialogue line continues until 1334000ms
        Assert.False(LibassLookaheadPolicy.IsFrameExpired(
            livePtsMs: 1331010,
            hasImage: true,
            isLargeTypesetting: true,
            maxActiveEndMs: 1334000,
            minActiveEndMs: 1331000));

        Assert.True(LibassLookaheadPolicy.IsFrameExpired(
            livePtsMs: 1331018,
            hasImage: true,
            isLargeTypesetting: true,
            maxActiveEndMs: 1334000,
            minActiveEndMs: 1331000));

        // Regular dialogue (not large typesetting) stays visible while maxActiveEndMs > livePtsMs
        Assert.False(LibassLookaheadPolicy.IsFrameExpired(
            livePtsMs: 1331500,
            hasImage: true,
            isLargeTypesetting: false,
            maxActiveEndMs: 1334000,
            minActiveEndMs: 1331000));
    }

    [Fact]
    public void ComputeCatchUpTargetPts_JumpsPastImminentSceneCutInsteadOfRenderingDeadFrame()
    {
        // At 1330900ms with 240ms EMA render time, rendering before 1331000ms cut would finish dead;
        // policy jumps directly to 1331010ms (first frame of the new scene).
        long target = LibassLookaheadPolicy.ComputeCatchUpTargetPts(
            livePtsMs: 1330900,
            emaRenderMs: 240.0,
            minActiveEndMs: 1331000,
            maxActiveEndMs: 1331000);

        Assert.Equal(1331010, target);
    }

    [Fact]
    public void ComputeAnimationStepMs_DoublesThroughputWithTwoWorkers()
    {
        long singleWorkerStep = LibassLookaheadPolicy.ComputeAnimationStepMs(emaRenderMs: 180.0, workerCount: 1);
        long dualWorkerStep = LibassLookaheadPolicy.ComputeAnimationStepMs(emaRenderMs: 180.0, workerCount: 2);

        Assert.Equal(140, singleWorkerStep);
        Assert.InRange(dualWorkerStep, 90, 105);
    }

    [Fact]
    public void SnapToSceneBoundary_LandsRightAfterUpcomingSceneStart()
    {
        long snapped = LibassLookaheadPolicy.SnapToSceneBoundary(
            candidatePtsMs: 1327090,
            prevScheduledPtsMs: 1326950,
            minActiveEndMs: -1,
            nextStartMs: 1327000);

        Assert.Equal(1327010, snapped);
    }
}
