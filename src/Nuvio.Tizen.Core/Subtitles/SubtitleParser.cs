using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Nuvio.Tizen.Core.Subtitles;

public enum SubtitleVerticalPosition
{
    Top,
    Middle,
    Bottom
}

public enum SubtitleHorizontalPosition
{
    Start,
    Center,
    End
}

public sealed record SubtitleRenderBlock(
    string PlainText,
    string MarkupText,
    SubtitleVerticalPosition Vertical = SubtitleVerticalPosition.Bottom,
    SubtitleHorizontalPosition Horizontal = SubtitleHorizontalPosition.Center);

public sealed record SubtitleRenderFrame(IReadOnlyList<SubtitleRenderBlock> Blocks)
{
    public static readonly SubtitleRenderFrame Empty = new(Array.Empty<SubtitleRenderBlock>());

    public bool IsEmpty => Blocks.Count == 0 || Blocks.All(b => string.IsNullOrWhiteSpace(b.PlainText));

    public string CombinedPlainText =>
        Blocks.Count == 0
            ? string.Empty
            : string.Join("\n", Blocks.Select(b => b.PlainText).Where(t => !string.IsNullOrWhiteSpace(t)));

    public string CacheKey
    {
        get
        {
            if (Blocks.Count == 0) return string.Empty;
            var sb = new StringBuilder(128);
            for (int i = 0; i < Blocks.Count; i++)
            {
                var b = Blocks[i];
                if (i > 0) sb.Append('\u001E');
                sb.Append((int)b.Vertical).Append(':').Append((int)b.Horizontal).Append(':').Append(b.MarkupText);
            }
            return sb.ToString();
        }
    }
}

public sealed record SubtitleCue(
    long StartMs,
    long EndMs,
    string Text,
    SubtitleVerticalPosition Vertical = SubtitleVerticalPosition.Bottom,
    SubtitleHorizontalPosition Horizontal = SubtitleHorizontalPosition.Center,
    string? MarkupText = null)
{
    public string EffectiveMarkup => string.IsNullOrEmpty(MarkupText) ? SubtitleParser.EscapeNuiMarkup(Text) : MarkupText!;
}

public sealed class SubtitleParser
{
    private static readonly Regex TimingLineRegex = new(
        @"(?<start>(?:\d{1,2}:)?\d{2}:\d{2}[,.]\d{1,3})\s*-->\s*(?<end>(?:\d{1,2}:)?\d{2}:\d{2}[,.]\d{1,3})(?<settings>.*)$",
        RegexOptions.Compiled);

