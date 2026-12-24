using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Streams;

public enum EpisodeMatchKind
{
    NotApplicable = 0,
    Match = 1,
    Pack = 2,
    Unknown = 3,
    Mismatch = 4
}

public sealed record StreamEpisodeEvaluation(
    EpisodeMatchKind Kind,
    int? DetectedSeason,
    int? DetectedEpisode,
    bool IsPack,
    string BadgeText,
    string? CleanFilename);

/// <summary>
/// Extrai e compara temporada/episódio de fontes (séries e animes, incluindo numeração absoluta como
/// "Black Clover - 70", "E070", "Ep 70", "S01E70", "1x70", packs "01-170") para identificar claramente
/// cada fonte na lista de mídia e evitar abrir o episódio errado (ex.: E01 ao clicar em E70).
/// </summary>
public static class StreamEpisodeMatcher
{
    private static readonly Regex PackRangeRegex = new(
        @"(?:\b(?:S\d{1,2}\s*[-~–]\s*S?\d{1,2}|E?\d{1,3}\s*[-~–]\s*E?\d{2,4})\b|\b(?:COMPLETE|COMPLETA|BATCH|SEASON\s*PACK|FULL\s*SERIES)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // S01E70, S01.E070, S1 E70, T01E70
    private static readonly Regex SeasonEpisodeRegex = new(
        @"(?<![A-Za-z0-9])[ST](?<season>\d{1,2})[._\s-]*E(?<ep>\d{1,4})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 1x70, 01x070
    private static readonly Regex CrossSeasonEpisodeRegex = new(
        @"(?<![A-Za-z0-9])(?<season>\d{1,2})x(?<ep>\d{1,4})(?!\d)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Season 1 Episode 70 / Temporada 1 Episodio 70
    private static readonly Regex VerboseSeasonEpisodeRegex = new(
        @"\b(?:Season|Temporada)\s*(?<season>\d{1,2})[\s,._-]*(?:Episode|Epis[oó]dio|Ep\.?)\s*(?<ep>\d{1,4})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Explicit episode without season: E70, E070, EP70, Ep. 70, Episódio 70, #70
    private static readonly Regex ExplicitEpisodeOnlyRegex = new(
        @"(?:(?<![A-Za-z0-9])(?:EP?\.?|Epis[oó]dio|Episode)\s*0*(?<ep>\d{1,4})(?!\d|p\b|i\b|k\b|fps\b)|(?<=\s)#0*(?<ep>\d{1,4})\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Anime style: "Black Clover - 70 [1080p]", "Black Clover - 070 (1080p)", "Black Clover - 70v2"
    private static readonly Regex AnimeDashEpisodeRegex = new(
        @"(?:^|[\s._])[-–—]\s*0*(?<ep>\d{1,4})(?:v\d)?(?=$|[\s._\[\(\-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Bracketed episode: "[70]" or "[070]"
    private static readonly Regex BracketEpisodeRegex = new(
        @"\[0*(?<ep>\d{1,4})(?:v\d)?\]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Technical noise to strip before anime bare-number matching
    private static readonly Regex TechNoiseRegex = new(
        @"(?:\b(?:2160|1080|720|576|480|360)[pi]\b|\b(?:4k|8k|uhd|fhd|hd|hdr10\+?|hdr|sdr|dv|dovi)\b|\b(?:x|h\.?)?(?:264|265)\b|\b(?:hevc|avc|av1|vp9|xvid|divx)\b|\b(?:10|8|12)[\s-]*bit\b|\b(?:aac|ac3|eac3|ddp?|dts(?:-?hd)?|truehd|atmos|flac|mp3|opus)[\s._-]*(?:[257]\.[01])?\b|\b[257]\.[01]\b|\b\d+(?:\.\d+)?\s*(?:gb|mb|kb|gib|mib|kbps|mbps|fps|hz)\b|\[[0-9a-fA-F]{8}\]|\b(?:19\d{2}|20[0-3]\d)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoFilenameLineRegex = new(
        @"[^\r\n/\\]+\.(?:mkv|mp4|avi|m2ts|ts|webm|mov)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static StreamEpisodeEvaluation EvaluateStream(
        AddonStreamItem stream,
        int? targetSeason,
        int? targetEpisode)
    {
        var cleanFilename = ExtractBestFilename(stream);
        if (targetEpisode is null or <= 0)
        {
            return new StreamEpisodeEvaluation(
                EpisodeMatchKind.NotApplicable,
                null,
                null,
                false,
                string.Empty,
                cleanFilename);
        }

        // Priority order for detecting the ACTUAL file episode:
        // 1) Explicit Filename / ClientResolveFilename (most reliable — identifies the exact file inside a pack)
        // 2) Extracted video filename inside Description/Title
        // 3) Full Title + Description + Name
        var primaryText = !string.IsNullOrWhiteSpace(cleanFilename)
            ? cleanFilename!
            : $"{stream.Title}\n{stream.Description}\n{stream.Name}";

        var (detSeason, detEp, isPack) = ParseEpisodeInfo(primaryText);

        // If primary filename didn't yield an episode, inspect full stream text as fallback
        if (detEp is null && !string.IsNullOrWhiteSpace(cleanFilename))
        {
            var fallbackText = $"{stream.Title}\n{stream.Description}\n{stream.Name}";
            var fb = ParseEpisodeInfo(fallbackText);
            if (fb.Episode is not null)
            {
                detSeason = fb.Season;
                detEp = fb.Episode;
            }
            isPack = isPack || fb.IsPack;
        }

        if (detEp is > 0)
        {
            bool episodeMatches = detEp.Value == targetEpisode.Value;
            // For animes with absolute numbering (e.g. target S01E70 or S02E70), if detected season is absent
            // or matches targetSeason, it's a match. If both seasons are explicit and differ (e.g. S02E70 vs S01E70),
            // only flag mismatch when season differs AND episode differs or season is clearly wrong.
            bool seasonConflict = detSeason is > 0 && targetSeason is > 0 && detSeason.Value != targetSeason.Value;

            string detectedTag = detSeason is > 0
                ? $"S{detSeason.Value:00}E{detEp.Value:00}"
                : $"E{detEp.Value:00}";

            if (episodeMatches && !seasonConflict)
            {
                return new StreamEpisodeEvaluation(
                    EpisodeMatchKind.Match,
                    detSeason,
                    detEp,
                    false,
                    $"✓ {detectedTag}",
                    cleanFilename);
            }

            return new StreamEpisodeEvaluation(
                EpisodeMatchKind.Mismatch,
                detSeason,
                detEp,
                false,
                $"⚠ {detectedTag}",
                cleanFilename);
        }

        if (isPack)
        {
            return new StreamEpisodeEvaluation(
                EpisodeMatchKind.Pack,
                detSeason,
                null,
                true,
                "📦 Pack",
                cleanFilename);
        }

        return new StreamEpisodeEvaluation(
            EpisodeMatchKind.Unknown,
            detSeason,
            null,
            false,
            string.Empty,
            cleanFilename);
    }

    /// <summary>
    /// Retorna um score de aderência para seleção de arquivos em packs Debrid (TorBox, RD, Premiumize).
    /// 3 = SxxEyy exato, 2 = Episódio absoluto exato (ex: "- 70", "E70"), 1 = match secundário, 0 = sem match.
    /// </summary>
    public static int ScoreFilenameForEpisode(string filePath, int? targetSeason, int? targetEpisode)
    {
        if (string.IsNullOrWhiteSpace(filePath) || targetEpisode is null or <= 0)
        {
            return 0;
        }

        var leaf = Path.GetFileName(filePath.Trim());
        var (detSeason, detEp, _) = ParseEpisodeInfo(leaf);
        if (detEp is null)
        {
            // Try full path (folder may contain "Season 01")
            (detSeason, detEp, _) = ParseEpisodeInfo(filePath);
        }

        if (detEp is null || detEp.Value != targetEpisode.Value)
        {
            return 0;
        }

        if (detSeason is > 0 && targetSeason is > 0)
        {
            return detSeason.Value == targetSeason.Value ? 3 : 0;
        }

        // Anime absolute numbering or episode-only filename (e.g. "[SubsPlease] Black Clover - 70 (1080p).mkv")
        return 2;
    }

    public static (int? Season, int? Episode, bool IsPack) ParseEpisodeInfo(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, null, false);
        }

        // 1. S01E70 / T01E70
        var m = SeasonEpisodeRegex.Match(text);
        if (m.Success &&
            int.TryParse(m.Groups["season"].Value, out int s1) &&
            int.TryParse(m.Groups["ep"].Value, out int e1) &&
            e1 is > 0 and < 5000)
        {
            // Ignore pack range like "S01E01-E170" or "S01E01-170"
            if (!IsFollowedByEpisodeRange(text, m.Index + m.Length))
            {
                return (s1, e1, false);
            }
            return (s1, null, true);
        }

        // 2. 1x70
        m = CrossSeasonEpisodeRegex.Match(text);
        if (m.Success &&
            int.TryParse(m.Groups["season"].Value, out int s2) &&
            int.TryParse(m.Groups["ep"].Value, out int e2) &&
            e2 is > 0 and < 5000)
        {
            if (!IsFollowedByEpisodeRange(text, m.Index + m.Length))
            {
                return (s2, e2, false);
            }
            return (s2, null, true);
        }

        // 3. Season 1 Episode 70
        m = VerboseSeasonEpisodeRegex.Match(text);
        if (m.Success &&
            int.TryParse(m.Groups["season"].Value, out int s3) &&
            int.TryParse(m.Groups["ep"].Value, out int e3) &&
            e3 is > 0 and < 5000)
        {
            return (s3, e3, false);
        }

        // Check pack markers before falling back to bare episode numbers
        bool looksLikePack = PackRangeRegex.IsMatch(text);

        // 4. Explicit episode-only: E70, EP70, Ep. 70, Episódio 70, #70
        m = ExplicitEpisodeOnlyRegex.Match(text);
        if (m.Success &&
            int.TryParse(m.Groups["ep"].Value, out int e4) &&
            e4 is > 0 and < 5000)
        {
            if (!IsFollowedByEpisodeRange(text, m.Index + m.Length))
            {
                return (null, e4, false);
            }
            looksLikePack = true;
        }

        // 5. Anime dash / bracket numbering after stripping resolution, codec, bitrate, year, CRC32
        var cleaned = TechNoiseRegex.Replace(text, " ");
        m = AnimeDashEpisodeRegex.Match(cleaned);
        if (m.Success &&
            int.TryParse(m.Groups["ep"].Value, out int e5) &&
            e5 is > 0 and < 5000 &&
            !IsFollowedByEpisodeRange(cleaned, m.Index + m.Length))
        {
            return (null, e5, false);
        }

        m = BracketEpisodeRegex.Match(cleaned);
        if (m.Success &&
            int.TryParse(m.Groups["ep"].Value, out int e6) &&
            e6 is > 0 and < 5000)
        {
            return (null, e6, false);
        }

        return (null, null, looksLikePack);
    }

    public static string? ExtractBestFilename(AddonStreamItem stream)
    {
        if (!string.IsNullOrWhiteSpace(stream.Filename))
        {
            return Path.GetFileName(stream.Filename.Trim());
        }
        if (!string.IsNullOrWhiteSpace(stream.ClientResolveFilename))
        {
            return Path.GetFileName(stream.ClientResolveFilename.Trim());
        }

        var combined = $"{stream.Title}\n{stream.Description}";
        var m = VideoFilenameLineRegex.Match(combined);
        if (m.Success)
        {
            return m.Value.Trim();
        }

        if (!string.IsNullOrWhiteSpace(stream.Url) && Uri.TryCreate(stream.Url, UriKind.Absolute, out var uri))
        {
            var seg = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(seg) && VideoFilenameLineRegex.IsMatch(seg))
            {
                return seg.Trim();
            }
        }

        return null;
    }

    private static bool IsFollowedByEpisodeRange(string text, int endIndex)
    {
        if (endIndex >= text.Length) return false;
        int lookahead = Math.Min(12, text.Length - endIndex);
        var tail = text.AsSpan(endIndex, lookahead);
        int i = 0;
        while (i < tail.Length && tail[i] == ' ') i++;
        if (i >= tail.Length) return false;
        if (tail[i] is not ('-' or '~' or '–')) return false;
        i++;
        while (i < tail.Length && tail[i] == ' ') i++;
        if (i < tail.Length && (tail[i] == 'E' || tail[i] == 'e')) i++;
        return i < tail.Length && char.IsDigit(tail[i]);
    }

    // ── Proteção contra idioma estrangeiro indesejado (ex.: dublagem russa/francesa/alemã) ──
    private static readonly Regex CyrillicRegex = new(@"[\u0400-\u04FF]", RegexOptions.None);
    private static readonly Regex PreferredPtDubRegex = new(
        @"(?:🇧🇷|🇵🇹|\[PT\]|\(PT\)|\b(?:PT[._\s-]?BR|PTBR|PT[._\s-]?PT|PORTUGUESE|PORTUGU[EÊ]S|DUBLADO|DUB|NACIONAL|POR|BRA)\b)",
        RegexOptions.IgnoreCase);
    private static readonly Regex PreferredPtSubRegex = new(
        @"\b(?:LEGENDADO|LEG|PT[._\s-]?SUB|SUB[._\s-]?PT)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex MultiAudioRegex = new(
        @"\bMULTI(?:[._\s-]?(?:AUDIO|SUBS?))?\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex DualAudioRegex = new(
        @"\bDUAL(?:[._\s-]?AUDIO)?\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex EnglishTagRegex = new(
        @"(?:🇺🇸|🇬🇧|\b(?:ENG|ENGLISH|INGL[EÊ]S)\b)",
        RegexOptions.IgnoreCase);
    private static readonly Regex ForeignDubOnlyRegex = new(
        @"(?:🇷🇺|🇺🇦|🇫🇷|🇩🇪|🇮🇹|🇵🇱|🇮🇳|🇹🇷|🇪🇸|🇲🇽|\b(?:RUS|RUSSIAN|UKR|UKRAINIAN|LOSTFILM|HDREZKA|KUBIK|NEWSTUDIO|BAIBAKO|COLDFILM|ALEXFILM|JASKIER|ANILIBRIA|ANIDUB|MVO|DVO|AVO|FRENCH|TRUEFRENCH|SUBFRENCH|VOSTFR|VFF|VFQ|VF2|VF|FRE|FRA|GERMAN|GER|DEUTSCH|ITALIAN|ITA|POLISH|POL|LEKTOR|HINDI|TAMIL|TELUGU|TURKISH|TUR|SPANISH|ESP|CASTELLANO|LATINO)\b)",
        RegexOptions.IgnoreCase);

    /// <summary>
    /// Classifica a afinidade de idioma da fonte para priorizar PT-BR/Dublado e evitar troca automática para EN/FR/RU:
    /// 0 = PT-BR / Dublado explícito, 1 = PT-BR Legendado ou Multi (sem tag estrangeira), 2 = Neutro/Original/EN/Dual-Audio,
    /// 3 = Multi/EN com tag estrangeira (ex.: MULTI+FRENCH), 4 = dublagem/legenda estrangeira exclusiva (ex.: VOSTFR/VF/RUS).
    /// </summary>
    public static int EvaluateLanguageTier(AddonStreamItem stream, string? preferredAudioLang)
    {
        var text = $"{stream.Name}\n{stream.Title}\n{stream.Description}\n{stream.Filename}";
        var pref = (preferredAudioLang ?? "pt").Trim().ToLowerInvariant();

        bool hasPtDub = PreferredPtDubRegex.IsMatch(text);
        bool hasPtSub = PreferredPtSubRegex.IsMatch(text);
        bool hasMulti = MultiAudioRegex.IsMatch(text);
        bool hasDual = DualAudioRegex.IsMatch(text);
        bool hasEn = EnglishTagRegex.IsMatch(text);
        bool hasForeign = CyrillicRegex.IsMatch(text) || ForeignDubOnlyRegex.IsMatch(text);

        if (pref.StartsWith("pt", StringComparison.Ordinal))
        {
            if (hasPtDub) return 0;
            if (hasPtSub) return 1;
            if (hasForeign)
            {
                return (hasMulti || hasEn) ? 3 : 4;
            }
            if (hasMulti) return 1;
            // Em animes, "Dual-Audio" geralmente é JP+EN (não PT-BR), então fica no tier 2 (abaixo de PT-BR/Multi)
            return hasDual ? 2 : 2;
        }

        if (pref.StartsWith("en", StringComparison.Ordinal))
        {
            if (hasEn) return 0;
            if (hasForeign)
            {
                return (hasMulti || hasDual) ? 3 : 4;
            }
            return (hasMulti || hasDual) ? 1 : 2;
        }

        if (hasForeign && !hasMulti && !hasPtDub && !hasPtSub && !hasEn) return 4;
        return 2;
    }

    // ── Proteção contra fonte de outra série/filme (Consenso de Título do Lote + Título Esperado) ──
    private static readonly Regex TitleCutoffRegex = new(
        @"(?:\b[ST]\d{1,2}[._\s-]*E\d{1,4}\b|\b\d{1,2}x\d{1,4}\b|\b(?:Season|Temporada)\s*\d{1,2}\b|\b(?:19\d{2}|20[0-3]\d)\b|\b(?:2160|1080|720|576|480)[pi]\b|\b(?:4K|UHD|WEB[._\s-]?DL|WEBRip|BluRay|BDRip|HDRip|HDTV|REMUX|COMPLETE)\b)",
        RegexOptions.IgnoreCase);
    private static readonly Regex LeadingBracketTagRegex = new(
        @"^(?:\s*\[[^\]]+\]\s*|\s*\([^\)]+\)\s*)+",
        RegexOptions.None);
    private static readonly HashSet<string> TitleStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "into", "that", "this", "part", "vol", "episode", "season",
        "dos", "das", "com", "para", "por", "uma", "uns", "umas", "que", "del", "los", "las", "les", "des",
        "mkv", "mp4", "avi", "webm", "mov", "stream", "video", "torrent", "debrid", "cached", "rd", "tb", "pm"
    };

    public static HashSet<string> BuildBatchTitleConsensusTokens(IEnumerable<AddonStreamItem> batch, string? expectedTitle)
    {
        var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in ExtractSignificantWords(expectedTitle))
        {
            accepted.Add(tok);
        }

        // Consenso entre as fontes retornadas para o mesmo IMDb/TMDB ID (suporta títulos PT-BR vs EN sem falso positivo!)
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int validStreams = 0;
        foreach (var s in batch)
        {
            var words = ExtractStreamMediaTitleWords(s);
            if (words.Count == 0) continue;
            validStreams++;
            foreach (var w in words)
            {
                counts[w] = counts.TryGetValue(w, out int c) ? c + 1 : 1;
            }
        }

        if (validStreams >= 3)
        {
            int threshold = Math.Max(2, (int)Math.Ceiling(validStreams * 0.35));
            foreach (var kv in counts)
            {
                if (kv.Value >= threshold)
                {
                    accepted.Add(kv.Key);
                }
            }
        }

        return accepted;
    }

    public static bool IsLikelyWrongSeriesOrMovie(AddonStreamItem stream, HashSet<string> consensusTokens)
    {
        if (consensusTokens.Count < 2)
        {
            return false;
        }
        var streamWords = ExtractStreamMediaTitleWords(stream);
        if (streamWords.Count < 2)
        {
            return false;
        }
        foreach (var w in streamWords)
        {
            if (consensusTokens.Contains(w))
            {
                return false;
            }
        }
        return true;
    }

    private static HashSet<string> ExtractStreamMediaTitleWords(AddonStreamItem stream)
    {
        var raw = ExtractBestFilename(stream);
        if (string.IsNullOrWhiteSpace(raw))
        {
            var firstLine = (stream.Title ?? string.Empty).Split('\n', '\r')[0].Trim();
            if (string.IsNullOrWhiteSpace(firstLine))
            {
                firstLine = (stream.Description ?? string.Empty).Split('\n', '\r')[0].Trim();
            }
            raw = firstLine;
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var cleaned = LeadingBracketTagRegex.Replace(raw, string.Empty);
        var m = TitleCutoffRegex.Match(cleaned);
        if (m.Success && m.Index > 0)
        {
            cleaned = cleaned[..m.Index];
        }
        return ExtractSignificantWords(cleaned);
    }

    private static HashSet<string> ExtractSignificantWords(string? text)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return result;

        var normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        foreach (var part in sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length >= 3 && !TitleStopWords.Contains(part) && !part.All(char.IsDigit))
            {
                result.Add(part);
            }
        }
        return result;
    }

    // ── Badges ricos de idioma (Dublado/Dual/PT-BR/Legendado) e disponibilidade (Cache/Usenet/Uncached/Offline) ──
    public enum StreamAvailabilityKind
    {
        Cached = 0,
        Usenet = 1,
        Direct = 2,
        Uncached = 3,
        P2P = 4,
        Failed = 5
    }

    public sealed record StreamDisplayBadges(
        StreamAvailabilityKind Availability,
        string AvailabilityLabel,
        string AvailabilityColorHex,
        string? LanguageLabel,
        string? LanguageColorHex,
        bool IsPortugueseOrDub,
        bool IsCachedOrInstant,
        bool IsForeignOnly,
        string? HdrTag);

    private static readonly Regex DubladoExplicitRegex = new(
        @"(?:🇧🇷|🇵🇹|\b(?:DUBLADO|NACIONAL|PT[._\s-]?BR|PTBR|PORTUGUESE|PORTUGU[EÊ]S)\b)",
        RegexOptions.IgnoreCase);
    private static readonly Regex LegendadoExplicitRegex = new(
        @"\b(?:LEGENDADO|LEG\.?|PT[._\s-]?SUB|SUB[._\s-]?PT|SUBBED)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex UncachedHintRegex = new(
        @"(?:⏳|⬇|⏬|🔴|❌|\b(?:UNCACHED|NOT[._\s-]?CACHED|DOWNLOAD(?:ING)?|QUEUE[D]?|OFFLINE|UNAVAILABLE|RATE[._\s-]?LIMIT)\b|\b(?:TB|RD|PM|AD|ED)[\s_-]*⏳)",
        RegexOptions.IgnoreCase);
    private static readonly Regex CachedHintRegex = new(
        @"(?:⚡|🟢|✅|\b(?:CACHED|INSTANT|READY)\b|\b(?:TB|RD|PM|AD|ED|DL)\+)",
        RegexOptions.IgnoreCase);
    private static readonly Regex UsenetHintRegex = new(
        @"\b(?:USENET|NZB|EASYNEWS|NEWZNAB)\b",
        RegexOptions.IgnoreCase);
    private static readonly Regex HdrTagRegex = new(
        @"\b(?<dv>DV|DOVI|DOLBY[._\s-]?VISION)\b|\b(?<hdr10p>HDR10\+|HDR10PLUS)\b|\b(?<hdr>HDR10|HDR)\b",
        RegexOptions.IgnoreCase);

    public static StreamDisplayBadges EvaluateDisplayBadges(AddonStreamItem stream, bool markedFailed = false)
    {
        var text = $"{stream.Name}\n{stream.Title}\n{stream.Description}\n{stream.Filename}\n{stream.ClientResolveFilename}";

        // 1. Disponibilidade (Online/Em Cache vs Usenet vs Uncached vs P2P vs Falhou na sessão)
        StreamAvailabilityKind avail;
        string availLabel;
        string availColor;

        if (markedFailed)
        {
            avail = StreamAvailabilityKind.Failed;
            availLabel = "✕ Offline";
            availColor = "#FF453A";
        }
        else if (stream.DebridCacheVerified == true)
        {
            avail = StreamAvailabilityKind.Cached;
            availLabel = "Em Cache";
            availColor = "#30D158";
        }
        else if (stream.DebridCacheVerified == false)
        {
            avail = StreamAvailabilityKind.Uncached;
            availLabel = "Debrid";
            availColor = "#FFD60A";
        }
        else if (UncachedHintRegex.IsMatch(text))
        {
            avail = StreamAvailabilityKind.Uncached;
            availLabel = "⏳ Baixar";
            availColor = "#FFD60A";
        }
        else if (UsenetHintRegex.IsMatch(text))
        {
            avail = StreamAvailabilityKind.Usenet;
            availLabel = "☁ Usenet";
            availColor = "#64D2FF";
        }
        else if (CachedHintRegex.IsMatch(text))
        {
            avail = StreamAvailabilityKind.Cached;
            availLabel = "⚡ Em Cache";
            availColor = "#30D158";
        }
        else if (stream.IsDirectHttp)
        {
            avail = StreamAvailabilityKind.Direct;
            availLabel = "● Online";
            availColor = "#30D158";
        }
        else if (stream.HasTorrentReference)
        {
            avail = StreamAvailabilityKind.Uncached;
            availLabel = "⏳ Debrid";
            availColor = "#FFD60A";
        }
        else
        {
            avail = StreamAvailabilityKind.P2P;
            availLabel = "⚠ P2P";
            availColor = "#FF9F0A";
        }

        // 2. Idioma / Áudio (Dublado / Dual Audio / Legendado / EN / Estrangeiro)
        bool hasDubPt = DubladoExplicitRegex.IsMatch(text);
        bool hasDual = MultiAudioRegex.IsMatch(text) || DualAudioRegex.IsMatch(text);
        bool hasLeg = LegendadoExplicitRegex.IsMatch(text);
        bool hasEn = EnglishTagRegex.IsMatch(text);
        bool hasForeign = CyrillicRegex.IsMatch(text) || ForeignDubOnlyRegex.IsMatch(text);

        string? langLabel = null;
        string? langColor = null;
        bool isPtOrDub = false;
        bool isForeignOnly = false;

        if (hasDubPt && hasDual)
        {
            langLabel = "🇧🇷 Dual/Dub";
            langColor = "#30D158";
            isPtOrDub = true;
        }
        else if (hasDubPt)
        {
            langLabel = "🇧🇷 Dublado";
            langColor = "#30D158";
            isPtOrDub = true;
        }
        else if (hasDual && !hasForeign)
        {
            langLabel = "🔊 Dual Audio";
            langColor = "#64D2FF";
            isPtOrDub = true;
        }
        else if (hasLeg)
        {
            langLabel = "💬 Legendado";
            langColor = "#BF5AF2";
            isPtOrDub = true;
        }
        else if (hasForeign && !hasDual && !hasEn)
        {
            langLabel = "⚠ Estrang.";
            langColor = "#FF453A";
            isForeignOnly = true;
        }
        else if (hasEn)
        {
            langLabel = "🇺🇸 EN";
            langColor = "#AEAEB2";
        }

        // 3. HDR / Dolby Vision tag
        string? hdrTag = null;
        var hm = HdrTagRegex.Match(text);
        if (hm.Success)
        {
            if (hm.Groups["dv"].Success) hdrTag = "DV";
            else if (hm.Groups["hdr10p"].Success) hdrTag = "HDR10+";
            else if (hm.Groups["hdr"].Success) hdrTag = "HDR";
        }

        bool isCachedOrInstant = avail is StreamAvailabilityKind.Cached or StreamAvailabilityKind.Usenet or StreamAvailabilityKind.Direct;
        return new StreamDisplayBadges(avail, availLabel, availColor, langLabel, langColor, isPtOrDub, isCachedOrInstant, isForeignOnly, hdrTag);
    }
}
