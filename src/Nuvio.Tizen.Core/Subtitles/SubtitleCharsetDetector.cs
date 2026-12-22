using System.Text;

namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Portado de SubtitleCharsetDetector.kt (NuvioTV Android), sem dependências externas:
/// detecta BOM (UTF-8/UTF-16 LE/BE/UTF-32), UTF-16 sem BOM, valida UTF-8 estrito e aplica
/// fallback nativo para Windows-1252 / ISO-8859-1 + limpeza de Mojibake.
/// </summary>
public static class SubtitleCharsetDetector
{
    private static readonly char[] Cp1252Extra =
    {
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178'
    };

    public static string Decode(byte[]? rawBytes)
    {
        if (rawBytes is null || rawBytes.Length == 0)
        {
            return string.Empty;
        }

        // 1. BOM explícito
        if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
        {
            return SubtitleMojibakeSanitizer.Sanitize(Encoding.UTF8.GetString(rawBytes, 3, rawBytes.Length - 3));
        }
        if (rawBytes.Length >= 4 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE && rawBytes[2] == 0x00 && rawBytes[3] == 0x00)
        {
            return SubtitleMojibakeSanitizer.Sanitize(Encoding.UTF32.GetString(rawBytes, 4, rawBytes.Length - 4));
        }
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFF && rawBytes[1] == 0xFE)
        {
            return SubtitleMojibakeSanitizer.Sanitize(Encoding.Unicode.GetString(rawBytes, 2, rawBytes.Length - 2));
        }
        if (rawBytes.Length >= 2 && rawBytes[0] == 0xFE && rawBytes[1] == 0xFF)
        {
            return SubtitleMojibakeSanitizer.Sanitize(Encoding.BigEndianUnicode.GetString(rawBytes, 2, rawBytes.Length - 2));
        }

        // 2. Heurística UTF-16 sem BOM (muitos bytes NUL alternados)
        if (LooksLikeUtf16Le(rawBytes))
        {
            return SubtitleMojibakeSanitizer.Sanitize(Encoding.Unicode.GetString(rawBytes));
        }
        if (LooksLikeUtf16Be(rawBytes))
        {
            return SubtitleMojibakeSanitizer.Sanitize(Encoding.BigEndianUnicode.GetString(rawBytes));
        }

        // 3. UTF-8 estrito (zero sequências inválidas)
        if (IsValidUtf8(rawBytes))
        {
            return SubtitleMojibakeSanitizer.Sanitize(Encoding.UTF8.GetString(rawBytes));
        }

        // 4. Fallback Windows-1252 (superset de ISO-8859-1 usado na maioria das legendas PT/ES/FR/EN antigas)
        return SubtitleMojibakeSanitizer.Sanitize(DecodeWindows1252(rawBytes));
    }

    public static string DecodeWindows1252(byte[] bytes)
    {
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            chars[i] = b is >= 0x80 and <= 0x9F ? Cp1252Extra[b - 0x80] : (char)b;
        }
        return new string(chars);
    }

    private static bool IsValidUtf8(byte[] data)
    {
        int i = 0;
        int len = data.Length;
        while (i < len)
        {
            byte b = data[i];
            if (b <= 0x7F)
            {
                i++;
                continue;
            }

            if (b is >= 0xC2 and <= 0xDF)
            {
                if (i + 1 >= len || (data[i + 1] & 0xC0) != 0x80) return false;
                i += 2;
            }
            else if (b is >= 0xE0 and <= 0xEF)
            {
                if (i + 2 >= len || (data[i + 1] & 0xC0) != 0x80 || (data[i + 2] & 0xC0) != 0x80) return false;
                if (b == 0xE0 && data[i + 1] < 0xA0) return false;
                if (b == 0xED && data[i + 1] >= 0xA0) return false;
                i += 3;
            }
            else if (b is >= 0xF0 and <= 0xF4)
            {
                if (i + 3 >= len || (data[i + 1] & 0xC0) != 0x80 || (data[i + 2] & 0xC0) != 0x80 || (data[i + 3] & 0xC0) != 0x80) return false;
                if (b == 0xF0 && data[i + 1] < 0x90) return false;
                if (b == 0xF4 && data[i + 1] > 0x8F) return false;
                i += 4;
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    private static bool LooksLikeUtf16Le(byte[] data)
    {
        int sample = Math.Min(data.Length, 512);
        if (sample < 16) return false;
        int oddNulls = 0;
        int evenNulls = 0;
        for (int i = 0; i < sample; i++)
        {
            if (data[i] == 0)
            {
                if ((i & 1) == 1) oddNulls++;
                else evenNulls++;
            }
        }
        return oddNulls > sample / 6 && evenNulls < sample / 20;
    }

    private static bool LooksLikeUtf16Be(byte[] data)
    {
        int sample = Math.Min(data.Length, 512);
        if (sample < 16) return false;
        int oddNulls = 0;
        int evenNulls = 0;
        for (int i = 0; i < sample; i++)
        {
            if (data[i] == 0)
            {
                if ((i & 1) == 1) oddNulls++;
                else evenNulls++;
            }
        }
        return evenNulls > sample / 6 && oddNulls < sample / 20;
    }
}
