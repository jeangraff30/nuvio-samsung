using System.Globalization;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Streams;

/// <summary>
/// Structured technical and display metadata extracted from a Stremio/Debrid stream,
/// matching Nuvio Android's DirectDebridStreamFilter + DebridStreamFormatter + StreamTextSizeParser.
/// </summary>
public sealed record ParsedStreamMetadata(
    string CleanName,
    string? RawFilename,
    string? Resolution,
    string? Quality,
    bool HasDolbyVision,
    string? HdrFormat,
    bool HasTenBit,
    bool HasImax,
    string? VideoCodec,
    bool HasDolbyAtmos,
    string? AudioCodec,
    string? AudioChannels,
    string? LanguageTag,
    string? Edition,
    string? ReleaseGroup,
    string? DebridService,
    long? FileSizeBytes,
    int? Seeders,
    bool HasSubtitlesHint,
    bool HasSdhHint);

public static class StreamMetadataParser
{
    private static readonly Regex SizeInTextRegex = new(
        @"(?<val>\d+(?:[.,]\d+)?)\s*(?<unit>TiB|TB|GiB|GB|MiB|MB)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SeedersRegex = new(
        @"(?:👤|👥|\bseeds?:?|\bseeders?:?)\s*(?<count>\d{1,6})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReleaseGroupBracketRegex = new(
        @"^\s*\[(?<grp>[A-Za-z0-9][A-Za-z0-9._\s-]{1,22})\]",
        RegexOptions.Compiled);

