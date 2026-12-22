using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Portado de LanguageUtils.kt, PlayerSubtitleUtils.kt e PlayerRuntimeControllerTracks.kt (NuvioTV Android).
/// Normaliza códigos ISO-639-1/2/3 e BCP-47, distingue Português do Brasil (pt-br) vs Português de Portugal (pt-pt)
/// vs Português genérico (pt), evita falsos positivos com outros idiomas conhecidos e seleciona a melhor legenda.
/// </summary>
public static class TrackLanguageHelper
{
    public enum AutoSubtitleActionKind
    {
        Disable,
        SelectEmbedded,
        SelectExternal
    }

    public enum PortugueseCandidateTier
    {
        ExplicitPtBr = 0,
        ExplicitPt = 1,
        AmbiguousOrUntraceable = 2,
        OtherKnownLanguage = 3
    }

    public sealed record AutoSubtitleDecision(
        AutoSubtitleActionKind Kind,
        int TrackIndex,
        string Reason);

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, string> NormalizedCache = new(StringComparer.Ordinal);

    public static readonly string[] BrazilianTags =
    {
        "pt-br", "pt_br", "ptbr", "pob", "brazilian", "brazil", "brasil", "brasileiro", "brasileira",
        "(br)", "[br]", ".br.", "-br", "_br", "dublado", "dublada"
    };

    public static readonly string[] EuropeanPtTags =
    {
        "pt-pt", "pt_pt", "ptpt", "iberian", "european", "portugal", "europeu", "europeia",
        "(eu)", "[eu]", "(pt-pt)", "[pt-pt]"
    };

    private static readonly Regex StandaloneBrTagRegex = new(@"(?:^|[\s\-_.\(\)\[\]/])br(?:$|[\s\-_.\(\)\[\]/])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex StandaloneEuTagRegex = new(@"(?:^|[\s\-_.\(\)\[\]/])eu(?:$|[\s\-_.\(\)\[\]/])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static readonly string[] LatinoTags =
    {
        "es-419", "es_419", "es-la", "es-lat", "latino", "latinoamerica",
        "latinoamericano", "latam", "lat am", "latin america"
    };

    public static readonly string[] CastilianTags =
    {
        "es-es", "es_es", "castilian", "castellano", "spain", "españa", "espana", "iberian"
    };

    private static readonly Dictionary<string, string> LanguageOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pt"] = "pt",
        ["pt-pt"] = "pt-pt",
        ["pt_pt"] = "pt-pt",
        ["ptpt"] = "pt-pt",
        ["por"] = "pt",
        ["port"] = "pt",
        ["pt-br"] = "pt-br",
        ["pt_br"] = "pt-br",
        ["ptbr"] = "pt-br",
        ["br"] = "pt-br",
        ["bra"] = "pt-br",
        ["pb"] = "pt-br",
        ["pob"] = "pt-br",
        ["por-br"] = "pt-br",
        ["por_br"] = "pt-br",
        ["fre"] = "fr",
        ["fra"] = "fr",
        ["ger"] = "de",
        ["deu"] = "de",
        ["dut"] = "nl",
        ["nld"] = "nl",
        ["chi"] = "zh",
        ["zho"] = "zh",
        ["zht"] = "zh-tw",
        ["zhs"] = "zh-cn",
        ["zhc"] = "zh-ca",
        ["zc"] = "zh-ca",
        ["yue"] = "zh-ca",
        ["zh-ca"] = "zh-ca",
        ["chi-tw"] = "zh-tw",
        ["chi-cn"] = "zh-cn",
        ["zh-tw"] = "zh-tw",
        ["zh_tw"] = "zh-tw",
        ["zh-cn"] = "zh-cn",
        ["zh_cn"] = "zh-cn",
        ["jpn"] = "ja",
        ["jp"] = "ja",
        ["kor"] = "ko",
        ["ara"] = "ar",
        ["hin"] = "hi",
        ["rus"] = "ru",
        ["pol"] = "pl",
        ["spa"] = "es",
        ["spn"] = "es",
        ["sp"] = "es",
        ["esp"] = "es",
        ["spl"] = "es-419",
        ["es-419"] = "es-419",
        ["es_419"] = "es-419",
        ["es-la"] = "es-419",
        ["es-lat"] = "es-419",
        ["ita"] = "it",
        ["eng"] = "en",
        ["swe"] = "sv",
        ["nor"] = "no",
        ["nob"] = "no",
        ["nno"] = "no",
        ["dan"] = "da",
        ["fin"] = "fi",
        ["tur"] = "tr",
        ["ell"] = "el",
        ["gre"] = "el",
        ["heb"] = "he",
        ["hbo"] = "he",
        ["iw"] = "he",
        ["tha"] = "th",
        ["vie"] = "vi",
        ["ind"] = "id",
        ["in"] = "id",
        ["msa"] = "ms",
        ["may"] = "ms",
        ["ces"] = "cs",
        ["cze"] = "cs",
        ["hun"] = "hu",
        ["ron"] = "ro",
        ["rum"] = "ro",
        ["ukr"] = "uk",
        ["bul"] = "bg",
        ["hrv"] = "hr",
        ["srp"] = "sr",
        ["cnr"] = "sr-me",
        ["mne"] = "sr-me",
        ["me"] = "sr-me",
        ["slk"] = "sk",
        ["slo"] = "sk",
        ["slv"] = "sl",
        ["cat"] = "ca",
        ["alb"] = "sq",
        ["sqi"] = "sq",
        ["bos"] = "bs",
        ["mac"] = "mk",
        ["mkd"] = "mk",
        ["lav"] = "lv",
        ["lit"] = "lt",
        ["est"] = "et",
        ["isl"] = "is",
        ["ice"] = "is",
        ["glg"] = "gl",
        ["baq"] = "eu",
        ["eus"] = "eu",
        ["wel"] = "cy",
        ["cym"] = "cy",
        ["gle"] = "ga",
        ["ben"] = "bn",
        ["tam"] = "ta",
        ["tel"] = "te",
        ["mal"] = "ml",
        ["kan"] = "kn",
        ["mar"] = "mr",
        ["pan"] = "pa",
        ["guj"] = "gu",
        ["urd"] = "ur",
        ["fas"] = "fa",
        ["per"] = "fa",
        ["amh"] = "am",
        ["swa"] = "sw",
        ["zul"] = "zu",
        ["afr"] = "af",
        ["mlt"] = "mt",
        ["bel"] = "be",
        ["geo"] = "ka",
        ["kat"] = "ka",
        ["arm"] = "hy",
        ["hye"] = "hy",
        ["aze"] = "az",
        ["kaz"] = "kk",
        ["uzb"] = "uz",
        ["mon"] = "mn",
        ["khm"] = "km",
        ["lao"] = "lo",
        ["mya"] = "my",
        ["bur"] = "my",
        ["sin"] = "si",
        ["nep"] = "ne",
        ["tgl"] = "tl",
        ["fil"] = "tl"
    };

