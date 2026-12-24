using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Streams;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class StreamMetadataParserTests
{
    [Fact]
    public void Parse_ExtractsCleanNameResolutionQualityHdrAudioCodecSizeAndGroup()
    {
        var stream = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] Torrentio\n4K DV",
            Title = "Dark.Matter.2024.S01E01.2160p.ATVP.WEB-DL.DDP5.1.Atmos.DV.HDR10+.H.265-NTb.mkv\n👤 142 💾 6.42 GB ⚙️ Torrentio 🇧🇷 Dual",
            Url = "https://debrid.local/stream/1"
        };

        var parsed = StreamMetadataParser.Parse(stream);

        Assert.Equal("Dark Matter 2024 S01E01", parsed.CleanName);
        Assert.Equal("4K", parsed.Resolution);
        Assert.Equal("WEB-DL", parsed.Quality);
        Assert.True(parsed.HasDolbyVision);
        Assert.Equal("HDR10+", parsed.HdrFormat);
        Assert.Equal("HEVC", parsed.VideoCodec);
        Assert.True(parsed.HasDolbyAtmos);
        Assert.Equal("DD+", parsed.AudioCodec);
        Assert.Equal("5.1", parsed.AudioChannels);
        Assert.Equal("NTb", parsed.ReleaseGroup);
        Assert.Equal("RD+", parsed.DebridService);
        Assert.Equal(142, parsed.Seeders);
        Assert.NotNull(parsed.FileSizeBytes);
        Assert.Equal("6.4 GB", StreamMetadataParser.FormatBytes(parsed.FileSizeBytes!.Value));
        Assert.Equal("PT-BR · DUAL", parsed.LanguageTag);
    }

    [Fact]
    public void Parse_ExtractsAnimeFansubGroup1080pRemuxAndTrueHd71()
    {
        var stream = new AddonStreamItem
        {
            AddonName = "AIOStreams",
            Name = "TB+ 1080p",
            Title = "[SubsPlease] Diarios de uma Apotecaria - 07 (1080p) BluRay REMUX TrueHD 7.1 10bit FLAC [A1B2C3D4].mkv",
            VideoSize = 2_450_000_000L,
            Url = "https://cdn.local/ep07.mkv"
        };

        var parsed = StreamMetadataParser.Parse(stream);

        Assert.Equal("1080p", parsed.Resolution);
        Assert.Equal("REMUX", parsed.Quality);
        Assert.True(parsed.HasTenBit);
        Assert.Equal("TrueHD", parsed.AudioCodec);
        Assert.Equal("7.1", parsed.AudioChannels);
        Assert.Equal("SubsPlease", parsed.ReleaseGroup);
        Assert.Equal("TB+", parsed.DebridService);
        Assert.Equal(2_450_000_000L, parsed.FileSizeBytes);
        Assert.Contains("Apotecaria", parsed.CleanName);
    }
}
