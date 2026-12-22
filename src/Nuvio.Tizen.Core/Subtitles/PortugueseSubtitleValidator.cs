using System.Text;
using System.Text.RegularExpressions;

namespace Nuvio.Tizen.Core.Subtitles;

public enum PortugueseVariant
{
    None,
    Generic,
    Brazil,
    Portugal
}

public readonly record struct PortugueseProbeResult(
    bool IsPortuguese,
    PortugueseVariant Variant,
    double Confidence,
    int WordCount,
    string DetectedForeignHint);

public static class PortugueseSubtitleValidator
{
    private static readonly Regex StripTagsRegex = new(@"<[^>]+>|\{[^}]+\}|https?://\S+|www\.\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WordRegex = new(@"[\p{L}]+", RegexOptions.Compiled);
    private static readonly Regex CreditNoiseRegex = new(@"(opensubtitles|subtitles by|legendas\.tv|legenda por|sync(ed)? by|ripped by|subscene)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Mapeamento Windows-1252 (0x80..0x9F) para evitar dependência de System.Text.Encoding.CodePages no Tizen
    private static readonly char[] Cp1252Extra =
    {
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178'
    };

    private static readonly HashSet<string> PtStrongWords = new(StringComparer.Ordinal)
    {
        "não", "nao", "você", "voce", "vocês", "voces", "está", "estão", "estao",
        "isso", "aqui", "muito", "também", "tambem", "então", "entao", "porque",
        "agora", "tudo", "onde", "quem", "mais", "para", "uma", "uns", "umas",
        "pelo", "pela", "pelos", "pelas", "meu", "minha", "seu", "sua", "nós",
        "eles", "elas", "fazer", "pode", "vai", "vou", "foi", "tem", "têm", "são",
        "ainda", "depois", "sempre", "ninguém", "alguém", "coisa", "bem", "sim",
        "até", "já", "com", "mas", "como", "quando", "disse", "sabe", "quero",
        "estava", "tinha", "foram", "mesmo", "sobre", "toda", "todos", "nada",
        "que", "do", "da", "dos", "das", "num", "numa", "pelo", "pela", "eu",
        "ele", "ela", "esse", "essa", "este", "esta", "ser", "ter", "estar",
        "vamos", "olha", "entendi", "desculpa", "obrigado", "obrigada", "claro",
        "acho", "sei", "posso", "preciso", "verdade", "certeza", "gente", "vida",
        "noite", "casa", "tempo", "homem", "mulher", "filho", "pai", "mãe",
        "amigo", "falar", "dizer", "saber", "ficar", "chegar", "voltar", "parece",
        "melhor", "nunca", "talvez", "hoje", "amanhã", "ontem", "pra", "tá"
    };

    private static readonly HashSet<string> PtBrMarkers = new(StringComparer.Ordinal)
    {
        "você", "voce", "vocês", "pra", "tá", "cadê", "cara", "legal", "celular",
        "ônibus", "banheiro", "gente", "fazendo", "falando", "tentando", "esperando", "achando",
        "oi", "caramba", "beleza", "valeu", "garota", "garoto", "menino", "menina"
    };

    private static readonly HashSet<string> PtPtMarkers = new(StringComparer.Ordinal)
    {
        "telemóvel", "telemóveis", "autocarro", "autocarros", "fixe", "gajo", "gaja",
        "connosco", "facto", "ecrã", "ecrãs", "miúdo", "miúdos", "comboio", "frigorífico"
    };

    private static readonly HashSet<string> EsPenaltyWords = new(StringComparer.Ordinal)
    {
        "el", "los", "las", "pero", "muy", "también", "qué", "quién", "dónde",
        "entonces", "aquí", "ahora", "nosotros", "ustedes", "tienes", "puedo",
        "bueno", "gracias", "señor", "y", "del", "hace", "estoy", "eres", "eso", "hay", "hablar"
    };

    private static readonly HashSet<string> PlPenaltyWords = new(StringComparer.Ordinal)
    {
        "nie", "się", "sie", "jest", "tak", "ale", "jak", "że", "ze", "czy",
        "to", "co", "na", "do", "od", "przez", "tylko", "może", "bardzo", "tutaj", "wiem"
    };

    private static readonly HashSet<string> EnPenaltyWords = new(StringComparer.Ordinal)
    {
        "the", "and", "you", "that", "have", "with", "this", "what", "they",
        "from", "are", "was", "not", "just", "know", "your", "here", "there", "would", "could"
    };

    private static readonly HashSet<string> FrDeItPenaltyWords = new(StringComparer.Ordinal)
    {
        "les", "des", "vous", "nous", "pas", "avec", "pour", "dans", "mais",
        "der", "die", "das", "und", "ich", "nicht", "ist", "sie",
        "che", "sono", "questo", "perché", "cosa", "tutto"
    };

    public static string DecodeBytes(byte[] rawBytes) => SubtitleCharsetDetector.Decode(rawBytes);

    private static string DecodeWindows1252(byte[] bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            chars[i] = b is >= 0x80 and <= 0x9F ? Cp1252Extra[b - 0x80] : (char)b;
        }
        return new string(chars);
    }

    public static PortugueseProbeResult AnalyzeCues(IReadOnlyList<SubtitleCue> cues, int maxCues = 55)
    {
        if (cues.Count == 0)
            return new PortugueseProbeResult(false, PortugueseVariant.None, 0, 0, "empty");

        // Amostragem distribuída: evita que créditos iniciais em inglês distorçam o teste
        int startIdx = cues.Count > 12 ? 2 : 0;
        int step = cues.Count > maxCues * 2 ? Math.Max(1, (cues.Count - startIdx) / maxCues) : 1;

        var sample = new List<string>(Math.Min(maxCues, cues.Count));
        for (int i = startIdx; i < cues.Count && sample.Count < maxCues; i += step)
        {
            var txt = cues[i].Text;
            if (!string.IsNullOrWhiteSpace(txt) && !CreditNoiseRegex.IsMatch(txt))
            {
                sample.Add(txt);
            }
        }

        return AnalyzeTexts(sample, minWords: 16);
    }

    public static PortugueseProbeResult AnalyzeTexts(IEnumerable<string> texts, int minWords = 16)
    {
        int ptScore = 0, esScore = 0, plScore = 0, enScore = 0, otherScore = 0;
        int brHits = 0, ptPtHits = 0;
        int totalWords = 0;

        foreach (var raw in texts)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var clean = StripTagsRegex.Replace(raw, " ").Trim();
            if (clean.Length == 0) continue;

            // Sinais gráficos fortes de idioma
            if (clean.IndexOfAny(new[] { '¿', '¡', 'ñ', 'Ñ' }) >= 0) esScore += 5;
            if (clean.IndexOfAny(new[] { 'ł', 'Ł', 'ą', 'ę', 'ś', 'ć', 'ź', 'ż', 'ń' }) >= 0) plScore += 6;
            if (clean.IndexOfAny(new[] { 'ã', 'Ã', 'õ', 'Õ', 'ç', 'Ç' }) >= 0) ptScore += 3;

            foreach (Match m in WordRegex.Matches(clean))
            {
                var w = m.Value.ToLowerInvariant();
                if (w.Length == 0) continue;
                totalWords++;

                if (PtStrongWords.Contains(w)) ptScore += 3;
                if (w.Contains("ção", StringComparison.Ordinal) ||
                    w.Contains("ções", StringComparison.Ordinal) ||
                    w.EndsWith("ão", StringComparison.Ordinal) ||
                    w.EndsWith("ões", StringComparison.Ordinal) ||
                    w.Contains("nh", StringComparison.Ordinal) ||
                    w.Contains("lh", StringComparison.Ordinal))
                {
                    ptScore += 2;
                }

                if (PtBrMarkers.Contains(w)) brHits++;
                if (PtPtMarkers.Contains(w)) ptPtHits++;

                if (EsPenaltyWords.Contains(w)) esScore += 3;
                if (PlPenaltyWords.Contains(w)) plScore += 3;
                if (EnPenaltyWords.Contains(w)) enScore += 3;
                if (FrDeItPenaltyWords.Contains(w)) otherScore += 3;
            }

            if (totalWords >= 280) break;
        }

        if (totalWords < minWords)
            return new PortugueseProbeResult(false, PortugueseVariant.None, 0, totalWords, "insufficient");

        int maxForeign = Math.Max(Math.Max(esScore, plScore), Math.Max(enScore, otherScore));
        string foreignHint = maxForeign == 0 ? "unknown"
            : maxForeign == plScore ? "pl"
            : maxForeign == esScore ? "es"
            : maxForeign == enScore ? "en"
            : "other";

        double ptDensity = (double)ptScore / totalWords;
        bool isPt = ptDensity >= 0.24 && ptScore >= 12 && ptScore > maxForeign * 1.25;

        if (!isPt)
            return new PortugueseProbeResult(false, PortugueseVariant.None, 0, totalWords, foreignHint);

        var variant = brHits >= ptPtHits + 2
            ? PortugueseVariant.Brazil
            : (ptPtHits >= 3 && ptPtHits >= brHits + 2 ? PortugueseVariant.Portugal : PortugueseVariant.Generic);

        double confidence = Math.Min(1.0, (double)ptScore / Math.Max(1, ptScore + maxForeign));
        return new PortugueseProbeResult(true, variant, confidence, totalWords, string.Empty);
    }
}