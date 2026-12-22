using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Streams;

/// <summary>
/// Builds a clean contiguous chapter timeline from IntroDB skip intervals (Recap, Intro, Outro, Credits)
/// and total media duration, or falls back to timed acts for long movies so the player seek bar and
/// ChaptersSidePanel always stay structured and navigable.
/// </summary>
public static class ChapterBuilder
{
    public static List<PlayerChapterItem> BuildFromSkipSegments(
        IReadOnlyList<IntroSkipSegment>? segments,
        long durationMs)
    {
        var result = new List<PlayerChapterItem>();
        if (durationMs <= 0) return result;

        var valid = (segments ?? Array.Empty<IntroSkipSegment>())
            .Where(s => s.StartMs >= 0 && s.EndMs > s.StartMs && s.StartMs < durationMs)
            .OrderBy(s => s.StartMs)
            .ToList();

        if (valid.Count > 0)
        {
            long cursor = 0;
            int idx = 1;
            int mainPart = 1;

            foreach (var seg in valid)
            {
                long segStart = Math.Max(cursor, seg.StartMs);
                long segEnd = Math.Min(durationMs, seg.EndMs);
                if (segEnd <= segStart) continue;

                if (segStart - cursor >= 15_000)
                {
                    string preTitle;
                    if (cursor == 0 && seg.Type is "intro" or "opening")
                    {
                        preTitle = "Prólogo";
                    }
                    else
                    {
                        int partNum = mainPart++;
                        preTitle = partNum == 1 ? "Episódio Principal" : $"Parte {partNum}";
                    }
                    result.Add(new PlayerChapterItem
                    {
                        Index = idx++,
                        Title = preTitle,
                        StartMs = cursor,
                        EndMs = segStart
                    });
                }

                var segName = seg.Type.ToLowerInvariant() switch
                {
                    "recap" => "Recapitulação",
                    "intro" or "op" or "opening" => "Abertura",
                    "outro" or "ed" or "ending" => "Encerramento",
                    "credits" or "movie-credits" => "Créditos",
                    _ => seg.Label.Replace("Pular ", string.Empty, StringComparison.OrdinalIgnoreCase)
                };

                result.Add(new PlayerChapterItem
                {
                    Index = idx++,
                    Title = segName,
                    StartMs = segStart,
                    EndMs = segEnd
                });
                cursor = segEnd;
            }

            if (durationMs - cursor >= 15_000)
            {
                result.Add(new PlayerChapterItem
                {
                    Index = idx,
                    Title = result.Any(c => c.Title is "Encerramento" or "Créditos") ? "Cena Pós-Créditos" : "Episódio Principal",
                    StartMs = cursor,
                    EndMs = durationMs
                });
            }

            return result;
        }

        // For feature films (>= 45 min) without IntroDB intervals, generate clean 15-minute navigation chapters
        if (durationMs >= 45 * 60_000L)
        {
            const long chunkMs = 15 * 60_000L;
            int idx = 1;
            for (long pos = 0; pos < durationMs; pos += chunkMs)
            {
                long end = Math.Min(durationMs, pos + chunkMs);
                if (durationMs - end < 5 * 60_000L) end = durationMs;
                result.Add(new PlayerChapterItem
                {
                    Index = idx,
                    Title = $"Capítulo {idx}",
                    StartMs = pos,
                    EndMs = end
                });
                idx++;
                if (end >= durationMs) break;
            }
        }

        return result;
    }

    public static PlayerChapterItem? FindActiveChapter(IReadOnlyList<PlayerChapterItem> chapters, long positionMs)
    {
        if (chapters.Count == 0 || positionMs < 0) return null;
        for (int i = 0; i < chapters.Count; i++)
        {
            var c = chapters[i];
            bool isLast = i == chapters.Count - 1;
            if (positionMs >= c.StartMs && (positionMs < c.EndMs || isLast))
            {
                return c;
            }
        }
        return chapters[0];
    }
}