    private static readonly Regex VideoExtTrimRegex = new(
        @"\.(?:mkv|mp4|avi|m2ts|ts|webm|mov)(?=\s*(?:[\[\(]|$))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReleaseGroupDashRegex = new(
        @"-(?<grp>[A-Za-z0-9][A-Za-z0-9_]{1,22})(?:\s*[\[\(].*)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Resolution2160Regex = new(@"(?:^|[^a-z0-9])(2160p?|4k|uhd)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Resolution1440Regex = new(@"(?:^|[^a-z0-9])(1440p?|2k)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Resolution1080Regex = new(@"(?:^|[^a-z0-9])(1080p?|fhd)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Resolution720Regex = new(@"(?:^|[^a-z0-9])(720p?)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Resolution576Regex = new(@"(?:^|[^a-z0-9])(576p?)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Resolution480Regex = new(@"(?:^|[^a-z0-9])(480p?|sd)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DolbyVisionRegex = new(@"(?:^|[^a-z0-9])(dv|dovi|dolby[ ._-]?vision)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Hdr10PlusRegex = new(@"(?:^|[^a-z0-9])(hdr10\+|hdr10plus)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Hdr10Regex = new(@"(?:^|[^a-z0-9])(hdr10)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HdrGenericRegex = new(@"(?:^|[^a-z0-9])(hdr)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HlgRegex = new(@"(?:^|[^a-z0-9])(hlg)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TenBitRegex = new(@"(?:^|[^a-z0-9])(10[ ._-]?bit|hi10p?)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ImaxRegex = new(@"(?:^|[^a-z0-9])(imax)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AtmosRegex = new(@"(?:^|[^a-z0-9])(atmos|dolby[ ._-]?atmos)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrueHdRegex = new(@"(?:^|[^a-z0-9])(true[ ._-]?hd)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DtsXRegex = new(@"(?:^|[^a-z0-9])(dts[:._-]?x)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DtsHdMaRegex = new(@"(?:^|[^a-z0-9])(dts[ ._-]?hd[ ._-]?ma)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DtsHdRegex = new(@"(?:^|[^a-z0-9])(dts[ ._-]?hd)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DtsRegex = new(@"(?:^|[^a-z0-9])(dts)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DdpRegex = new(@"(?:^|[^a-z0-9])(dd\+|ddp|e[ ._-]?ac[ ._-]?3|dolby[ ._-]?digital[ ._-]?plus)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DdRegex = new(@"(?:^|[^a-z0-9])(dd(?=[ ._-]*[2567]\.[01]|[^a-z0-9]|$)|ac[ ._-]?3|dolby[ ._-]?digital)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex FlacRegex = new(@"(?:^|[^a-z0-9])(flac)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OpusRegex = new(@"(?:^|[^a-z0-9])(opus)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AacRegex = new(@"(?:^|[^a-z0-9])(aac)(?:[^a-z]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Ch71Regex = new(@"(?:^|[^0-9])(7\.1|8ch)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Ch61Regex = new(@"(?:^|[^0-9])(6\.1)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Ch51Regex = new(@"(?:^|[^0-9])(5\.1|6ch)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Ch20Regex = new(@"(?:^|[^0-9])(2\.0|2ch)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Av1Regex = new(@"(?:^|[^a-z0-9])(av1)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HevcRegex = new(@"(?:^|[^a-z0-9])(hevc|[xh]\.?265)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AvcRegex = new(@"(?:^|[^a-z0-9])(avc|[xh]\.?264)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DebridServiceRegex = new(
        @"(?:^|[^a-z0-9])(?<rd>real[ ._-]?debrid|rd\+)|(?:^|[^a-z0-9])(?<tb>torbox|tb\+)|(?:^|[^a-z0-9])(?<pm>premiumize|pm\+)|(?:^|[^a-z0-9])(?<ad>alldebrid|ad\+)|(?:^|[^a-z0-9])(?<ed>easydebrid|ed\+)|(?:^|[^a-z0-9])(?<dl>debrid[ ._-]?link|dl\+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EditionRegex = new(
        @"\b(?<ext>EXTENDED|ESTENDIDA)\b|\b(?<rem>REMASTERED|REMASTER)\b|\b(?<dir>DIRECTOR'?S[ ._-]?CUT)\b|\b(?<unr>UNRATED)\b|\b(?<theat>THEATRICAL)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SdhRegex = new(@"(?:^|[^a-z0-9])(sdh)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CcRegex = new(@"(?:^|[^a-z0-9])(cc|multi[ ._-]?subs?|subbed|legendado)(?:[^a-z0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CleanCutoffRegex = new(
        @"(?:\b(?:2160|1440|1080|720|576|480)[pi]\b|\b(?:4K|UHD|FHD|WEB[._\s-]?DL|WEBRip|Blu[._\s-]?Ray|BDRip|BRRip|REMUX|HDRip|HDTV|DVDRip|HEVC|AVC|[xh]\.?26[45]|AV1|HDR10\+?|HDR|DoVi|DV|ATMOS|TrueHD|DDP|DD\+|EAC3|AC3|DTS|AAC|FLAC|10bit|DUAL|MULTI|DUBLADO|NACIONAL)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StripLeadingEmojiOrSymbolsRegex = new(
        @"^[\s\p{So}\p{Cs}⚡✓✔⚠✕●★▶📀💾👤👥🌐🔊💬⏳☁📦\[\(•·|—–-]+",
        RegexOptions.Compiled);

    private static readonly HashSet<string> InvalidGroupTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "DL", "RIP", "RAY", "HD", "MA", "BIT", "AUDIO", "SUB", "SUBS", "BR", "PT", "EN", "US",
        "264", "265", "X264", "X265", "H264", "H265", "HEVC", "AVC", "AV1", "WEB", "HDR", "SDR", "DV"
    };

    public static ParsedStreamMetadata Parse(AddonStreamItem stream, bool markedFailed = false)
    {
        var rawFilename = StreamEpisodeMatcher.ExtractBestFilename(stream);
        var fullText = string.Join("\n", new[]
        {
            stream.Name,
            stream.Title,
            stream.Description,
            rawFilename,
            stream.ClientResolveFilename
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var badges = StreamEpisodeMatcher.EvaluateDisplayBadges(stream, markedFailed);

        var resolution = DetectResolution(fullText);
        var quality = DetectQuality(fullText);
        bool hasDv = DolbyVisionRegex.IsMatch(fullText);
        var hdrFormat = DetectHdr(fullText);
        bool hasTenBit = TenBitRegex.IsMatch(fullText);
        bool hasImax = ImaxRegex.IsMatch(fullText);
        var videoCodec = DetectVideoCodec(fullText, stream.Compatibility.VideoFormat);

        bool hasAtmos = AtmosRegex.IsMatch(fullText);
        var audioCodec = DetectAudioCodec(fullText, stream.Compatibility.AudioFormat);
        var audioChannels = DetectAudioChannels(fullText);

        var edition = DetectEdition(fullText);
        var releaseGroup = ExtractReleaseGroup(rawFilename, stream.Title, stream.Description);
        var debridService = DetectDebridService(stream, fullText);
        var fileSize = stream.VideoSize is > 0 ? stream.VideoSize : ExtractSizeBytes(fullText);
        var seeders = ExtractSeeders(fullText);

        bool hasSdh = SdhRegex.IsMatch(fullText);
        bool hasSubs = stream.Subtitles.Count > 0 || CcRegex.IsMatch(fullText);

        var languageTag = ResolveCleanLanguageTag(badges);
        var cleanName = BuildCleanDisplayName(stream, rawFilename);

        return new ParsedStreamMetadata(
            CleanName: cleanName,
            RawFilename: rawFilename,
            Resolution: resolution,
            Quality: quality,
            HasDolbyVision: hasDv,
            HdrFormat: hdrFormat,
            HasTenBit: hasTenBit,
            HasImax: hasImax,
            VideoCodec: videoCodec,
            HasDolbyAtmos: hasAtmos,
            AudioCodec: audioCodec,
            AudioChannels: audioChannels,
            LanguageTag: languageTag,
            Edition: edition,
            ReleaseGroup: releaseGroup,
            DebridService: debridService,
            FileSizeBytes: fileSize,
            Seeders: seeders,
            HasSubtitlesHint: hasSubs,
            HasSdhHint: hasSdh);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
        if (gb >= 1.0) return $"{gb:0.0} GB";
        double mb = bytes / (1024.0 * 1024.0);
        return $"{mb:0} MB";
    }

    private static string? DetectResolution(string text)
    {
        if (Resolution2160Regex.IsMatch(text)) return "4K";
        if (Resolution1440Regex.IsMatch(text)) return "1440p";
        if (Resolution1080Regex.IsMatch(text)) return "1080p";
        if (Resolution720Regex.IsMatch(text)) return "720p";
        if (Resolution576Regex.IsMatch(text)) return "576p";
        if (Resolution480Regex.IsMatch(text)) return "480p";
        return null;
    }

    private static string? DetectQuality(string text)
    {
        var lower = text.ToLowerInvariant();
        if (lower.Contains("remux")) return "REMUX";
        if (lower.Contains("blu-ray") || lower.Contains("bluray") || lower.Contains("bdrip") || lower.Contains("brrip")) return "BluRay";
        if (lower.Contains("web-dl") || lower.Contains("webdl")) return "WEB-DL";
        if (lower.Contains("webrip") || lower.Contains("web-rip")) return "WEBRip";
        if (lower.Contains("hdrip") || lower.Contains("hd-rip")) return "HDRip";
        if (lower.Contains("hdtv")) return "HDTV";
        if (lower.Contains("dvdrip")) return "DVDRip";
        if (Regex.IsMatch(lower, @"(?:^|[^a-z0-9])cam(?:[^a-z0-9]|$)")) return "CAM";
        if (Regex.IsMatch(lower, @"(?:^|[^a-z0-9])(?:ts|telesync)(?:[^a-z0-9]|$)")) return "TS";
        return null;
    }

    private static string? DetectHdr(string text)
    {
        if (Hdr10PlusRegex.IsMatch(text)) return "HDR10+";
        if (Hdr10Regex.IsMatch(text)) return "HDR10";
        if (HlgRegex.IsMatch(text)) return "HLG";
        if (HdrGenericRegex.IsMatch(text)) return "HDR";
        return null;
    }

    private static string? DetectVideoCodec(string text, string? compatVideo)
    {
        if (Av1Regex.IsMatch(text)) return "AV1";
        if (HevcRegex.IsMatch(text)) return "HEVC";
        if (AvcRegex.IsMatch(text)) return "H.264";
        if (!string.IsNullOrWhiteSpace(compatVideo))
        {
            if (compatVideo.Contains("HEVC", StringComparison.OrdinalIgnoreCase) || compatVideo.Contains("265", StringComparison.OrdinalIgnoreCase)) return "HEVC";
            if (compatVideo.Contains("AV1", StringComparison.OrdinalIgnoreCase)) return "AV1";
            if (compatVideo.Contains("264", StringComparison.OrdinalIgnoreCase) || compatVideo.Contains("AVC", StringComparison.OrdinalIgnoreCase)) return "H.264";
        }
        return null;
    }

    private static string? DetectAudioCodec(string text, string? compatAudio)
    {
        if (TrueHdRegex.IsMatch(text)) return "TrueHD";
        if (DtsXRegex.IsMatch(text)) return "DTS:X";
        if (DtsHdMaRegex.IsMatch(text)) return "DTS-HD MA";
        if (DtsHdRegex.IsMatch(text)) return "DTS-HD";
        if (DtsRegex.IsMatch(text)) return "DTS";
        if (DdpRegex.IsMatch(text)) return "DD+";
        if (DdRegex.IsMatch(text)) return "DD";
        if (FlacRegex.IsMatch(text)) return "FLAC";
        if (OpusRegex.IsMatch(text)) return "Opus";
        if (AacRegex.IsMatch(text)) return "AAC";
        if (!string.IsNullOrWhiteSpace(compatAudio))
        {
            if (compatAudio.Contains("EAC3", StringComparison.OrdinalIgnoreCase) || compatAudio.Contains("DD+", StringComparison.OrdinalIgnoreCase)) return "DD+";
            if (compatAudio.Contains("AC3", StringComparison.OrdinalIgnoreCase)) return "DD";
            if (compatAudio.Contains("AAC", StringComparison.OrdinalIgnoreCase)) return "AAC";
        }
        return null;
    }

    private static string? DetectAudioChannels(string text)
    {
        if (Ch71Regex.IsMatch(text)) return "7.1";
        if (Ch61Regex.IsMatch(text)) return "6.1";
        if (Ch51Regex.IsMatch(text)) return "5.1";
        if (Ch20Regex.IsMatch(text)) return "2.0";
        return null;
    }

    private static string? DetectEdition(string text)
    {
        var m = EditionRegex.Match(text);
        if (!m.Success) return null;
        if (m.Groups["ext"].Success) return "Extended";
        if (m.Groups["rem"].Success) return "Remastered";
        if (m.Groups["dir"].Success) return "Director's Cut";
        if (m.Groups["unr"].Success) return "Unrated";
        if (m.Groups["theat"].Success) return "Theatrical";
        return null;
    }

    private static string? DetectDebridService(AddonStreamItem stream, string text)
    {
        var svc = (stream.ClientResolveService ?? string.Empty).Trim().ToLowerInvariant();
        if (svc is "realdebrid" or "real-debrid" or "rd") return "RD+";
        if (svc is "torbox" or "tb") return "TB+";
        if (svc is "premiumize" or "pm") return "PM+";
        if (svc is "alldebrid" or "ad") return "AD+";
        if (svc is "easydebrid" or "ed") return "ED+";

        var m = DebridServiceRegex.Match(text);
        if (!m.Success) return null;
        if (m.Groups["rd"].Success) return "RD+";
        if (m.Groups["tb"].Success) return "TB+";
        if (m.Groups["pm"].Success) return "PM+";
        if (m.Groups["ad"].Success) return "AD+";
        if (m.Groups["ed"].Success) return "ED+";
        if (m.Groups["dl"].Success) return "DL+";
        return null;
    }

    private static long? ExtractSizeBytes(string text)
    {
        var m = SizeInTextRegex.Match(text);
        if (!m.Success) return null;
        var rawNum = m.Groups["val"].Value.Replace(',', '.');
        if (!double.TryParse(rawNum, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val <= 0)
        {
            return null;
        }
        var unit = m.Groups["unit"].Value.ToUpperInvariant();
        double mult = unit switch
        {
            "TB" or "TIB" => 1024.0 * 1024.0 * 1024.0 * 1024.0,
            "GB" or "GIB" => 1024.0 * 1024.0 * 1024.0,
            _ => 1024.0 * 1024.0
        };
        return (long)Math.Round(val * mult);
    }

    private static int? ExtractSeeders(string text)
    {
        var m = SeedersRegex.Match(text);
        if (m.Success && int.TryParse(m.Groups["count"].Value, out int count) && count > 0)
        {
            return count;
        }
        return null;
    }

    private static string? ExtractReleaseGroup(string? filename, string? title, string? description)
    {
        var candidate = !string.IsNullOrWhiteSpace(filename)
            ? filename!
            : FirstNonEmptyLine(title, description);
        if (string.IsNullOrWhiteSpace(candidate)) return null;

        // 1. Anime fansub prefix: "[SubsPlease] Title - 07 (1080p).mkv"
        var bm = ReleaseGroupBracketRegex.Match(candidate);
        if (bm.Success)
        {
            var g = bm.Groups["grp"].Value.Trim();
            if (!InvalidGroupTokens.Contains(g) && !g.All(char.IsDigit))
            {
                return g;
            }
        }

        // 2. Scene / P2P trailing "-GROUP.mkv"
        var trimmedForDash = VideoExtTrimRegex.Replace(candidate.Trim(), string.Empty).Trim();
        var dm = ReleaseGroupDashRegex.Match(trimmedForDash);
        if (dm.Success)
        {
            var g = dm.Groups["grp"].Value.Trim('.');
            if (g.Length >= 2 && !InvalidGroupTokens.Contains(g) && !g.All(char.IsDigit))
            {
                return g;
            }
        }

        return null;
    }

    private static string? ResolveCleanLanguageTag(StreamEpisodeMatcher.StreamDisplayBadges badges)
    {
        if (string.IsNullOrWhiteSpace(badges.LanguageLabel)) return null;
        if (badges.LanguageLabel.Contains("Dual/Dub", StringComparison.OrdinalIgnoreCase)) return "PT-BR · DUAL";
        if (badges.LanguageLabel.Contains("Dublado", StringComparison.OrdinalIgnoreCase)) return "PT-BR";
        if (badges.LanguageLabel.Contains("Dual", StringComparison.OrdinalIgnoreCase)) return "DUAL";
        if (badges.LanguageLabel.Contains("Legendado", StringComparison.OrdinalIgnoreCase)) return "LEG";
        if (badges.LanguageLabel.Contains("EN", StringComparison.OrdinalIgnoreCase)) return "EN";
        if (badges.IsForeignOnly) return "ESTRANG.";
        return null;
    }

    private static string BuildCleanDisplayName(AddonStreamItem stream, string? rawFilename)
    {
        // Prefere o nome do arquivo real ou primeira linha limpa (sem emojis/poluição)
        string raw = !string.IsNullOrWhiteSpace(rawFilename)
            ? rawFilename!
            : FirstNonEmptyLine(stream.Title, stream.Description, stream.Name);

        if (string.IsNullOrWhiteSpace(raw)) return "Fonte de Vídeo";

        // Remove extensão .mkv/.mp4/.avi
        raw = Regex.Replace(raw, @"\.(?:mkv|mp4|avi|m2ts|ts|webm|mov)$", string.Empty, RegexOptions.IgnoreCase).Trim();
        // Remove prefixo [Fansub] para o título principal (o grupo já aparece nos metadados abaixo)
        raw = Regex.Replace(raw, @"^(?:\s*\[[^\]]+\]\s*)+", string.Empty).Trim();
        raw = StripLeadingEmojiOrSymbolsRegex.Replace(raw, string.Empty).Trim();

        // Converte separadores de nome de arquivo ("Dark.Matter.2024.S01E01.2160p...") em espaços limpos
        string readable = raw.Replace('.', ' ').Replace('_', ' ');
        readable = Regex.Replace(readable, @"\s+", " ").Trim();

        // Corta a cauda técnica redundante (que já aparece em símbolos limpos na linha de badges!)
        var cut = CleanCutoffRegex.Match(readable);
        if (cut.Success && cut.Index >= 4)
        {
            var trimmedHead = readable[..cut.Index].Trim(' ', '-', '–', '—', '|', '(', '[');
            if (trimmedHead.Length >= 3)
            {
                return trimmedHead;
            }
        }

        return string.IsNullOrWhiteSpace(readable) ? "Fonte de Vídeo" : readable;
    }

    private static string FirstNonEmptyLine(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            foreach (var line in c.Split('\n', '\r'))
            {
                var trimmed = line.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed)) return trimmed;
            }
        }
        return string.Empty;
    }
}
