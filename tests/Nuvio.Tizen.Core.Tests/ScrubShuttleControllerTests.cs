using Nuvio.Tizen.Core.Utils;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class ScrubShuttleControllerTests
{
    [Fact]
    public void HandlePress_StepsSpeedFrom1xTo5x_AndClampsAt5x()
    {
        var shuttle = new ScrubShuttleController();
        long now = 1_000;
        long dur = 2_700_000; // 45 min

        for (int expected = 1; expected <= 5; expected++)
        {
            Assert.True(shuttle.HandlePress(+1, currentPosMs: 60_000, durationMs: dur, isCurrentlyPlaying: true, nowMs: now));
            Assert.True(shuttle.IsActive);
            Assert.Equal(+1, shuttle.Direction);
            Assert.Equal(expected, shuttle.SpeedLevel);
            Assert.Equal($"{expected}x", shuttle.SpeedLabel);
            shuttle.HandleKeyUp();
            now += 150;
        }

        // 6th press keeps speed clamped at 5x
        Assert.True(shuttle.HandlePress(+1, currentPosMs: 60_000, durationMs: dur, isCurrentlyPlaying: true, nowMs: now));
        Assert.Equal(5, shuttle.SpeedLevel);
        Assert.Equal("5x", shuttle.SpeedLabel);
    }

    [Fact]
    public void HandlePress_IgnoresOsKeyRepeatWhileButtonStillHeld()
    {
        var shuttle = new ScrubShuttleController();

        Assert.True(shuttle.HandlePress(+1, 30_000, 2_700_000, true, nowMs: 1_000));
        Assert.Equal(1, shuttle.SpeedLevel);

        // OS key-repeat without KeyUp must NOT jump 1x -> 2x
        Assert.False(shuttle.HandlePress(+1, 30_000, 2_700_000, true, nowMs: 1_120));
        Assert.False(shuttle.HandlePress(+1, 30_000, 2_700_000, true, nowMs: 1_240));
        Assert.Equal(1, shuttle.SpeedLevel);

        // After KeyUp, next press cleanly advances to 2x
        shuttle.HandleKeyUp();
        Assert.True(shuttle.HandlePress(+1, 30_000, 2_700_000, true, nowMs: 1_400));
        Assert.Equal(2, shuttle.SpeedLevel);
    }

    [Fact]
    public void HandlePress_OppositeDirection_ReversesImmediatelyAt1x()
    {
        var shuttle = new ScrubShuttleController();
        long now = 1_000;

        shuttle.HandlePress(+1, 300_000, 2_700_000, true, now); shuttle.HandleKeyUp(); now += 150;
        shuttle.HandlePress(+1, 300_000, 2_700_000, true, now); shuttle.HandleKeyUp(); now += 150;
        shuttle.HandlePress(+1, 300_000, 2_700_000, true, now); shuttle.HandleKeyUp(); now += 150;
        Assert.Equal(+1, shuttle.Direction);
        Assert.Equal(3, shuttle.SpeedLevel);

        // Press Left -> reverses immediately to -1 at 1x
        Assert.True(shuttle.HandlePress(-1, 300_000, 2_700_000, true, now));
        Assert.Equal(-1, shuttle.Direction);
        Assert.Equal(1, shuttle.SpeedLevel);
        Assert.Equal("1x", shuttle.SpeedLabel);
        Assert.Equal(300_000, shuttle.OriginMs);
    }

    [Fact]
    public void AdvanceTick_AdvancesFasterAtHigherLevels_AndDetectsBoundaries()
    {
        long dur = 2_700_000; // 45 min (scale = 1.0)
        double s1 = ScrubShuttleController.ComputeSpeedMsPerSec(dur, 1);
        double s5 = ScrubShuttleController.ComputeSpeedMsPerSec(dur, 5);
        Assert.True(s5 > s1 * 10);

        // Trailer (2 min) scales gently so 1x stays controllable
        double trailerS1 = ScrubShuttleController.ComputeSpeedMsPerSec(120_000, 1);
        Assert.True(trailerS1 < s1);

        // Boundary check at 0ms while rewinding
        var shuttle = new ScrubShuttleController();
        shuttle.HandlePress(-1, currentPosMs: 500, durationMs: dur, isCurrentlyPlaying: true, nowMs: 1_000);
        var (stillActive, hitBoundary) = shuttle.AdvanceTick(nowMs: 1_100, durationMs: dur);
        Assert.True(stillActive);
        Assert.True(hitBoundary);
        Assert.Equal(0.0, shuttle.TargetMs);
    }
}