    private static readonly Regex AssDialogueHeaderRegex = new(
        @"^\s*Dialogue\s*:",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex TtmlCueRegex = new(
        @"<p\b[^>]*\bbegin\s*=\s*[""'](?<start>[^""']+)[""'][^>]*\bend\s*=\s*[""'](?<end>[^""']+)[""'][^>]*>(?<body>.*?)</p>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex TtmlBrRegex = new(
        @"<br\s*/?>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AssOverrideBlockRegex = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex AssAnRegex = new(@"\\an([1-9])(?!\d)", RegexOptions.Compiled);
    private static readonly Regex AssLegacyARegex = new(@"\\a(10|11|[1-3]|[5-7]|9)(?!\d)", RegexOptions.Compiled);
    private static readonly Regex AssPosRegex = new(
        @"\\(?:pos|move)\(\s*(?<x>-?\d+(?:\.\d+)?)\s*,\s*(?<y>-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AssStyleTagRegex = new(
        @"\\(?:(?<style>[ibu])(?<val>\d*)(?![a-z])|(?<ctag>1?c)(?:&H(?<bgr>[0-9A-Fa-f]{1,8})&?|(?![a-z]))|(?<reset>r)(?![a-z]))",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex VttLineSettingRegex = new(@"\bline:(?<val>-?\d+(?:\.\d+)?)(?<pct>%?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VttPosSettingRegex = new(@"\bposition:(?<val>\d+(?:\.\d+)?)%", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VttAlignSettingRegex = new(@"\balign:(?<val>start|left|center|middle|end|right)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex HtmlTagRegex = new(
        @"<(?<close>/)?(?<tag>[a-zA-Z0-9._-]+)(?<attrs>[^>]*)>",
        RegexOptions.Compiled);
    private static readonly Regex HtmlColorAttrRegex = new(
        @"\bcolor\s*=\s*[""']?(?<color>#[0-9A-Fa-f]{6}|#[0-9A-Fa-f]{3}|[a-zA-Z]+)[""']?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex VttTimestampTagRegex = new(
        @"<(?:\d+:)?\d{1,2}:\d{2}(?:[.,]\d+)?>",
        RegexOptions.Compiled);

    private static readonly Regex TagStripRegex = new(
        @"(<[^>]+>|\{\\[^}]*\}|\{[^}]*\})",
        RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(
        @"[ \t]{2,}",
        RegexOptions.Compiled);

    private volatile IReadOnlyList<SubtitleCue> _cues = Array.Empty<SubtitleCue>();

    public IReadOnlyList<SubtitleCue> Cues => _cues;

    public void Clear() => _cues = Array.Empty<SubtitleCue>();

    public void ReplaceCues(IReadOnlyList<SubtitleCue>? cues)
    {
        _cues = cues is { Count: > 0 } ? cues : Array.Empty<SubtitleCue>();
    }

    public List<SubtitleCue> GetCuesNearPosition(long playbackPositionMs, int windowMs = 180_000, int maxCount = 90)
    {
        var cues = _cues;
        if (cues.Count == 0) return new List<SubtitleCue>();

        long minMs = Math.Max(0, playbackPositionMs - windowMs);
        long maxMs = playbackPositionMs + windowMs;
        var inWindow = cues.Where(c => c.StartMs >= minMs && c.StartMs <= maxMs).ToList();
        if (inWindow.Count <= maxCount) return inWindow;

        int closestIdx = 0;
        long bestDist = long.MaxValue;
        for (int i = 0; i < inWindow.Count; i++)
        {
            long d = Math.Abs(inWindow[i].StartMs - playbackPositionMs);
            if (d < bestDist)
            {
                bestDist = d;
                closestIdx = i;
            }
        }
        int start = Math.Max(0, closestIdx - maxCount / 2);
        if (start + maxCount > inWindow.Count) start = Math.Max(0, inWindow.Count - maxCount);
        return inWindow.GetRange(start, Math.Min(maxCount, inWindow.Count - start));
    }

    public int LoadFromString(string? content)
    {
        var parsed = ParseToList(content);
        _cues = parsed;
        return parsed.Count;
    }

    /// <summary>
    /// Portado de PlayerSubtitleUtils.sniffSubtitleMimeType (NuvioTV Android):
    /// detecta o formato real pelo conteúdo (WEBVTT, ASS/SSA, TTML ou SRT).
    /// </summary>
    public static string SniffFormat(string? content, string sourceUrl = "")
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return FormatFromUrl(sourceUrl);
        }

        var text = content.TrimStart('\uFEFF').TrimStart();
        if (text.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
        {
            return "VTT";
        }

        var head = text.Length > 4000 ? text[..4000] : text;
        if (head.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
            head.Contains("[V4+ Styles]", StringComparison.OrdinalIgnoreCase) ||
            head.Contains("[V4 Styles]", StringComparison.OrdinalIgnoreCase) ||
            AssDialogueHeaderRegex.IsMatch(head))
        {
            return "ASS";
        }

        var lowerHead = head.ToLowerInvariant();
        if ((lowerHead.StartsWith("<?xml") || lowerHead.Contains("<tt ")) &&
            (lowerHead.Contains("ttml") || lowerHead.Contains(":tt") || lowerHead.Contains("<tt ")))
        {
            return "TTML";
        }

        if (TimingLineRegex.IsMatch(head))
        {
            return "SRT";
        }

        return FormatFromUrl(sourceUrl);
    }

    private static string FormatFromUrl(string url)
    {
        var clean = (url ?? string.Empty).Split('#')[0].Split('?')[0].TrimEnd('/').ToLowerInvariant();
        if (clean.EndsWith(".vtt") || clean.EndsWith(".webvtt")) return "VTT";
        if (clean.EndsWith(".ass") || clean.EndsWith(".ssa")) return "ASS";
        if (clean.EndsWith(".ttml") || clean.EndsWith(".dfxp")) return "TTML";
        return "SRT";
    }

    public static List<SubtitleCue> ParseToList(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new List<SubtitleCue>();
        }

        var normalized = content
            .TrimStart('\uFEFF')
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');

        var format = SniffFormat(normalized);
        List<SubtitleCue> cues = format switch
        {
            "ASS" => ParseAssOrSsa(normalized),
            "TTML" => ParseTtml(normalized),
            _ => ParseSrtOrVtt(normalized)
        };

        if (cues.Count == 0 && format != "SRT")
        {
            cues = ParseSrtOrVtt(normalized);
        }
        if (cues.Count == 0 && format != "ASS")
        {
            cues = ParseAssOrSsa(normalized);
        }

        cues.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
        return cues;
    }

    /// <summary>
    /// Portado de MpvSubtitleText.kt + StyledSubtitlePresenter.kt:
    /// converte texto bruto de legenda embutida (do callback SubtitleUpdated da TV) em blocos posicionados 3x3 + markup.
    /// </summary>
    public static SubtitleRenderFrame ParseLiveEmbeddedFrame(string? rawText, bool filterSdh = false)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return SubtitleRenderFrame.Empty;
        }

        var normalized = rawText
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Replace(@"\N", "\n", StringComparison.Ordinal)
            .Replace(@"\n", "\n", StringComparison.Ordinal)
            .Replace(@"\h", "\u00A0", StringComparison.Ordinal);

        // Se o evento embutido vier com múltiplas linhas onde cada linha tem seu próprio {\anX}, separa por posição
        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        bool hasPerLinePositionTag = lines.Length > 1 && lines.Any(l => AssAnRegex.IsMatch(l) || AssPosRegex.IsMatch(l));

        var rawBlocks = new List<SubtitleRenderBlock>();
        if (hasPerLinePositionTag)
        {
            var currentV = SubtitleVerticalPosition.Bottom;
            var currentH = SubtitleHorizontalPosition.Center;
            foreach (var line in lines)
            {
                var (v, h, hasPos) = ExtractAssPosition(line, currentV, currentH, 1920f, 1080f);
                if (hasPos)
                {
                    currentV = v;
                    currentH = h;
                }
                var (plain, markup) = BuildFormattedText(line, filterSdh);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    rawBlocks.Add(new SubtitleRenderBlock(plain, markup, currentV, currentH));
                }
            }
        }
        else
        {
            var (v, h, _) = ExtractAssPosition(normalized, SubtitleVerticalPosition.Bottom, SubtitleHorizontalPosition.Center, 1920f, 1080f);
            var (plain, markup) = BuildFormattedText(normalized, filterSdh);
            if (!string.IsNullOrWhiteSpace(plain))
            {
                rawBlocks.Add(new SubtitleRenderBlock(plain, markup, v, h));
            }
        }

        return GroupRenderBlocks(rawBlocks);
    }

