using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Streams;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class ChapterBuilderTests
{
    [Fact]
    public void Builds_Contiguous_Chapters_From_IntroDb_Segments()
    {
        var segments = new List<IntroSkipSegment>
        {
            new() { Type = "recap", Label = "Pular Recapitulação", StartMs = 0, EndMs = 40_000 },
            new() { Type = "intro", Label = "Pular Abertura", StartMs = 120_000, EndMs = 210_000 },
            new() { Type = "outro", Label = "Pular Encerramento", StartMs = 2_400_000, EndMs = 2_520_000 }
        };

        var chapters = ChapterBuilder.BuildFromSkipSegments(segments, durationMs: 2_600_000);

        Assert.Equal(6, chapters.Count);
        Assert.Equal("Recapitulação", chapters[0].Title);
        Assert.Equal(0, chapters[0].StartMs);
        Assert.Equal(40_000, chapters[0].EndMs);
        Assert.Equal("Episódio Principal", chapters[1].Title);
        Assert.Equal("Abertura", chapters[2].Title);
        Assert.Equal("Parte 2", chapters[3].Title);
        Assert.Equal("Encerramento", chapters[4].Title);
        Assert.Equal("Cena Pós-Créditos", chapters[5].Title);
        Assert.Equal(2_600_000, chapters[5].EndMs);
    }

    [Fact]
    public void Generates_15_Minute_Acts_For_Feature_Films_Without_Skip_Segments()
    {
        var chapters = ChapterBuilder.BuildFromSkipSegments(Array.Empty<IntroSkipSegment>(), durationMs: 100 * 60_000L);

        Assert.True(chapters.Count >= 6);
        Assert.Equal("Capítulo 1", chapters[0].Title);
        Assert.Equal(0, chapters[0].StartMs);
        Assert.Equal(15 * 60_000L, chapters[0].EndMs);
        Assert.Equal(100 * 60_000L, chapters[^1].EndMs);
    }

    [Fact]
    public void Returns_Empty_For_Short_Videos_Without_Segments()
    {
        var chapters = ChapterBuilder.BuildFromSkipSegments(null, durationMs: 22 * 60_000L);
        Assert.Empty(chapters);
    }

    [Fact]
    public void Finds_Active_Chapter_For_Playback_Position()
    {
        var chapters = ChapterBuilder.BuildFromSkipSegments(null, durationMs: 90 * 60_000L);

        var c1 = ChapterBuilder.FindActiveChapter(chapters, 10 * 60_000L);
        var c2 = ChapterBuilder.FindActiveChapter(chapters, 20 * 60_000L);
        var last = ChapterBuilder.FindActiveChapter(chapters, 89 * 60_000L);

        Assert.NotNull(c1);
        Assert.Equal("Capítulo 1", c1!.Title);
        Assert.NotNull(c2);
        Assert.Equal("Capítulo 2", c2!.Title);
        Assert.NotNull(last);
        Assert.Equal(chapters[^1].Title, last!.Title);
    }
}
