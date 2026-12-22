using System.Text.RegularExpressions;

namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Portado de SubtitleSdhFilter.kt (NuvioTV Android): remove descrições de áudio/SDH como [música], (suspiro), >> NOME: e JOHN:.
/// </summary>
public static class SubtitleSdhFilter
{
    private static readonly Regex SquareBrackets = new(@"\[[^\]]*\][ \t]*", RegexOptions.Compiled);
    private static readonly Regex SpeakerChevrons = new(@"[<>]{2,}[ \t]*", RegexOptions.Compiled);
    private static readonly Regex Parentheses = new(
        @"(?:\((?=[A-Za-zÀ-ÿ0-9 '#.,""\\\- \r\n]*\))(?![0-9]*\))[^)]*\)|\uFF08(?=[A-Za-zÀ-ÿ0-9 '#.,""\\\- \r\n]*\uFF09)(?![0-9]*\uFF09)[^\uFF09]*\uFF09)[ \t]*",
        RegexOptions.Compiled);
    private static readonly Regex SpeakerLabel = new(
        @"(?m)^([ \t]*-[ \t]*)?([A-Za-zÀ-ÿ0-9 ()'#.,]+|\[[^\]\r\n]*\]):(?=\s|$)[ \t]*",
        RegexOptions.Compiled);
    private static readonly Regex LabelWords = new(@"[ \t]+", RegexOptions.Compiled);

    public static string FilterPlainText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        string filtered = SpeakerChevrons.Replace(text, string.Empty);
        string unlabelled = filtered;
        filtered = SpeakerLabel.Replace(unlabelled, match =>
        {
            int afterIdx = match.Index + match.Length;
            string rest = afterIdx < unlabelled.Length ? unlabelled[afterIdx..] : string.Empty;
            int nl = rest.IndexOf('\n');
            string restLine = nl >= 0 ? rest[..nl] : rest;
            bool textFollows = !string.IsNullOrWhiteSpace(restLine);
            return IsSpeakerLabel(match.Groups[2].Value, textFollows)
                ? match.Groups[1].Value
                : match.Value;
        });

        filtered = SquareBrackets.Replace(filtered, string.Empty);
        filtered = Parentheses.Replace(filtered, string.Empty);

        var keptLines = filtered
            .Split('\n')
            .Where(line => line.Any(ch => !char.IsWhiteSpace(ch) && ch != '-'))
            .Select(line => line.Trim());

        return string.Join("\n", keptLines).Trim();
    }

    private static bool IsSpeakerLabel(string label, bool textFollows)
    {
        if (label.StartsWith("[", StringComparison.Ordinal)) return true;
        if (!label.Any(char.IsLetter)) return false;
        if (!label.Any(char.IsLower)) return true;
        if (!textFollows) return false;

        var words = LabelWords.Split(label.Trim());
        return words.Length <= 3 && words.All(w => w.Length == 0 || !char.IsLower(w[0]));
    }
}