    private static List<SubtitleCue> ParseSrtOrVtt(string normalized)
    {
        var cues = new List<SubtitleCue>();
        var blocks = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawBlock in blocks)
        {
            var lines = rawBlock
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (lines.Length == 0) continue;

            if (lines[0].StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
                lines[0].StartsWith("NOTE", StringComparison.OrdinalIgnoreCase) ||
                lines[0].StartsWith("STYLE", StringComparison.OrdinalIgnoreCase) ||
                lines[0].StartsWith("REGION", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int timingIdx = -1;
            Match? timingMatch = null;
            for (int i = 0; i < Math.Min(lines.Length, 3); i++)
            {
                var m = TimingLineRegex.Match(lines[i]);
                if (m.Success)
                {
                    timingIdx = i;
                    timingMatch = m;
                    break;
                }
            }

            if (timingIdx < 0 || timingMatch is null || timingIdx + 1 >= lines.Length)
            {
                continue;
            }

            var startMs = ParseTimestampMs(timingMatch.Groups["start"].Value);
            var endMs = ParseTimestampMs(timingMatch.Groups["end"].Value);
            if (startMs < 0 || endMs <= startMs)
            {
                continue;
            }

            var vttSettings = timingMatch.Groups["settings"].Value;
            var (vPos, hPos) = ExtractVttSettingsPosition(vttSettings);

            var rawBody = string.Join("\n", lines.Skip(timingIdx + 1));
            var (finalV, finalH, _) = ExtractAssPosition(rawBody, vPos, hPos, 1920f, 1080f);

            var (plain, markup) = BuildFormattedText(rawBody, filterSdh: false);
            if (!string.IsNullOrWhiteSpace(plain))
            {
                cues.Add(new SubtitleCue(startMs, endMs, plain, finalV, finalH, markup));
            }
        }

        return cues;
    }

    private static List<SubtitleCue> ParseAssOrSsa(string normalized)
    {
        var cues = new List<SubtitleCue>();
        var lines = normalized.Split('\n');
        float playResX = 384f;
        float playResY = 288f;
        var styleAlignments = new Dictionary<string, (SubtitleVerticalPosition V, SubtitleHorizontalPosition H)>(StringComparer.OrdinalIgnoreCase);

        string currentSection = string.Empty;
        int styleNameIdx = 0;
        int styleAlignIdx = 18;
        bool isLegacySsaStyle = false;

        int startIdx = 1;
        int endIdx = 2;
        int styleColIdx = 3;
        int textIdx = 9;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(";", StringComparison.Ordinal)) continue;

            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                currentSection = line.ToLowerInvariant();
                isLegacySsaStyle = currentSection == "[v4 styles]";
                continue;
            }

