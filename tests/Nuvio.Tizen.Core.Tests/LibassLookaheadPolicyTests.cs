using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class LibassLookaheadPolicyTests
{
    [Fact]
    public void IsContiguousBlockEnded_StaysVisibleDuringContinuousScrollAndClearsAtTrueGap()
    {
        // Continuous frame-by-frame phone scroll merged to contiguousEndMs=1331000
        Assert.False(LibassLookaheadPolicy.IsContiguousBlockEnded(
            livePtsMs: 1327500,
            hasImage: true,
            contiguousEndMs: 1331000));

        // Still inside small grace window right at boundary
        Assert.False(LibassLookaheadPolicy.IsContiguousBlockEnded(
            livePtsMs: 1331010,
            hasImage: true,
            contiguousEndMs: 1331000));

        // True empty gap after contiguous block ends -> clears immediately
        Assert.True(LibassLookaheadPolicy.IsContiguousBlockEnded(
            livePtsMs: 1331024,
            hasImage: true,
            contiguousEndMs: 1331000));
    }

    [Fact]
    public void ComputeCatchUpTargetPts_DoesNotSkipDuringContinuousScroll()
    {
        // Mid-scroll at 1327500ms with contiguousEndMs=1331000ms and 110ms EMA -> renders ahead inside scroll
        long target = LibassLookaheadPolicy.ComputeCatchUpTargetPts(
            livePtsMs: 1327500,
            emaRenderMs: 110.0,
            contiguousEndMs: 1331000);

        Assert.InRange(target, 1327580, 1327610);
    }

    [Fact]
    public void ComputeCatchUpTargetPts_JumpsPastImminentTrueBlockEnd()
    {
        long target = LibassLookaheadPolicy.ComputeCatchUpTargetPts(
            livePtsMs: 1330900,
            emaRenderMs: 240.0,
            contiguousEndMs: 1331000);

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
            contiguousEndMs: -1,
            nextStartMs: 1327000);

        Assert.Equal(1327010, snapped);
    }
}
