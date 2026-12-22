using Nuvio.Tizen.Core.Models;
using System.Text.RegularExpressions;

namespace Nuvio.Tizen.Core.Streams;

/// <summary>
/// Analyzes release names or URLs against Samsung Tizen hardware playback limitations
/// (Dolby Vision Profile 5 lack of support, DTS/TrueHD missing decoders on most 2018-2026 TVs).
/// </summary>
public static class TizenStreamCompatibility
{
    private static readonly Regex DvRegex = new(
        @"(?<![A-Za-z0-9])(DV|DoVi|Dolby[\s._-]*Vision)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DvProfile5Regex = new(
        @"(?<![A-Za-z0-9])(Profile[\s._-]*5|DV[\s._-]*P5|P5)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HdrFallbackRegex = new(
        @"(?<![A-Za-z0-9])(HDR10\+|HDR10|HDR|HLG|P8|Profile[\s._-]*8|Profile[\s._-]*7)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DtsRegex = new(
        @"(?<![A-Za-z0-9])(DTS[\s._-]*(HD|MA|X)?|DTSX)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrueHdRegex = new(
        @"(?<![A-Za-z0-9])(True[\s._-]*HD|MLP)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SafeAudioRegex = new(
        @"(?<![A-Za-z0-9])(EAC3|E-AC-3|DDP|DD\+|AC3|AAC|OPUS|FLAC|MP3)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static StreamCompatibilityReport Analyze(string? releaseNameOrUrl)
    {
        var input = releaseNameOrUrl ?? string.Empty;
        var warnings = new List<string>();

        bool hasDv = DvRegex.IsMatch(input);
        bool explicitDv5 = DvProfile5Regex.IsMatch(input);
        bool hasHdrFallback = HdrFallbackRegex.IsMatch(input);

        string videoFormat = "SDR / Padrão";
        if (explicitDv5 && !hasHdrFallback)
        {
            videoFormat = "Dolby Vision Profile 5";
            warnings.Add("ALERTA TV SAMSUNG: Dolby Vision Profile 5 sem fallback HDR10 tende a reproduzir com cores roxa/verde no Tizen.");
        }
        else if (hasDv && !hasHdrFallback)
        {
            videoFormat = "Dolby Vision (sem HDR10 explícito)";
            warnings.Add("AVISO TV SAMSUNG: Stream indica Dolby Vision sem tag HDR10/HDR de fallback; se for Profile 5, as cores ficarão roxa/verde.");
        }
        else if (hasDv && hasHdrFallback)
        {
            videoFormat = "Dolby Vision + Fallback HDR10";
        }
        else if (hasHdrFallback)
        {
            videoFormat = "HDR10 / HDR10+";
        }

        bool hasDts = DtsRegex.IsMatch(input);
        bool hasTrueHd = TrueHdRegex.IsMatch(input);
        bool hasSafeAudio = SafeAudioRegex.IsMatch(input);

        string audioFormat = "Padrão";
        if ((hasDts || hasTrueHd) && !hasSafeAudio)
        {
            audioFormat = hasTrueHd ? "TrueHD (sem fallback explícito)" : "DTS / DTS-HD (sem fallback explícito)";
            warnings.Add("ALERTA TV SAMSUNG: Samsung TVs geralmente não decodificam DTS/TrueHD em MKV HTTP. Pode ficar mudo se não houver faixa secundária EAC3/AC3/AAC.");
        }
        else if (hasSafeAudio)
        {
            audioFormat = (hasDts || hasTrueHd)
                ? "EAC3/AC3/AAC (+ faixa DTS/TrueHD)"
                : "EAC3 / AC3 / AAC";
        }

        return new StreamCompatibilityReport
        {
            IsSafe = warnings.Count == 0,
            VideoFormat = videoFormat,
            AudioFormat = audioFormat,
            Warnings = warnings
        };
    }
}
