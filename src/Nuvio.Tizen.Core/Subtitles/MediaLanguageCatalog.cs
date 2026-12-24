namespace Nuvio.Tizen.Core.Subtitles;

public sealed record MediaLanguageOption(string Code, string DisplayName);

/// <summary>
/// Full Android-parity Audio &amp; Subtitle language catalog (matching Nuvio Android AVAILABLE_SUBTITLE_LANGUAGES).
/// Keeps clean 1-line display names (e.g. "Português (Brasil)", "English (United States)") for Settings pills.
/// </summary>
public static class MediaLanguageCatalog
{
    public const string AudioDefault = "default";
    public const string AudioDevice = "device";
    public const string AudioOriginal = "orig";
    public const string SubtitleOff = "off";
    public const string SubtitleDevice = "device";

    /// <summary>
    /// All 74 languages matching Nuvio Android's AVAILABLE_SUBTITLE_LANGUAGES, with priority languages at top
    /// followed by the complete catalog sorted alphabetically.
    /// </summary>
    public static readonly IReadOnlyList<MediaLanguageOption> AllLanguages = new MediaLanguageOption[]
    {
        // Most common languages at top for fast TV D-Pad access
        new("pt-br", "Português (Brasil)"),
        new("pt", "Português (Portugal)"),
        new("en", "English (United States)"),
        new("es", "Español"),
        new("es-419", "Español (Latinoamérica)"),
        new("ja", "日本語 (Japanese)"),
        new("ko", "한국어 (Korean)"),
        new("fr", "Français"),
        new("de", "Deutsch"),
        new("it", "Italiano"),

        // Full Android AVAILABLE_SUBTITLE_LANGUAGES catalog (alphabetical)
        new("af", "Afrikaans"),
        new("sq", "Albanian"),
        new("am", "Amharic"),
        new("ar", "Arabic"),
        new("hy", "Armenian"),
        new("az", "Azerbaijani"),
        new("eu", "Basque"),
        new("be", "Belarusian"),
        new("bn", "Bengali"),
        new("bs", "Bosnian"),
        new("bg", "Bulgarian"),
        new("my", "Burmese"),
        new("ca", "Catalan"),
        new("zh", "Chinese"),
        new("zh-CN", "Chinese (Simplified)"),
        new("zh-TW", "Chinese (Traditional)"),
        new("hr", "Croatian"),
        new("cs", "Czech"),
        new("da", "Danish"),
        new("nl", "Dutch"),
        new("et", "Estonian"),
        new("tl", "Filipino"),
        new("fi", "Finnish"),
        new("gl", "Galician"),
        new("ka", "Georgian"),
        new("el", "Greek"),
        new("gu", "Gujarati"),
        new("he", "Hebrew"),
        new("hi", "Hindi"),
        new("hu", "Hungarian"),
        new("is", "Icelandic"),
        new("id", "Indonesian"),
        new("ga", "Irish"),
        new("kn", "Kannada"),
        new("kk", "Kazakh"),
        new("km", "Khmer"),
        new("lo", "Lao"),
        new("lv", "Latvian"),
        new("lt", "Lithuanian"),
        new("mk", "Macedonian"),
        new("ms", "Malay"),
        new("ml", "Malayalam"),
        new("mt", "Maltese"),
        new("mr", "Marathi"),
        new("mn", "Mongolian"),
        new("ne", "Nepali"),
        new("no", "Norwegian"),
        new("pa", "Punjabi"),
        new("fa", "Persian"),
        new("pl", "Polish"),
        new("ro", "Romanian"),
        new("ru", "Russian"),
        new("sr", "Serbian"),
        new("si", "Sinhala"),
        new("sk", "Slovak"),
        new("sl", "Slovenian"),
        new("sw", "Swahili"),
        new("sv", "Swedish"),
        new("ta", "Tamil"),
        new("te", "Telugu"),
        new("th", "Thai"),
        new("tr", "Turkish"),
        new("uk", "Ukrainian"),
        new("ur", "Urdu"),
        new("uz", "Uzbek"),
        new("vi", "Vietnamese"),
        new("cy", "Welsh"),
        new("zu", "Zulu")
    };

    public static string NormalizeStoredCode(string? raw, bool isAudio)
    {
        var v = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(v)) return isAudio ? "pt-br" : "pt-br";
        if (v is "original" or "orig") return AudioOriginal;
        if (v is "pt_br" or "ptbr" or "pob") return "pt-br";
        // Backward compatibility: legacy Tizen settings stored "pt" for Português (Brasil)
        if (v == "pt") return "pt-br";
        if (v == "pt-pt" || v == "pt_pt") return "pt";
        return v;
    }

    public static string GetDisplayName(string? code, bool isAudio, string originalLabel = "Original", string disabledLabel = "Desativado")
    {
        var raw = (code ?? string.Empty).Trim().ToLowerInvariant();
        if (raw is "" or "pt" or "pt-br" or "pt_br" or "pob") return "Português (Brasil)";
        if (raw is "pt-pt" or "pt_pt") return "Português (Portugal)";
        if (raw == SubtitleOff) return disabledLabel;
        if (raw is AudioOriginal or "original") return originalLabel;
        if (raw == AudioDefault) return "Padrão da mídia";
        if (raw == AudioDevice) return "Idioma do sistema";

        foreach (var opt in AllLanguages)
        {
            if (string.Equals(opt.Code, raw, StringComparison.OrdinalIgnoreCase))
            {
                return opt.DisplayName;
            }
        }
        return raw.ToUpperInvariant();
    }
}
