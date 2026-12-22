namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Portado de SubtitleMojibakeSanitizer.kt (NuvioTV Android), expandido com artefatos comuns em Português (UTF-8 lido como Latin-1/Windows-1252).
/// </summary>
public static class SubtitleMojibakeSanitizer
{
    private static readonly (string Pattern, string Replacement)[] Replacements =
    {
        // Padrões longos primeiro
        ("â™ª", "♪"),
        ("â™«", "♫"),
        ("â€™", "’"),
        ("â€˜", "‘"),
        ("â€œ", "“"),
        ("â€\u009D", "”"),
        ("â€\u009C", "“"),
        ("â€\u0098", "‘"),
        ("â€\u0099", "’"),
        ("â€“", "–"),
        ("â€”", "—"),
        ("â€¦", "…"),
        ("\u00C2\u00A0", " "),
        ("Â¿", "¿"),
        ("Â¡", "¡"),
        ("Â«", "«"),
        ("Â»", "»"),
        ("Â ", " "),
        // Acentuação em Português / Espanhol / Francês corrompida (UTF-8 como Win-1252)
        ("Ã¡", "á"),
        ("Ã ", "à"),
        ("Ã¢", "â"),
        ("Ã£", "ã"),
        ("Ã©", "é"),
        ("Ãª", "ê"),
        ("Ã­", "í"),
        ("Ã³", "ó"),
        ("Ã´", "ô"),
        ("Ãµ", "õ"),
        ("Ãº", "ú"),
        ("Ã§", "ç"),
        ("Ã±", "ñ"),
        ("Ã¼", "ü"),
        ("Ã‰", "É"),
        ("Ã‡", "Ç"),
        ("Ãƒ", "Ã"),
        ("Ã“", "Ó"),
        ("Ãš", "Ú"),
        ("Ã‚", "Â"),
        ("ÃŠ", "Ê"),
        ("Ã”", "Ô"),
        ("Ã•", "Õ"),
        ("Ã", "Á"),
        ("Ã", "Í"),
        // Fallbacks curtos
        ("â™", "♪"),
        ("â€", "”"),
        ("\uFFFD", "")
    };

    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text) || !HasPotentialMojibake(text))
        {
            return text ?? string.Empty;
        }

        string sanitized = text;
        foreach (var (pattern, replacement) in Replacements)
        {
            if (sanitized.Contains(pattern, StringComparison.Ordinal))
            {
                sanitized = sanitized.Replace(pattern, replacement, StringComparison.Ordinal);
            }
        }
        return sanitized;
    }

    private static bool HasPotentialMojibake(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == 'â' || c == 'Â' || c == 'Ã' || c == '\uFFFD')
            {
                return true;
            }
        }
        return false;
    }
}