    private static readonly (string Name, string Code)[] LanguageNameAliases =
    {
        ("chinese (cantonese)", "zh-ca"),
        ("bahasa indonesia", "id"),
        ("bahasa malaysia", "ms"),
        ("bahasa melayu", "ms"),
        ("montenegrin", "sr-me"),
        ("azerbaijani", "az"),
        ("indonesian", "id"),
        ("macedonian", "mk"),
        ("vietnamese", "vi"),
        ("belarusian", "be"),
        ("bulgarian", "bg"),
        ("cantonese", "zh-ca"),
        ("icelandic", "is"),
        ("lithuanian", "lt"),
        ("malayalam", "ml"),
        ("mongolian", "mn"),
        ("norwegian", "no"),
        ("slovenian", "sl"),
        ("ukrainian", "uk"),
        ("afrikaans", "af"),
        ("albanian", "sq"),
        ("armenian", "hy"),
        ("croatian", "hr"),
        ("estonian", "et"),
        ("filipino", "tl"),
        ("galician", "gl"),
        ("georgian", "ka"),
        ("gujarati", "gu"),
        ("hungarian", "hu"),
        ("japanese", "ja"),
        ("malaysian", "ms"),
        ("mandarin", "zh"),
        ("romanian", "ro"),
        ("amharic", "am"),
        ("bengali", "bn"),
        ("bosnian", "bs"),
        ("burmese", "my"),
        ("catalan", "ca"),
        ("chinese", "zh"),
        ("english", "en"),
        ("finnish", "fi"),
        ("italian", "it"),
        ("kannada", "kn"),
        ("latvian", "lv"),
        ("maltese", "mt"),
        ("marathi", "mr"),
        ("persian", "fa"),
        ("punjabi", "pa"),
        ("russian", "ru"),
        ("serbian", "sr"),
        ("sinhala", "si"),
        ("swahili", "sw"),
        ("swedish", "sv"),
        ("turkish", "tr"),
        ("arabic", "ar"),
        ("basque", "eu"),
        ("danish", "da"),
        ("french", "fr"),
        ("german", "de"),
        ("hebrew", "he"),
        ("kazakh", "kk"),
        ("korean", "ko"),
        ("nepali", "ne"),
        ("polish", "pl"),
        ("slovak", "sk"),
        ("telugu", "te"),
        ("czech", "cs"),
        ("dutch", "nl"),
        ("greek", "el"),
        ("hindi", "hi"),
        ("irish", "ga"),
        ("khmer", "km"),
        ("malay", "ms"),
        ("tamil", "ta"),
        ("uzbek", "uz"),
        ("welsh", "cy"),
        ("inglês", "en"),
        ("ingles", "en"),
        ("espanhol", "es"),
        ("francês", "fr"),
        ("frances", "fr"),
        ("alemão", "de"),
        ("alemao", "de"),
        ("italiano", "it"),
        ("japonês", "ja"),
        ("japones", "ja"),
        ("coreano", "ko"),
        ("polonês", "pl"),
        ("polones", "pl"),
        ("holandês", "nl"),
        ("holandes", "nl"),
        ("thai", "th"),
        ("urdu", "ur"),
        ("zulu", "zu"),
        ("lao", "lo")
    };

