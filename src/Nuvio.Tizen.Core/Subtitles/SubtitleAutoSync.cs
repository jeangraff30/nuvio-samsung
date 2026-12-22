using System.Globalization;
using System.Text;

namespace Nuvio.Tizen.Core.Subtitles;

public sealed record SubtitleAutoSyncResult(bool Success, int SuggestedDelayMs, int MatchedSamples, string Reason);

/// <summary>
/// Portado da lógica de alinhamento de legendas do NuvioTV Android:
/// calcula o atraso exato (ms) comparando falas observadas (ou da legenda embutida) contra os cues da legenda externa.
/// </summary>
public static class SubtitleAutoSync
{
    public sealed record ObservedCue(long PlaybackPositionMs, string Text);

    public static SubtitleAutoSyncResult EstimateDelay(
        IReadOnlyList<ObservedCue> observedCues,
        IReadOnlyList<SubtitleCue> externalCues,
        int maxSearchWindowMs = 20_000)
    {
        if (observedCues is null || observedCues.Count == 0 || externalCues is null || externalCues.Count == 0)
        {
            return new SubtitleAutoSyncResult(false, 0, 0, "Sem falas suficientes para sincronizar.");
        }

        var offsets = new List<int>();
        foreach (var obs in observedCues)
        {
            var obsTokens = Tokenize(obs.Text);
            if (obsTokens.Count < 2) continue;

            double bestSim = 0.0;
            int bestOffset = 0;

            for (int i = 0; i < externalCues.Count; i++)
            {
                var cue = externalCues[i];
                long delta = obs.PlaybackPositionMs - cue.StartMs;
                if (Math.Abs(delta) > maxSearchWindowMs) continue;

                var cueTokens = Tokenize(cue.Text);
                if (cueTokens.Count < 2) continue;

                double sim = JaccardSimilarity(obsTokens, cueTokens);
                if (sim > bestSim)
                {
                    bestSim = sim;
                    bestOffset = (int)delta;
                }
            }

            if (bestSim >= 0.42)
            {
                offsets.Add(bestOffset);
            }
        }

        if (offsets.Count == 0)
        {
            return new SubtitleAutoSyncResult(false, 0, 0, "Nenhuma correspondência clara encontrada na janela de ±20s.");
        }

        offsets.Sort();
        int median = offsets[offsets.Count / 2];
        // Arredonda para múltiplos de 50ms
        int rounded = (int)Math.Round(median / 50.0) * 50;
        return new SubtitleAutoSyncResult(
            true,
            Math.Clamp(rounded, -180_000, 180_000),
            offsets.Count,
            $"Sincronizado automaticamente ({rounded / 1000.0:+0.00;-0.00;0.00}s com {offsets.Count} falas).");
    }

    /// <summary>
    /// Fallback inteligente quando não há legenda embutida de referência:
    /// encontra o cue mais próximo da posição atual e alinha pelo início da fala.
    /// </summary>
    public static SubtitleAutoSyncResult SnapNearestCue(
        long currentPositionMs,
        IReadOnlyList<SubtitleCue> externalCues,
        int maxWindowMs = 10_000)
    {
        if (externalCues is null || externalCues.Count == 0)
        {
            return new SubtitleAutoSyncResult(false, 0, 0, "Nenhuma legenda externa carregada.");
        }

        SubtitleCue? nearest = null;
        long bestAbs = long.MaxValue;
        for (int i = 0; i < externalCues.Count; i++)
        {
            var c = externalCues[i];
            long d = Math.Abs(currentPositionMs - c.StartMs);
            if (d < bestAbs && d <= maxWindowMs)
            {
                bestAbs = d;
                nearest = c;
            }
        }

        if (nearest is null)
        {
            return new SubtitleAutoSyncResult(false, 0, 0, "Nenhuma legenda próxima (±10s) para alinhar.");
        }

        int delay = (int)Math.Round((currentPositionMs - nearest.StartMs) / 50.0) * 50;
        return new SubtitleAutoSyncResult(
            true,
            Math.Clamp(delay, -180_000, 180_000),
            1,
            $"Alinhado à fala mais próxima ({delay / 1000.0:+0.00;-0.00;0.00}s).");
    }

    private static HashSet<string> Tokenize(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return set;

        var norm = RemoveDiacritics(text.ToLowerInvariant());
        var sb = new StringBuilder();
        foreach (char c in norm)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
            else if (sb.Length > 0)
            {
                if (sb.Length >= 3) set.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (sb.Length >= 3) set.Add(sb.ToString());
        return set;
    }

    private static string RemoveDiacritics(string s)
    {
        var decomposed = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static double JaccardSimilarity(HashSet<string> a, HashSet<string> b)
    {
        int intersect = 0;
        foreach (var item in a)
        {
            if (b.Contains(item)) intersect++;
        }
        int union = a.Count + b.Count - intersect;
        return union == 0 ? 0.0 : (double)intersect / union;
    }
}
