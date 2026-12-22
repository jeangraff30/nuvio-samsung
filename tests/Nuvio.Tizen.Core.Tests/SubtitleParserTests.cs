using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class SubtitleParserTests
{
    [Fact]
    public void Parses_Srt_Strips_Tags_And_Applies_Delay()
    {
        const string srt = """
            1
            00:00:01,000 --> 00:00:03,500
            <i>{\an8}Olá, Tizen 9!</i>

            2
            00:00:05,000 --> 00:00:07,000
            Segunda linha &amp; teste
            """;

        var parser = new SubtitleParser();
        int count = parser.LoadFromString(srt);

        Assert.Equal(2, count);
        Assert.Equal(string.Empty, parser.FindActiveText(500));
        Assert.Equal("Olá, Tizen 9!", parser.FindActiveText(1500));
        Assert.Equal("Segunda linha & teste", parser.FindActiveText(5500));

        // +1000ms delay pushes cue #1 from 1000..3500 to 2000..4500
        Assert.Equal(string.Empty, parser.FindActiveText(1500, delayOffsetMs: 1000));
        Assert.Equal("Olá, Tizen 9!", parser.FindActiveText(4000, delayOffsetMs: 1000));
    }

    [Fact]
    public void Parses_WebVtt_With_Short_And_Full_Timestamps()
    {
        const string vtt = """
            WEBVTT

            00:10.000 --> 00:12.500
            Cue curto

            01:00:00.000 --> 01:00:02.000
            <b>Cue longo</b>
            """;

        var parser = new SubtitleParser();
        int count = parser.LoadFromString(vtt);

        Assert.Equal(2, count);
        Assert.Equal("Cue curto", parser.FindActiveText(11_000));
        Assert.Equal("Cue longo", parser.FindActiveText(3_601_000));
    }

    [Fact]
    public void GetCuesNearPosition_Returns_Cues_Within_Sync_Window()
    {
        const string srt = """
            1
            00:00:10,000 --> 00:00:12,000
            Fala inicial

            2
            00:05:00,000 --> 00:05:03,000
            Fala do meio

            3
            00:05:20,000 --> 00:05:24,000
            Fala próxima

            4
            00:20:00,000 --> 00:20:02,000
            Fala distante
            """;

        var parser = new SubtitleParser();
        parser.LoadFromString(srt);

        var nearby = parser.GetCuesNearPosition(playbackPositionMs: 310_000, windowMs: 60_000);
        Assert.Equal(2, nearby.Count);
        Assert.Equal("Fala do meio", nearby[0].Text);
        Assert.Equal("Fala próxima", nearby[1].Text);
    }
}