    private static readonly HashSet<string> KnownNonPortugueseCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "af", "am", "ar", "az", "be", "bg", "bn", "bs", "ca", "cs", "cy", "da", "de",
        "el", "en", "es", "es-419", "et", "eu", "fa", "fi", "fr", "ga", "gl", "gu",
        "he", "hi", "hr", "hu", "hy", "id", "is", "it", "ja", "ka", "kk", "km", "kn",
        "ko", "lo", "lt", "lv", "mk", "ml", "mn", "mr", "ms", "mt", "my", "ne", "nl",
        "no", "pa", "pl", "ro", "ru", "si", "sk", "sl", "sq", "sr", "sr-me", "sv",
        "sw", "ta", "te", "th", "tl", "tr", "uk", "ur", "uz", "vi", "zh", "zh-ca",
        "zh-cn", "zh-tw", "zu"
    };

    /// <summary>
    /// Portado de PlayerSubtitleUtils.normalizeLanguageCode (NuvioTV Android).
    /// </summary>
    public static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "und";
        if (NormalizedCache.TryGetValue(raw, out var cached)) return cached;
        if (NormalizedCache.Count >= 2000) NormalizedCache.Clear();

        var computed = ComputeNormalizedCode(raw);
        NormalizedCache[raw] = computed;
        return computed;
    }

    private static string ComputeNormalizedCode(string raw)
    {
        var code = raw.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(code) || code is "und" or "unknown" or "unk" or "none")
        {
            return "und";
        }

        var normalizedCode = code.Replace('_', '-');
        var tokenized = WhitespaceRegex.Replace(
            normalizedCode.Replace('-', ' ').Replace('.', ' ').Replace('/', ' '),
            " ").Trim();

        bool ContainsAny(params string[] values)
        {
            foreach (var v in values)
            {
                if (tokenized.Contains(v, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        if (ContainsAny("portuguese", "português", "portugues"))
        {
            if (ContainsAny("brazil", "brasil", "brazilian", "brasileiro", "brasileira", "pt br", "ptbr", "pob", "(br)", "[br]"))
                return "pt-br";
            if (ContainsAny("portugal", "european", "europeu", "europeia", "iberian", "pt pt", "ptpt", "(eu)", "[eu]"))
                return "pt-pt";
            return "pt";
        }

        if (ContainsAny("spanish", "espanol", "español", "espanhol", "castellano"))
        {
            if (ContainsAny("latin", "latino", "latinoamerica", "latinoamericano", "lat am", "latam", "es 419", "es419", "(419)"))
                return "es-419";
            return "es";
        }

        if (ContainsAny("bahasa indonesia", "indonesian", "indonesia")) return "id";
        if (ContainsAny("bahasa malaysia", "bahasa melayu", "malaysian")) return "ms";

        if (LanguageOverrides.TryGetValue(code, out var directOverride)) return directOverride;
        if (LanguageOverrides.TryGetValue(normalizedCode, out var normOverride)) return normOverride;

        var alias = ResolveLanguageNameAlias(tokenized);
        if (alias is not null) return alias;

        // Prefixos BCP-47 comuns (ex.: en-US, es-MX, pt-BR, pt-PT)
        int dashIdx = normalizedCode.IndexOf('-');
        if (dashIdx > 0)
        {
            var primary = normalizedCode[..dashIdx];
            var rest = normalizedCode[(dashIdx + 1)..];
            if (primary is "pt" or "por")
            {
                if (rest is "br" or "bra" or "brazil" or "brasil") return "pt-br";
                if (rest is "pt" or "eu" or "portugal") return "pt-pt";
                return "pt";
            }
            if (primary is "es" or "spa" && rest is "419" or "la" or "lat" or "mx")
            {
                return "es-419";
            }
            if (LanguageOverrides.TryGetValue(primary, out var primaryOverride))
            {
                return primaryOverride;
            }
            if (KnownNonPortugueseCodes.Contains(primary))
            {
                return primary;
            }
        }

        return normalizedCode.Length > 5 ? normalizedCode[..2] : normalizedCode;
    }

    private static string? ResolveLanguageNameAlias(string tokenized)
    {
        if (string.IsNullOrWhiteSpace(tokenized)) return null;
        foreach (var (name, code) in LanguageNameAliases)
        {
            if (tokenized == name ||
                tokenized.StartsWith(name + " ", StringComparison.Ordinal) ||
                tokenized.EndsWith(" " + name, StringComparison.Ordinal) ||
                tokenized.Contains(" " + name + " ", StringComparison.Ordinal))
            {
                return code;
            }
        }
        return null;
    }

    /// <summary>
    /// Portado de PlayerSubtitleUtils.detectTrackLanguageVariant (NuvioTV Android).
    /// Distingue "pt-br" vs "pt-pt" vs "pt" inspecionando idioma, nome e id/url.
    /// </summary>
    public static string DetectTrackLanguageVariant(string? language, string? name = null, string? trackId = null)
    {
        var baseLang = NormalizeCode(language);
        var haystack = $"{name} {language} {trackId}".ToLowerInvariant();

        if (baseLang is "pt" or "pt-br" or "pt-pt" or "por")
        {
            bool hasBrazilian = HasAnyTag(haystack, BrazilianTags);
            bool hasEuropean = HasAnyTag(haystack, EuropeanPtTags);
            if (baseLang == "pt-br" && !hasEuropean) return "pt-br";
            if (hasBrazilian && !hasEuropean) return "pt-br";
            if (hasEuropean && !hasBrazilian) return "pt-pt";
            return baseLang;
        }

        if (baseLang is "es" or "es-419" or "spa")
        {
            bool hasLatino = HasAnyTag(haystack, LatinoTags);
            bool hasCastilian = HasAnyTag(haystack, CastilianTags);
            if (hasLatino && !hasCastilian) return "es-419";
            if (hasCastilian && !hasLatino) return "es";
            return baseLang;
        }

        return baseLang;
    }

    private static bool HasAnyTag(string haystack, string[] tags)
    {
        foreach (var tag in tags)
        {
            if (haystack.Contains(tag, StringComparison.Ordinal)) return true;
        }
        if (ReferenceEquals(tags, BrazilianTags) && StandaloneBrTagRegex.IsMatch(haystack)) return true;
        if (ReferenceEquals(tags, EuropeanPtTags) && StandaloneEuTagRegex.IsMatch(haystack)) return true;
        return false;
    }

    /// <summary>
    /// Normaliza idioma de faixa reportado pelo Tizen mm-player/GStreamer ou MKV.
    /// No Tizen, PlayerTrackInfo.GetLanguageCode() mapeia ISO-639-2 genérico "por"/"pt" para o locale
    /// padrão "pt_PT"/"pt-PT" mesmo em MP4/MKV dublados ou legendados em PT-BR. Por isso só rotulamos
    /// como "pt-pt" quando o próprio nome/tag BCP-47 do container indicar Portugal/Europeu explicitamente.
    /// </summary>
    public static string NormalizePlayerTrackLanguage(
        string? rawPlatformCode,
        string? containerLanguageTag = null,
        string? trackName = null,
        string? streamHint = null)
    {
        var effectiveLang = !string.IsNullOrWhiteSpace(containerLanguageTag) ? containerLanguageTag : rawPlatformCode;
        var variant = DetectTrackLanguageVariant(effectiveLang, trackName, null);
        var norm = string.IsNullOrEmpty(variant) ? NormalizeCode(effectiveLang) : variant;

        if (norm is not ("pt" or "pt-br" or "pt-pt"))
        {
            return norm;
        }

        var trackHaystack = $"{trackName} {containerLanguageTag}".ToLowerInvariant();
        bool explicitTrackBr = HasAnyTag(trackHaystack, BrazilianTags);
        bool explicitTrackEu = !string.IsNullOrWhiteSpace(trackName) && HasAnyTag(trackName.ToLowerInvariant(), EuropeanPtTags);
        bool explicitContainerPtPt = !string.IsNullOrWhiteSpace(containerLanguageTag) &&
                                     NormalizeCode(containerLanguageTag) == "pt-pt";

        if (explicitTrackBr && !explicitTrackEu)
        {
            return "pt-br";
        }
        if (explicitTrackEu || (explicitContainerPtPt && !explicitTrackBr))
        {
            return "pt-pt";
        }

        // Veio apenas "pt_PT"/"pt-PT" do Tizen (sem tag BCP-47 do MKV nem nome "Portugal") -> não forçar Portugal!
        if (norm == "pt-pt")
        {
            var hintLower = (streamHint ?? string.Empty).ToLowerInvariant();
            bool hintBr = !string.IsNullOrWhiteSpace(hintLower) && HasAnyTag(hintLower, BrazilianTags);
            return hintBr ? "pt-br" : "pt";
        }

        if (norm == "pt")
        {
            var hintLower = (streamHint ?? string.Empty).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(hintLower) && HasAnyTag(hintLower, BrazilianTags) && !HasAnyTag(hintLower, EuropeanPtTags))
            {
                return "pt-br";
            }
        }

        return norm;
    }

    /// <summary>
    /// Portado de PlayerSubtitleUtils.matchesLanguageCode (NuvioTV Android),
    /// com suporte a subtags compostos (ex.: "por-BR", "pt_BR", "Portuguese (Brazil)").
    /// </summary>
    public static bool MatchesLanguageCode(string? language, string target)
    {
        if (string.IsNullOrWhiteSpace(language) || string.IsNullOrWhiteSpace(target)) return false;

        var normLang = NormalizeCode(language);
        var normTarget = NormalizeCode(target);
        if (MatchesNormalizedLanguage(normLang, normTarget)) return true;

        var subtags = language.Trim().ToLowerInvariant()
            .Replace('_', '-')
            .Split(new[] { '-', '.', '/', ' ', '(', ')', '[', ']' }, StringSplitOptions.RemoveEmptyEntries);
        if (subtags.Length <= 1) return false;

        for (int i = 0; i < subtags.Length; i++)
        {
            var tag = subtags[i];
            if (tag.Length is < 2 or > 12) continue;
            var normSub = NormalizeCode(tag);
            if (normSub != "und" && MatchesNormalizedLanguage(normSub, normTarget))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesNormalizedLanguage(string normLang, string normTarget)
    {
        if (normLang == "und" || normTarget == "und") return false;
        if (normLang == normTarget) return true;
        // Família portuguesa: pt-br / pt-pt / pt
        if (normTarget is "pt" or "pt-br" or "pt-pt" && normLang is "pt" or "pt-br" or "pt-pt")
            return true;
        return normLang.StartsWith(normTarget + "-", StringComparison.Ordinal);
    }

    public static PortugueseCandidateTier ClassifyPortugueseCandidate(string? lang, string? label = null, string? url = null)
    {
        var rawLang = (lang ?? string.Empty).Trim().ToLowerInvariant();
        var normRawLang = NormalizeCode(rawLang);

        // 1. Se o código de idioma explícito já pertence a outro idioma conhecido (en, es, fr, pl, etc.),
        // NÃO deixa palavras aleatórias na URL (ex.: ".../br/..." ou "...pob...") causarem falso positivo!
        if (rawLang != "po" && KnownNonPortugueseCodes.Contains(normRawLang))
        {
            return PortugueseCandidateTier.OtherKnownLanguage;
        }

        // 2. Avalia idioma + rótulo primeiro (mais confiável que a URL)
        var langAndLabel = $"{lang} {label}".Trim().ToLowerInvariant();
        if (normRawLang == "pt-br" ||
            HasAnyTag(langAndLabel, BrazilianTags) ||
            (rawLang is "br" or "pob" or "pb" or "pt-br" or "pt_br" or "ptbr" or "bra"))
        {
            return PortugueseCandidateTier.ExplicitPtBr;
        }

        if (normRawLang is "pt" or "pt-pt" ||
            langAndLabel.Contains("portug", StringComparison.Ordinal))
        {
            // Se o rótulo/URL ainda confirmar Brasil, sobe para ExplicitPtBr
            if (HasAnyTag($"{langAndLabel} {url}".ToLowerInvariant(), BrazilianTags) &&
                !HasAnyTag(langAndLabel, EuropeanPtTags))
            {
                return PortugueseCandidateTier.ExplicitPtBr;
            }
            return PortugueseCandidateTier.ExplicitPt;
        }

        // 3. "po" pode ser português ou polonês; tags vazias/und/genéricas exigem sonda de conteúdo
        if (rawLang is "" or "po" or "und" or "unk" or "unknown" or "mul" or "zxx" or "custom" or "ext" or "srt" or "vtt")
        {
            var urlLower = (url ?? string.Empty).ToLowerInvariant();
            if (HasAnyTag(urlLower, BrazilianTags)) return PortugueseCandidateTier.ExplicitPtBr;
            if (urlLower.Contains("portug", StringComparison.Ordinal) || urlLower.Contains("/por/", StringComparison.Ordinal))
                return PortugueseCandidateTier.ExplicitPt;
            return PortugueseCandidateTier.AmbiguousOrUntraceable;
        }

        // 4. Qualquer código desconhecido entra como candidato ambíguo para verificação por conteúdo
        return PortugueseCandidateTier.AmbiguousOrUntraceable;
    }

    public static bool IsPortugueseProbeCandidate(string? lang, string? label = null, string? url = null) =>
        ClassifyPortugueseCandidate(lang, label, url) != PortugueseCandidateTier.OtherKnownLanguage;

    public static PlayerTrackOption? FindAmbiguousEmbeddedSubtitle(IReadOnlyList<PlayerTrackOption> tracks, bool preferForced = false)
    {
        PlayerTrackOption? best = null;
        int bestScore = int.MinValue;

        foreach (var t in tracks)
        {
            var tier = ClassifyPortugueseCandidate(t.Language, t.Label);
            if (tier != PortugueseCandidateTier.AmbiguousOrUntraceable) continue;

            bool forced = t.IsForced || IsForcedIndicator($"{t.Language} {t.Label}");
            if (preferForced && !forced) continue;

            int score = 50;
            if (string.Equals((t.Language ?? string.Empty).Trim(), "po", StringComparison.OrdinalIgnoreCase)) score += 30;
            if (!preferForced && forced) score -= 40;
            if (score > bestScore)
            {
                bestScore = score;
                best = t;
            }
        }

        return best;
    }

    public static string FormatLanguageName(string? raw, int fallbackTrackNumber = 0)
    {
        var code = NormalizeCode(raw);
        return code switch
        {
            "pt-br" => "Português (Brasil)",
            "pt-pt" => "Português (Portugal)",
            "pt" => "Português",
            "en" => "Inglês",
            "ja" => "Japonês",
            "es-419" => "Espanhol (LatAm)",
            "es" => "Espanhol",
            "fr" => "Francês",
            "de" => "Alemão",
            "it" => "Italiano",
            "ko" => "Coreano",
            "zh" or "zh-cn" or "zh-tw" or "zh-ca" => "Chinês",
            "ru" => "Russo",
            "hi" => "Hindi",
            "ar" => "Árabe",
            "tr" => "Turco",
            "pl" => "Polonês",
            "nl" => "Holandês",
            "sv" => "Sueco",
            "no" => "Norueguês",
            "da" => "Dinamarquês",
            "fi" => "Finlandês",
            "cs" => "Tcheco",
            "el" => "Grego",
            "he" => "Hebraico",
            "hu" => "Húngaro",
            "id" => "Indonésio",
            "ro" => "Romeno",
            "th" => "Tailandês",
            "uk" => "Ucraniano",
            "vi" => "Vietnamita",
            "po" => fallbackTrackNumber > 0 ? $"Português / Polonês (Faixa {fallbackTrackNumber})" : "Português / Polonês",
            "und" => fallbackTrackNumber > 0 ? $"Faixa {fallbackTrackNumber}" : "Original",
            _ => fallbackTrackNumber > 0 ? $"{code.ToUpperInvariant()} (Faixa {fallbackTrackNumber})" : code.ToUpperInvariant()
        };
    }

    public static bool IsSameLanguageFamily(string? trackLangOrLabel, string? preferredLang)
    {
        if (string.IsNullOrWhiteSpace(trackLangOrLabel) || string.IsNullOrWhiteSpace(preferredLang)) return false;
        return MatchesLanguageCode(trackLangOrLabel, preferredLang);
    }

    public static bool IsForcedIndicator(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var l = text.ToLowerInvariant();
        return l.Contains("forced", StringComparison.Ordinal) ||
               l.Contains("forçad", StringComparison.Ordinal) ||
               l.Contains("forcad", StringComparison.Ordinal) ||
               l.Contains("signs", StringComparison.Ordinal) ||
               l.Contains("placas", StringComparison.Ordinal) ||
               l.Contains("parcial", StringComparison.Ordinal);
    }

    public static bool IsAudioDescriptionIndicator(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var l = text.ToLowerInvariant();
        return l.Contains("audiodesc", StringComparison.Ordinal) ||
               l.Contains("audio desc", StringComparison.Ordinal) ||
               l.Contains("visual impaired", StringComparison.Ordinal) ||
               l.Contains("descript", StringComparison.Ordinal) ||
               l.Contains(" ad ", StringComparison.Ordinal) ||
               l.EndsWith(" ad", StringComparison.Ordinal) ||
               l.Contains("[ad]", StringComparison.Ordinal) ||
               l.Contains("(ad)", StringComparison.Ordinal);
    }

    public static bool IsSdhIndicator(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var l = text.ToLowerInvariant();
        return l.Contains("sdh", StringComparison.Ordinal) ||
               l.Contains("cc", StringComparison.Ordinal) ||
               l.Contains("hearing", StringComparison.Ordinal) ||
               l.Contains("surdos", StringComparison.Ordinal);
    }

    public static string? DetectAudioChannelBadge(int channels, string? codecOrStreamHint)
    {
        var hint = (codecOrStreamHint ?? string.Empty).ToLowerInvariant();
        if (hint.Contains("atmos", StringComparison.Ordinal)) return "Atmos";
        if (channels >= 8 || hint.Contains("7.1", StringComparison.Ordinal)) return "7.1";
        if (channels >= 6 || hint.Contains("5.1", StringComparison.Ordinal) || hint.Contains("ddp5", StringComparison.Ordinal) || hint.Contains("dd5", StringComparison.Ordinal)) return "5.1";
        if (channels == 2 || hint.Contains("2.0", StringComparison.Ordinal) || hint.Contains("stereo", StringComparison.Ordinal)) return "2.0";
        return null;
    }

    public static AutoSubtitleDecision DecideAutomaticSubtitle(
        string? activeAudioLanguage,
        string? userPreferredLanguage,
        IReadOnlyList<PlayerTrackOption> embeddedSubtitles,
        IReadOnlyList<ExternalSubtitleItem> externalSubtitles)
    {
        var pref = string.IsNullOrWhiteSpace(userPreferredLanguage) ? "pt-br" : userPreferredLanguage.Trim().ToLowerInvariant();
        if (pref == "off")
        {
            return new AutoSubtitleDecision(AutoSubtitleActionKind.Disable, -1, "Legendas desativadas nas preferências");
        }

        bool audioIsNative = IsSameLanguageFamily(activeAudioLanguage, pref);
        if (audioIsNative)
        {
            var forcedEmb = embeddedSubtitles.FirstOrDefault(t =>
                IsSameLanguageFamily($"{t.Language} {t.Label}", pref) && (t.IsForced || IsForcedIndicator(t.Label)));
            if (forcedEmb is not null)
            {
                return new AutoSubtitleDecision(AutoSubtitleActionKind.SelectEmbedded, forcedEmb.Index, "Legenda Forced automática (áudio no seu idioma)");
            }

            for (int i = 0; i < externalSubtitles.Count; i++)
            {
                var ext = externalSubtitles[i];
                var combined = $"{ext.Lang} {ext.Label} {ext.Url}";
                if (IsSameLanguageFamily(combined, pref) && IsForcedIndicator(combined))
                {
                    return new AutoSubtitleDecision(AutoSubtitleActionKind.SelectExternal, i, "Legenda Forced automática (áudio no seu idioma)");
                }
            }

            return new AutoSubtitleDecision(AutoSubtitleActionKind.Disable, -1, "Áudio no seu idioma sem legenda Forced");
        }

        int bestExtIdx = FindBestFullExternalSubtitle(externalSubtitles, pref);
        var bestEmb = FindBestFullEmbeddedSubtitle(embeddedSubtitles, pref);

        if (bestEmb is not null)
        {
            return new AutoSubtitleDecision(AutoSubtitleActionKind.SelectEmbedded, bestEmb.Index, $"Legenda embutida {FormatLanguageName(pref)} aplicada automaticamente");
        }

        if (bestExtIdx >= 0)
        {
            return new AutoSubtitleDecision(AutoSubtitleActionKind.SelectExternal, bestExtIdx, $"Legenda {FormatLanguageName(pref)} aplicada automaticamente");
        }

        if (!IsSameLanguageFamily(activeAudioLanguage, "en"))
        {
            var enEmb = FindBestFullEmbeddedSubtitle(embeddedSubtitles, "en");
            if (enEmb is not null)
            {
                return new AutoSubtitleDecision(AutoSubtitleActionKind.SelectEmbedded, enEmb.Index, "Legenda em Inglês aplicada (fallback)");
            }
            int enExt = FindBestFullExternalSubtitle(externalSubtitles, "en");
            if (enExt >= 0)
            {
                return new AutoSubtitleDecision(AutoSubtitleActionKind.SelectExternal, enExt, "Legenda em Inglês aplicada (fallback)");
            }
        }

        return new AutoSubtitleDecision(AutoSubtitleActionKind.Disable, -1, "Nenhuma legenda compatível encontrada");
    }

    /// <summary>
    /// Portado de breakPortugueseSubtitleTie (PlayerRuntimeControllerTracks.kt):
    /// prioriza pt-br não-forced -> pt genérico -> pt-pt, evitando SDH/forced quando há faixa completa.
    /// </summary>
    public static PlayerTrackOption? FindBestFullEmbeddedSubtitle(IReadOnlyList<PlayerTrackOption> tracks, string pref)
    {
        var normPref = NormalizeCode(pref);
        PlayerTrackOption? best = null;
        int bestScore = int.MinValue;
        foreach (var t in tracks)
        {
            var combined = $"{t.Language} {t.Label}";
            if (!IsSameLanguageFamily(combined, pref)) continue;

            var variant = DetectTrackLanguageVariant(t.Language, t.Label);
            bool forced = t.IsForced || IsForcedIndicator(combined);
            int score = 100;
            if (forced) score -= 80;

            if (normPref is "pt-br" or "pt")
            {
                if (variant == "pt-br") score += 30;
                else if (variant == "pt") score += 10;
                else if (variant == "pt-pt") score -= 10;
            }
            else if (normPref == "pt-pt")
            {
                if (variant == "pt-pt") score += 30;
                else if (variant == "pt") score += 10;
                else if (variant == "pt-br") score -= 10;
            }

            if (IsSdhIndicator(combined)) score -= 5;
            if (score > bestScore)
            {
                bestScore = score;
                best = t;
            }
        }
        return best;
    }

    public static int FindBestFullExternalSubtitle(IReadOnlyList<ExternalSubtitleItem> subs, string pref)
    {
        var normPref = NormalizeCode(pref);
        int bestIdx = -1;
        int bestScore = int.MinValue;
        for (int i = 0; i < subs.Count; i++)
        {
            var s = subs[i];
            if (string.IsNullOrWhiteSpace(s.Url)) continue;
            var combined = $"{s.Lang} {s.Label} {s.Url}";
            if (!IsSameLanguageFamily($"{s.Lang} {s.Label}", pref) &&
                !(normPref is "pt" or "pt-br" or "pt-pt" && ClassifyPortugueseCandidate(s.Lang, s.Label, s.Url) is PortugueseCandidateTier.ExplicitPtBr or PortugueseCandidateTier.ExplicitPt))
            {
                continue;
            }

            var variant = DetectTrackLanguageVariant(s.Lang, s.Label, s.Url);
            bool forced = IsForcedIndicator(combined);
            int score = 100;
            if (forced) score -= 80;

            if (normPref is "pt-br" or "pt")
            {
                if (variant == "pt-br") score += 30;
                else if (variant == "pt") score += 10;
                else if (variant == "pt-pt") score -= 10;
            }
            else if (normPref == "pt-pt")
            {
                if (variant == "pt-pt") score += 30;
                else if (variant == "pt") score += 10;
                else if (variant == "pt-br") score -= 10;
            }

            if (IsSdhIndicator(combined)) score -= 5;
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }
        return bestIdx;
    }
}