            if (currentSection == "[script info]")
            {
                if (line.StartsWith("PlayResX:", StringComparison.OrdinalIgnoreCase) &&
                    float.TryParse(line[9..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float rx) && rx > 0)
                {
                    playResX = rx;
                }
                else if (line.StartsWith("PlayResY:", StringComparison.OrdinalIgnoreCase) &&
                         float.TryParse(line[9..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float ry) && ry > 0)
                {
                    playResY = ry;
                }
                continue;
            }

            if (currentSection is "[v4+ styles]" or "[v4 styles]")
            {
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    var cols = line[7..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                    for (int i = 0; i < cols.Length; i++)
                    {
                        if (cols[i] == "name") styleNameIdx = i;
                        else if (cols[i] == "alignment") styleAlignIdx = i;
                    }
                }
                else if (line.StartsWith("Style:", StringComparison.OrdinalIgnoreCase))
                {
                    var cols = line[6..].Split(',');
                    if (cols.Length > Math.Max(styleNameIdx, styleAlignIdx))
                    {
                        var styleName = cols[styleNameIdx].Trim();
                        if (int.TryParse(cols[styleAlignIdx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int alignVal))
                        {
                            var pos = isLegacySsaStyle ? MapLegacySsaAlignment(alignVal) : MapAssAnAlignment(alignVal);
                            styleAlignments[styleName] = pos;
                        }
                    }
                }
                continue;
            }

            if (currentSection == "[events]")
            {
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    var cols = line[7..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                    for (int i = 0; i < cols.Length; i++)
                    {
                        if (cols[i] == "start") startIdx = i;
                        else if (cols[i] == "end") endIdx = i;
                        else if (cols[i] == "style") styleColIdx = i;
                        else if (cols[i] == "text") textIdx = i;
                    }
                    continue;
                }

                if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var payload = line[9..].TrimStart();
                var parts = payload.Split(',', textIdx + 1);
                if (parts.Length <= Math.Max(textIdx, Math.Max(startIdx, endIdx)))
                {
                    continue;
                }

                long startMs = ParseTimestampMs(parts[startIdx]);
                long endMs = ParseTimestampMs(parts[endIdx]);
                if (startMs < 0 || endMs <= startMs)
                {
                    continue;
                }

                var defaultV = SubtitleVerticalPosition.Bottom;
                var defaultH = SubtitleHorizontalPosition.Center;
                if (styleColIdx >= 0 && styleColIdx < parts.Length)
                {
                    var styleName = parts[styleColIdx].Trim().TrimStart('*');
                    if (styleAlignments.TryGetValue(styleName, out var stPos))
                    {
                        defaultV = stPos.V;
                        defaultH = stPos.H;
                    }
                }

                var rawText = parts[textIdx]
                    .Replace(@"\N", "\n", StringComparison.Ordinal)
                    .Replace(@"\n", "\n", StringComparison.Ordinal)
                    .Replace(@"\h", "\u00A0", StringComparison.Ordinal);

                var (vPos, hPos, _) = ExtractAssPosition(rawText, defaultV, defaultH, playResX, playResY);
                var (plain, markup) = BuildFormattedText(rawText, filterSdh: false);
                if (!string.IsNullOrWhiteSpace(plain))
                {
                    cues.Add(new SubtitleCue(startMs, endMs, plain, vPos, hPos, markup));
                }
            }
        }

        return cues;
    }

    private static List<SubtitleCue> ParseTtml(string normalized)
    {
        var cues = new List<SubtitleCue>();
        foreach (Match m in TtmlCueRegex.Matches(normalized))
        {
            long startMs = ParseTimestampMs(m.Groups["start"].Value);
            long endMs = ParseTimestampMs(m.Groups["end"].Value);
            if (startMs < 0 || endMs <= startMs) continue;

            var body = TtmlBrRegex.Replace(m.Groups["body"].Value, "\n");
            var (plain, markup) = BuildFormattedText(body, filterSdh: false);
            if (!string.IsNullOrWhiteSpace(plain))
            {
                cues.Add(new SubtitleCue(startMs, endMs, plain, SubtitleVerticalPosition.Bottom, SubtitleHorizontalPosition.Center, markup));
            }
        }

        return cues;
    }

    public SubtitleRenderFrame FindActiveFrame(long playbackPositionMs, int delayOffsetMs = 0, bool filterSdh = false)
    {
        var cues = _cues;
        if (cues.Count == 0 || playbackPositionMs < 0)
        {
            return SubtitleRenderFrame.Empty;
        }

        long targetMs = playbackPositionMs - delayOffsetMs;
        if (targetMs < 0)
        {
            return SubtitleRenderFrame.Empty;
        }

        int lo = 0;
        int hi = cues.Count - 1;
        int candidate = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (cues[mid].StartMs <= targetMs)
            {
                candidate = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (candidate < 0)
        {
            return SubtitleRenderFrame.Empty;
        }

        var blocks = new List<SubtitleRenderBlock>(4);
        // Varre um pouco para trás para capturar cues mais longos (ex.: placas/créditos no topo que duram vários segundos)
        int scanStart = Math.Max(0, candidate - 12);
        int scanEnd = Math.Min(cues.Count - 1, candidate + 2);
        for (int i = scanStart; i <= scanEnd; i++)
        {
            var cue = cues[i];
            if (targetMs >= cue.StartMs && targetMs <= cue.EndMs)
            {
                string plain = cue.Text;
                string markup = cue.EffectiveMarkup;
                if (filterSdh)
                {
                    plain = SubtitleSdhFilter.FilterPlainText(plain);
                    if (string.IsNullOrWhiteSpace(plain)) continue;
                    markup = EscapeNuiMarkup(plain);
                }

                blocks.Add(new SubtitleRenderBlock(plain, markup, cue.Vertical, cue.Horizontal));
            }
        }

        return GroupRenderBlocks(blocks);
    }

    public string FindActiveText(long playbackPositionMs, int delayOffsetMs = 0)
    {
        return FindActiveFrame(playbackPositionMs, delayOffsetMs).CombinedPlainText;
    }

    private static SubtitleRenderFrame GroupRenderBlocks(List<SubtitleRenderBlock> blocks)
    {
        if (blocks.Count == 0) return SubtitleRenderFrame.Empty;

        var grouped = new Dictionary<(SubtitleVerticalPosition, SubtitleHorizontalPosition), (List<string> Plain, List<string> Markup)>();
        var order = new List<(SubtitleVerticalPosition, SubtitleHorizontalPosition)>();

        foreach (var b in blocks)
        {
            if (string.IsNullOrWhiteSpace(b.PlainText)) continue;
            var key = (b.Vertical, b.Horizontal);
            if (!grouped.TryGetValue(key, out var bucket))
            {
                bucket = (new List<string>(), new List<string>());
                grouped[key] = bucket;
                order.Add(key);
            }

            if (!bucket.Plain.Contains(b.PlainText, StringComparer.Ordinal))
            {
                bucket.Plain.Add(b.PlainText);
                bucket.Markup.Add(b.MarkupText);
            }
        }

        if (order.Count == 0) return SubtitleRenderFrame.Empty;

        var result = new List<SubtitleRenderBlock>(order.Count);
        foreach (var key in order)
        {
            var (plainList, markupList) = grouped[key];
            result.Add(new SubtitleRenderBlock(
                PlainText: string.Join("\n", plainList),
                MarkupText: string.Join("\n", markupList),
                Vertical: key.Item1,
                Horizontal: key.Item2));
        }

        return new SubtitleRenderFrame(result);
    }

    private static (SubtitleVerticalPosition V, SubtitleHorizontalPosition H) ExtractVttSettingsPosition(string settings)
    {
        var v = SubtitleVerticalPosition.Bottom;
        var h = SubtitleHorizontalPosition.Center;
        if (string.IsNullOrWhiteSpace(settings)) return (v, h);

        var lineMatch = VttLineSettingRegex.Match(settings);
        if (lineMatch.Success &&
            float.TryParse(lineMatch.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float lineVal))
        {
            bool isPct = lineMatch.Groups["pct"].Value == "%";
            if (isPct)
            {
                float frac = lineVal / 100f;
                v = frac < (1f / 3f) ? SubtitleVerticalPosition.Top
                    : frac <= (2f / 3f) ? SubtitleVerticalPosition.Middle
                    : SubtitleVerticalPosition.Bottom;
            }
            else
            {
                // Portado de StyledSubtitlePresenter.kt: line >= 0 -> TOP, line < 0 -> BOTTOM
                v = lineVal >= 0f ? SubtitleVerticalPosition.Top : SubtitleVerticalPosition.Bottom;
            }
        }

        var posMatch = VttPosSettingRegex.Match(settings);
        if (posMatch.Success &&
            float.TryParse(posMatch.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float posVal))
        {
            float frac = posVal / 100f;
            h = frac < (1f / 3f) ? SubtitleHorizontalPosition.Start
                : frac > (2f / 3f) ? SubtitleHorizontalPosition.End
                : SubtitleHorizontalPosition.Center;
        }

        var alignMatch = VttAlignSettingRegex.Match(settings);
        if (alignMatch.Success)
        {
            h = alignMatch.Groups["val"].Value.ToLowerInvariant() switch
            {
                "start" or "left" => SubtitleHorizontalPosition.Start,
                "end" or "right" => SubtitleHorizontalPosition.End,
                _ => SubtitleHorizontalPosition.Center
            };
        }

        return (v, h);
    }

    private static (SubtitleVerticalPosition V, SubtitleHorizontalPosition H, bool Found) ExtractAssPosition(
        string text,
        SubtitleVerticalPosition defaultV,
        SubtitleHorizontalPosition defaultH,
        float playResX,
        float playResY)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('{'))
        {
            return (defaultV, defaultH, false);
        }

        var v = defaultV;
        var h = defaultH;
        bool found = false;

        foreach (Match block in AssOverrideBlockRegex.Matches(text))
        {
            var val = block.Value;

            var anMatches = AssAnRegex.Matches(val);
            if (anMatches.Count > 0 && int.TryParse(anMatches[^1].Groups[1].Value, out int an))
            {
                (v, h) = MapAssAnAlignment(an);
                found = true;
            }
            else
            {
                var aMatches = AssLegacyARegex.Matches(val);
                if (aMatches.Count > 0 && int.TryParse(aMatches[^1].Groups[1].Value, out int legacyA))
                {
                    (v, h) = MapLegacySsaAlignment(legacyA);
                    found = true;
                }
            }

            var posMatch = AssPosRegex.Match(val);
            if (posMatch.Success &&
                float.TryParse(posMatch.Groups["x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float px) &&
                float.TryParse(posMatch.Groups["y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float py))
            {
                float refX = playResX > 10f ? playResX : 384f;
                float refY = playResY > 10f ? playResY : 288f;
                if (px > refX) refX = 1920f;
                if (py > refY) refY = 1080f;

                float yFrac = py / refY;
                float xFrac = px / refX;

                v = yFrac < (1f / 3f) ? SubtitleVerticalPosition.Top
                    : yFrac <= (2f / 3f) ? SubtitleVerticalPosition.Middle
                    : SubtitleVerticalPosition.Bottom;

                h = xFrac < (1f / 3f) ? SubtitleHorizontalPosition.Start
                    : xFrac > (2f / 3f) ? SubtitleHorizontalPosition.End
                    : SubtitleHorizontalPosition.Center;

                found = true;
            }
        }

        return (v, h, found);
    }

    private static (SubtitleVerticalPosition V, SubtitleHorizontalPosition H) MapAssAnAlignment(int an)
    {
        var v = an switch
        {
            >= 7 and <= 9 => SubtitleVerticalPosition.Top,
            >= 4 and <= 6 => SubtitleVerticalPosition.Middle,
            _ => SubtitleVerticalPosition.Bottom
        };
        var h = (an % 3) switch
        {
            1 => SubtitleHorizontalPosition.Start,
            0 => SubtitleHorizontalPosition.End,
            _ => SubtitleHorizontalPosition.Center
        };
        return (v, h);
    }

    private static (SubtitleVerticalPosition V, SubtitleHorizontalPosition H) MapLegacySsaAlignment(int a)
    {
        var v = a switch
        {
            5 or 6 or 7 => SubtitleVerticalPosition.Top,
            9 or 10 or 11 => SubtitleVerticalPosition.Middle,
            _ => SubtitleVerticalPosition.Bottom
        };
        var h = (a % 4) switch
        {
            1 => SubtitleHorizontalPosition.Start,
            3 => SubtitleHorizontalPosition.End,
            _ => SubtitleHorizontalPosition.Center
        };
        return (v, h);
    }

    private static (string Plain, string Markup) BuildFormattedText(string raw, bool filterSdh)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (string.Empty, string.Empty);

        // Remove WebVTT inline timestamps like <00:01:02.345>
        var cleanedRaw = VttTimestampTagRegex.Replace(raw, string.Empty);
        cleanedRaw = SubtitleMojibakeSanitizer.Sanitize(cleanedRaw);

        // Plain text (usado para medição de largura, busca de fala e validação de idioma)
        var plainLines = cleanedRaw
            .Split('\n')
            .Select(CleanLine)
            .Where(static l => !string.IsNullOrWhiteSpace(l));
        var plain = string.Join("\n", plainLines).Trim();

        if (filterSdh)
        {
            plain = SubtitleSdhFilter.FilterPlainText(plain);
            if (string.IsNullOrWhiteSpace(plain)) return (string.Empty, string.Empty);
            return (plain, EscapeNuiMarkup(plain));
        }

        if (string.IsNullOrWhiteSpace(plain)) return (string.Empty, string.Empty);

        // Se não tem nenhuma tag de estilo inline (ASS ou HTML), retorna markup escapado direto (zero overhead)
        bool hasMarkupTags = cleanedRaw.Contains('{') || cleanedRaw.Contains('<');
        if (!hasMarkupTags)
        {
            return (plain, EscapeNuiMarkup(plain));
        }

        var markup = ConvertInlineFormattingToNuiMarkup(cleanedRaw);
        if (string.IsNullOrWhiteSpace(markup))
        {
            markup = EscapeNuiMarkup(plain);
        }

        return (plain, markup);
    }

    private static string ConvertInlineFormattingToNuiMarkup(string raw)
    {
        bool italic = false;
        bool bold = false;
        bool underline = false;
        string? colorHex = null;

        var linesOut = new List<string>();
        foreach (var rawLine in raw.Split('\n'))
        {
            var sb = new StringBuilder(rawLine.Length + 32);
            int cursor = 0;

            void AppendStyledSegment(string seg)
            {
                if (string.IsNullOrEmpty(seg)) return;
                var decoded = WebUtility.HtmlDecode(seg).Replace('\u00A0', ' ');
                decoded = MultiSpaceRegex.Replace(decoded, " ");
                if (decoded.Length == 0) return;

                var escaped = EscapeNuiMarkup(decoded);
                if (!italic && !bold && !underline && colorHex is null)
                {
                    sb.Append(escaped);
                    return;
                }

                if (colorHex is not null) sb.Append($"<color value='{colorHex}'>");
                if (bold) sb.Append("<b>");
                if (italic) sb.Append("<i>");
                if (underline) sb.Append("<u>");
                sb.Append(escaped);
                if (underline) sb.Append("</u>");
                if (italic) sb.Append("</i>");
                if (bold) sb.Append("</b>");
                if (colorHex is not null) sb.Append("</color>");
            }

            // Encontra blocos ASS {...} e tags HTML <...> em ordem
            var tokens = new List<(int Index, int Length, bool IsAss, Match Match)>();
            foreach (Match m in AssOverrideBlockRegex.Matches(rawLine))
                tokens.Add((m.Index, m.Length, true, m));
            foreach (Match m in HtmlTagRegex.Matches(rawLine))
                tokens.Add((m.Index, m.Length, false, m));

            tokens.Sort((a, b) => a.Index.CompareTo(b.Index));

            foreach (var tok in tokens)
            {
                if (tok.Index < cursor) continue;
                if (tok.Index > cursor)
                {
                    AppendStyledSegment(rawLine.Substring(cursor, tok.Index - cursor));
                }

                if (tok.IsAss)
                {
                    foreach (Match tag in AssStyleTagRegex.Matches(tok.Match.Value))
                    {
                        if (tag.Groups["style"].Success)
                        {
                            bool enabled = tag.Groups["val"].Value != "0";
                            switch (tag.Groups["style"].Value.ToLowerInvariant())
                            {
                                case "i": italic = enabled; break;
                                case "b": bold = enabled; break;
                                case "u": underline = enabled; break;
                            }
                        }
                        else if (tag.Groups["ctag"].Success)
                        {
                            var bgr = tag.Groups["bgr"].Value;
                            colorHex = string.IsNullOrEmpty(bgr) ? null : AssBgrToRgbHex(bgr);
                        }
                        else if (tag.Groups["reset"].Success)
                        {
                            italic = false;
                            bold = false;
                            underline = false;
                            colorHex = null;
                        }
                    }
                }
                else
                {
                    bool isClose = tok.Match.Groups["close"].Success;
                    var tagName = tok.Match.Groups["tag"].Value.ToLowerInvariant();
                    switch (tagName)
                    {
                        case "i" or "em":
                            italic = !isClose;
                            break;
                        case "b" or "strong":
                            bold = !isClose;
                            break;
                        case "u":
                            underline = !isClose;
                            break;
                        case "font":
                            if (isClose)
                            {
                                colorHex = null;
                            }
                            else
                            {
                                var cm = HtmlColorAttrRegex.Match(tok.Match.Groups["attrs"].Value);
                                if (cm.Success)
                                {
                                    colorHex = NormalizeHtmlColorToHex(cm.Groups["color"].Value);
                                }
                            }
                            break;
                    }
                }

                cursor = tok.Index + tok.Length;
            }

            if (cursor < rawLine.Length)
            {
                AppendStyledSegment(rawLine[cursor..]);
            }

            var built = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(built))
            {
                linesOut.Add(built);
            }
        }

        return string.Join("\n", linesOut);
    }

    private static string? AssBgrToRgbHex(string bgrHex)
    {
        var padded = bgrHex.Length > 6 ? bgrHex[^6..] : bgrHex.PadLeft(6, '0');
        if (!int.TryParse(padded, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int bgr))
        {
            return null;
        }
        int r = bgr & 0xFF;
        int g = (bgr >> 8) & 0xFF;
        int b = (bgr >> 16) & 0xFF;
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static string? NormalizeHtmlColorToHex(string rawColor)
    {
        var c = rawColor.Trim();
        if (c.StartsWith('#'))
        {
            if (c.Length == 7) return c.ToUpperInvariant();
            if (c.Length == 4)
            {
                return $"#{c[1]}{c[1]}{c[2]}{c[2]}{c[3]}{c[3]}".ToUpperInvariant();
            }
            return null;
        }

        return c.ToLowerInvariant() switch
        {
            "white" => "#FFFFFF",
            "yellow" => "#FFD700",
            "cyan" or "aqua" => "#00E5FF",
            "red" => "#FF5C5C",
            "lime" or "green" => "#00FF88",
            "magenta" or "fuchsia" => "#FF66FF",
            "orange" => "#FFA500",
            "silver" or "gray" or "grey" => "#D9D9D9",
            _ => null
        };
    }

    public static string EscapeNuiMarkup(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    private static string CleanLine(string line)
    {
        var cleaned = TagStripRegex.Replace(line, string.Empty);
        cleaned = WebUtility.HtmlDecode(cleaned);
        cleaned = cleaned.Replace('\u00A0', ' ');
        cleaned = MultiSpaceRegex.Replace(cleaned, " ");
        return cleaned.Trim();
    }

    private static long ParseTimestampMs(string raw)
    {
        var normalized = (raw ?? string.Empty).Trim().Replace(',', '.');
        if (normalized.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
            !normalized.Contains(':') &&
            double.TryParse(normalized[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double secOnly))
        {
            return (long)Math.Round(secOnly * 1000.0);
        }

        var parts = normalized.Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return -1;
        }

        int hours = 0;
        int minutes;
        double seconds;

        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out hours) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
            {
                return -1;
            }
        }
        else
        {
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
            {
                return -1;
            }
        }

        if (hours < 0 || minutes < 0 || seconds < 0)
        {
            return -1;
        }

        return (long)Math.Round(((hours * 3600.0) + (minutes * 60.0) + seconds) * 1000.0);
    }
}
