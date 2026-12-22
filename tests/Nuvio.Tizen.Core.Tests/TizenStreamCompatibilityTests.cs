using Nuvio.Tizen.Core.Streams;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class TizenStreamCompatibilityTests
{
    [Fact]
    public void Flags_DolbyVision_Profile5_Without_Hdr10_Fallback()
    {
        var report = TizenStreamCompatibility.Analyze("Movie.2025.2160p.WEB-DL.DV.P5.DDP5.1.H265.mkv");

        Assert.False(report.IsSafe);
        Assert.Contains("Profile 5", report.VideoFormat);
        Assert.Contains(report.Warnings, w => w.Contains("roxa/verde", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Accepts_DolbyVision_With_Hdr10_Fallback_And_Eac3()
    {
        var report = TizenStreamCompatibility.Analyze("Movie.2025.2160p.DV.HDR10.DDP.5.1.Atmos.mkv");

        Assert.True(report.IsSafe);
        Assert.Empty(report.Warnings);
    }

    [Fact]
    public void Flags_Dts_And_TrueHd_Without_Safe_Fallback_Audio()
    {
        var dts = TizenStreamCompatibility.Analyze("Movie.2025.1080p.BluRay.DTS-HD.MA.5.1.x264.mkv");
        Assert.False(dts.IsSafe);
        Assert.Contains(dts.Warnings, w => w.Contains("DTS/TrueHD", StringComparison.OrdinalIgnoreCase));

        var trueHd = TizenStreamCompatibility.Analyze("Movie.2025.2160p.Remux.HDR10.TrueHD.7.1.mkv");
        Assert.False(trueHd.IsSafe);
        Assert.Contains(trueHd.Warnings, w => w.Contains("DTS/TrueHD", StringComparison.OrdinalIgnoreCase));
    }
}
