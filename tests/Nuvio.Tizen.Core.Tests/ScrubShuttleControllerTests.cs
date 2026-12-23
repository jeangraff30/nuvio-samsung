using Nuvio.Tizen.Core.Utils;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class ScrubShuttleControllerTests
{
    [Fact]
    public void ShortTap_JumpsByTapStep_StacksQuickTaps_AndArmsCommitOnKeyUp()
    {
        var shuttle = new ScrubShuttleController();
        long dur = 2_700_000; // 45 min

        // 1st short tap -> +10s (NOT shuttle yet)
        Assert.Equal(ScrubPressOutcome.TapStepped, shuttle.HandlePress(+1, 60_000, dur, true, nowMs: 1_000, tapStepMs: 10_000));
        Assert.Equal(ScrubMode.TapStep, shuttle.Mode);
        Assert.False(shuttle.IsShuttleActive);
        Assert.Equal(70_000.0, shuttle.TargetMs);
        Assert.True(shuttle.HandleKeyUp());

        // 2nd quick tap before commit timer -> stacks to +20s
        Assert.Equal(ScrubPressOutcome.TapStepped, shuttle.HandlePress(+1, 60_000, dur, true, nowMs: 1_150, tapStepMs: 10_000));
        Assert.Equal(ScrubMode.TapStep, shuttle.Mode);
        Assert.Equal(80_000.0, shuttle.TargetMs);
        Assert.True(shuttle.HandleKeyUp());
    }

    [Fact]
    public void Hold350ms_EntersShuttleAt1x_ThenTapsStepUpTo5x_AndStayRunningOnKeyUp()
    {
        var shuttle = new ScrubShuttleController();
        long now = 1_000;
        long dur = 2_700_000;

        // Initial press enters TapStep
        Assert.Equal(ScrubPressOutcome.TapStepped, shuttle.HandlePress(+1, 60_000, dur, true, now));

        // Holding for 350ms transitions smoothly into Shuttle 1x
        var (stillActive, justEntered, hitBoundary) = shuttle.AdvanceTick(now + ScrubShuttleController.HoldToShuttleMs, dur);
        Assert.True(stillActive);
        Assert.True(justEntered);
        Assert.False(hitBoundary);
        Assert.Equal(ScrubMode.Shuttle, shuttle.Mode);
        Assert.Equal(1, shuttle.SpeedLevel);
        Assert.Equal("1x", shuttle.SpeedLabel);

        // OS key-repeat while still held does NOT jump 1x -> 2x
        Assert.Equal(ScrubPressOutcome.Ignored, shuttle.HandlePress(+1, 60_000, dur, true, now + 450));
        Assert.Equal(1, shuttle.SpeedLevel);

        // KeyUp in Shuttle mode does NOT arm tap commit (keeps running!)
        Assert.False(shuttle.HandleKeyUp());
        Assert.True(shuttle.IsShuttleActive);

        // Subsequent discrete taps step 2x -> 3x -> 4x -> 5x -> clamped at 5x
        long t = now + 600;
        for (int expected = 2; expected <= 5; expected++)
        {
            Assert.Equal(ScrubPressOutcome.ShuttleStepped, shuttle.HandlePress(+1, 60_000, dur, true, t));
            Assert.Equal(expected, shuttle.SpeedLevel);
            Assert.Equal($"{expected}x", shuttle.SpeedLabel);
            Assert.False(shuttle.HandleKeyUp());
            t += 180;
        }

        // 6th press stays clamped at 5x
        Assert.Equal(ScrubPressOutcome.ShuttleStepped, shuttle.HandlePress(+1, 60_000, dur, true, t));
        Assert.Equal(5, shuttle.SpeedLevel);
    }

    [Fact]
    public void ShuttleMode_OppositeDirection_ReversesImmediatelyAt1x()
    {
        var shuttle = new ScrubShuttleController();
        long now = 1_000;
        long dur = 2_700_000;

        // Hold via OS key-repeat enters Shuttle 1x
        shuttle.HandlePress(+1, 300_000, dur, true, now);
        Assert.Equal(ScrubPressOutcome.ShuttleEntered, shuttle.HandlePress(+1, 300_000, dur, true, now + 220));
        shuttle.HandleKeyUp();

        // Step up to 3x
        shuttle.HandlePress(+1, 300_000, dur, true, now + 400); shuttle.HandleKeyUp();
        shuttle.HandlePress(+1, 300_000, dur, true, now + 600); shuttle.HandleKeyUp();
        Assert.Equal(3, shuttle.SpeedLevel);

        // Press Left -> immediately reverses to -1 at 1x
        Assert.Equal(ScrubPressOutcome.ShuttleStepped, shuttle.HandlePress(-1, 300_000, dur, true, now + 800));
        Assert.Equal(-1, shuttle.Direction);
        Assert.Equal(1, shuttle.SpeedLevel);
        Assert.Equal("1x", shuttle.SpeedLabel);
        Assert.Equal(300_000, shuttle.OriginMs);
    }

    [Fact]
    public void AdvanceTick_DetectsBoundaryInShuttleMode()
    {
        long dur = 2_700_000;
        var shuttle = new ScrubShuttleController();
        shuttle.HandlePress(-1, currentPosMs: 10_500, durationMs: dur, isCurrentlyPlaying: true, nowMs: 1_000, tapStepMs: 10_000);
        // Enter shuttle at 1x after hold (TargetMs is 500ms)
        var (_, entered, _) = shuttle.AdvanceTick(1_360, dur);
        Assert.True(entered);

        var (stillActive, _, hitBoundary) = shuttle.AdvanceTick(1_460, dur);
        Assert.True(stillActive);
        Assert.True(hitBoundary);
        Assert.Equal(0.0, shuttle.TargetMs);
    }
}
