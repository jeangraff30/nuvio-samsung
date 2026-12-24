using System.Text;

namespace Nuvio.Tizen.Core.Subtitles;

public sealed record MkvTrackInfo(
    int TrackNumber,
    int TrackType,
    string Language,
    string? LanguageBcp47,
    string? Name,
    string? CodecId,
    bool FlagDefault,
    bool FlagForced,
    string? CodecPrivate = null,
    long TrackTypeValueOffset = -1)
{
    public string BestLanguageTag =>
        !string.IsNullOrWhiteSpace(LanguageBcp47) ? LanguageBcp47! :
        !string.IsNullOrWhiteSpace(Language) ? Language :
        "eng";

    public bool IsAssOrSsa =>
        !string.IsNullOrWhiteSpace(CodecId) &&
        (CodecId.Contains("ASS", StringComparison.OrdinalIgnoreCase) ||
         CodecId.Contains("SSA", StringComparison.OrdinalIgnoreCase));
}

public sealed record MkvFontAttachment(
    string FileName,
    string MimeType,
    byte[] Data);

public sealed record MkvContainerMetadata(
    IReadOnlyList<MkvTrackInfo> AudioTracks,
    IReadOnlyList<MkvTrackInfo> SubtitleTracks,
    long SegmentDataOffset = -1,
    long TimestampScaleNs = 1_000_000,
    long AttachmentsOffset = -1,
    long TracksOffset = -1,
    long TracksTotalBytes = -1,
    bool IsTracksIncomplete = false)
{
    public bool HasAssSubtitleTrack => SubtitleTracks.Any(t => t.IsAssOrSsa);

    /// <summary>
    /// Byte offsets (relative to start of MKV file) of the 1-byte TrackType value (0x11) for
    /// each ASS/SSA subtitle track with a valid CodecPrivate header. Patching those single bytes
    /// to 0x20 (Matroska Control) in the local proxy hides ASS tracks from Samsung's mmplayer
    /// without altering any file offsets.
    /// </summary>
    public IReadOnlyList<long> GetAssTrackTypePatchOffsets()
    {
        var offsets = new List<long>();
        foreach (var t in SubtitleTracks)
        {
            if (t.IsAssOrSsa && t.TrackTypeValueOffset >= 0 && !string.IsNullOrWhiteSpace(t.CodecPrivate))
            {
                offsets.Add(t.TrackTypeValueOffset);
            }
        }
        return offsets;
    }
}

/// <summary>
/// Parser EBML/Matroska leve para ler SeekHead (0x114D9B74), Info/TimestampScale (0x1549A966),
/// Tracks (0x1654AE6B) e Attachments (0x1941A469) de um MKV/WebM.
/// </summary>
public static class MkvTrackMetadataParser
{
    private const uint IdEbml = 0x1A45DFA3;
    private const uint IdSegment = 0x18538067;
    private const uint IdSeekHead = 0x114D9B74;
    private const uint IdSeek = 0x4DBB;
    private const uint IdSeekId = 0x53AB;
    private const uint IdSeekPosition = 0x53AC;
    private const uint IdInfo = 0x1549A966;
    private const uint IdTimestampScale = 0x2AD7B1;
    private const uint IdTracks = 0x1654AE6B;
    private const uint IdTrackEntry = 0xAE;
    private const uint IdTrackNumber = 0xD7;
    private const uint IdTrackType = 0x83;
    private const uint IdFlagDefault = 0x88;
    private const uint IdFlagForced = 0x55AA;
    private const uint IdName = 0x536E;
    private const uint IdLanguage = 0x22B59C;
    private const uint IdLanguageBcp47 = 0x22B59D;
    private const uint IdCodecId = 0x86;
    private const uint IdCodecPrivate = 0x63A2;
    private const uint IdAttachments = 0x1941A469;
    private const uint IdAttachedFile = 0x61A7;
    private const uint IdFileName = 0x466E;
    private const uint IdFileMimeType = 0x4660;
    private const uint IdFileData = 0x465C;
    private const uint IdCluster = 0x1F43B675;

    private const int MaxCodecPrivateBytes = 2 * 1024 * 1024;
    private const int MaxSingleFontBytes = 8 * 1024 * 1024;
    private const int MaxTotalFontBytes = 16 * 1024 * 1024;
    private const int MaxFontAttachments = 24;

    public static MkvContainerMetadata? TryParse(byte[] data, int length)
    {
        if (data is null || length < 16) return null;
        if (data[0] != 0x1A || data[1] != 0x45 || data[2] != 0xDF || data[3] != 0xA3)
        {
            return null;
        }

        try
        {
            int pos = 0;
            int end = Math.Min(length, data.Length);

            // 1. Pular cabeçalho EBML (0x1A45DFA3)
            if (!ReadElementHeader(data, end, ref pos, out uint rootId, out long rootSize) || rootId != IdEbml)
            {
                return null;
            }
            if (rootSize < 0 || pos + rootSize > end) return null;
            pos += (int)rootSize;

            // 2. Localizar Segment (0x18538067)
            if (!ReadElementHeader(data, end, ref pos, out uint segId, out long segSize) || segId != IdSegment)
            {
                return null;
            }

            long segmentDataOffset = pos;
            long timestampScaleNs = 1_000_000;
            long attachmentsOffset = -1;
            long tracksOffset = -1;
            long tracksTotalBytes = -1;
            bool tracksParsedComplete = false;
            bool isTracksIncomplete = false;
            int segEnd = segSize < 0 ? end : (int)Math.Min((long)end, pos + segSize);
            var audio = new List<MkvTrackInfo>();
            var subs = new List<MkvTrackInfo>();

            // 3. Percorrer filhos de nível superior do Segment até o primeiro Cluster
            while (pos < segEnd)
            {
                int elemStart = pos;
                if (!ReadElementHeader(data, segEnd, ref pos, out uint id, out long size))
                {
                    break;
                }

                if (id == IdCluster)
                {
                    break;
                }

                if (id == IdSeekHead)
                {
                    int seekEnd = size < 0 ? segEnd : (int)Math.Min((long)segEnd, pos + size);
                    long foundAttachRel = ParseSeekHeadForElement(data, pos, seekEnd, IdAttachments);
                    if (foundAttachRel >= 0 && attachmentsOffset < 0)
                    {
                        attachmentsOffset = segmentDataOffset + foundAttachRel;
                    }
                    long foundTracksRel = ParseSeekHeadForElement(data, pos, seekEnd, IdTracks);
                    if (foundTracksRel >= 0 && tracksOffset < 0)
                    {
                        tracksOffset = segmentDataOffset + foundTracksRel;
                    }
                }
                else if (id == IdInfo)
                {
                    int infoEnd = size < 0 ? segEnd : (int)Math.Min((long)segEnd, pos + size);
                    long parsedScale = ParseTimestampScale(data, pos, infoEnd);
                    if (parsedScale > 0)
                    {
                        timestampScaleNs = parsedScale;
                    }
                }
                else if (id == IdTracks)
                {
                    tracksOffset = elemStart;
                    tracksTotalBytes = size > 0 ? (pos - elemStart) + size : -1;
                    bool truncated = size > 0 && (pos + size) > segEnd;
                    int tracksEnd = size < 0 ? segEnd : (int)Math.Min((long)segEnd, pos + size);
                    ParseTracksElement(data, pos, tracksEnd, baseFileOffset: 0, audio, subs);
                    if (truncated)
                    {
                        isTracksIncomplete = true;
                    }
                    else
                    {
                        tracksParsedComplete = true;
                    }
                }
                else if (id == IdAttachments)
                {
                    attachmentsOffset = elemStart;
                }

                if (size < 0 || pos + size > segEnd || pos <= elemStart)
                {
                    break;
                }
                pos += (int)size;
            }

            if (!tracksParsedComplete && tracksOffset >= 0)
            {
                isTracksIncomplete = true;
            }

            if (audio.Count == 0 && subs.Count == 0 && !isTracksIncomplete)
            {
                return null;
            }

            return new MkvContainerMetadata(
                AudioTracks: audio,
                SubtitleTracks: subs,
                SegmentDataOffset: segmentDataOffset,
                TimestampScaleNs: timestampScaleNs,
                AttachmentsOffset: attachmentsOffset,
                TracksOffset: tracksOffset,
                TracksTotalBytes: tracksTotalBytes,
                IsTracksIncomplete: isTracksIncomplete);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Lê o cabeçalho EBML de um elemento Tracks (0x1654AE6B) no início de <paramref name="data"/>
    /// para descobrir o tamanho completo quando Tracks excede o buffer inicial de 256 KB.
    /// </summary>
    public static bool TryReadTracksElementSize(byte[] data, int length, out int headerBytes, out long payloadSize)
    {
        headerBytes = 0;
        payloadSize = 0;
        if (data is null || length < 5) return false;
        int pos = 0;
        int end = Math.Min(length, data.Length);
        if (!ReadElementHeader(data, end, ref pos, out uint id, out long size) || id != IdTracks || size <= 0)
        {
            return false;
        }
        headerBytes = pos;
        payloadSize = size;
        return true;
    }

    /// <summary>
    /// Faz o parse completo de um elemento Tracks (0x1654AE6B) baixado via HTTP Range a partir de
    /// <paramref name="tracksFileOffset"/>, preservando offsets absolutos no arquivo para patching 0x11->0x20.
    /// </summary>
    public static MkvContainerMetadata? TryParseCompleteTracksElement(
        byte[] tracksElementData,
        int length,
        long tracksFileOffset,
        MkvContainerMetadata baseMeta)
    {
        if (tracksElementData is null || length < 6 || tracksFileOffset < 0) return null;
        try
        {
            int pos = 0;
            int end = Math.Min(length, tracksElementData.Length);
            if (!ReadElementHeader(tracksElementData, end, ref pos, out uint id, out long size) || id != IdTracks)
            {
                return null;
            }
            int tracksEnd = size < 0 ? end : (int)Math.Min((long)end, pos + size);
            bool truncated = size > 0 && (pos + size) > end;
            var audio = new List<MkvTrackInfo>();
            var subs = new List<MkvTrackInfo>();
            ParseTracksElement(tracksElementData, pos, tracksEnd, tracksFileOffset, audio, subs);
            if (audio.Count == 0 && subs.Count == 0)
            {
                return null;
            }
            return baseMeta with
            {
                AudioTracks = audio,
                SubtitleTracks = subs,
                TracksOffset = tracksFileOffset,
                TracksTotalBytes = size > 0 ? pos + size : tracksEnd,
                IsTracksIncomplete = truncated
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Lê o cabeçalho EBML de um elemento Attachments (0x1941A469) no início de <paramref name="data"/>
    /// para descobrir o tamanho total do bloco antes de baixar todas as fontes embutidas.
    /// </summary>
    public static bool TryReadAttachmentsElementSize(byte[] data, int length, out int headerBytes, out long payloadSize)
    {
        headerBytes = 0;
        payloadSize = 0;
        if (data is null || length < 5) return false;
        int pos = 0;
        int end = Math.Min(length, data.Length);
        if (!ReadElementHeader(data, end, ref pos, out uint id, out long size) || id != IdAttachments || size <= 0)
        {
            return false;
        }
        headerBytes = pos;
        payloadSize = size;
        return true;
    }

    /// <summary>
    /// Extrai fontes embutidas (.ttf / .otf / .ttc) de um bloco EBML Attachments (0x1941A469).
    /// Aceita tanto o elemento completo começando em 0x1941A469 quanto apenas o payload interno.
    /// </summary>
    public static List<MkvFontAttachment> ParseFontAttachments(byte[] data, int length)
    {
        var fonts = new List<MkvFontAttachment>();
        if (data is null || length < 8) return fonts;

        try
        {
            int pos = 0;
            int end = Math.Min(length, data.Length);

            // Se começar com o elemento Attachments (0x1941A469), avança para o payload interno
            int probePos = 0;
            if (ReadElementHeader(data, end, ref probePos, out uint rootId, out long rootSize) && rootId == IdAttachments)
            {
                pos = probePos;
                if (rootSize > 0)
                {
                    end = (int)Math.Min((long)end, pos + rootSize);
                }
            }

            int totalFontBytes = 0;
            while (pos < end && fonts.Count < MaxFontAttachments && totalFontBytes < MaxTotalFontBytes)
            {
                int elemStart = pos;
                if (!ReadElementHeader(data, end, ref pos, out uint id, out long size))
                {
                    break;
                }

                int elemEnd = size < 0 ? end : (int)Math.Min((long)end, pos + size);
                if (id == IdAttachedFile)
                {
                    var font = ParseAttachedFile(data, pos, elemEnd);
                    if (font is not null && totalFontBytes + font.Data.Length <= MaxTotalFontBytes)
                    {
                        fonts.Add(font);
                        totalFontBytes += font.Data.Length;
                    }
                }

                if (elemEnd <= elemStart) break;
                pos = elemEnd;
            }
        }
        catch
        {
            // Retorna o que conseguiu extrair com segurança
        }

        return fonts;
    }

    private static MkvFontAttachment? ParseAttachedFile(byte[] data, int start, int end)
    {
        string? fileName = null;
        string? mimeType = null;
        int fileDataPos = -1;
        int fileDataLen = 0;

        int pos = start;
        while (pos < end)
        {
            int elemStart = pos;
            if (!ReadElementHeader(data, end, ref pos, out uint id, out long size))
            {
                break;
            }
            if (size < 0 || pos + size > end)
            {
                break;
            }

            int payloadLen = (int)size;
            switch (id)
            {
                case IdFileName:
                    fileName = ReadString(data, pos, payloadLen, Encoding.UTF8);
                    break;
                case IdFileMimeType:
                    mimeType = ReadString(data, pos, payloadLen, Encoding.ASCII);
                    break;
                case IdFileData:
                    if (payloadLen > 0 && payloadLen <= MaxSingleFontBytes)
                    {
                        fileDataPos = pos;
                        fileDataLen = payloadLen;
                    }
                    break;
            }

            pos += payloadLen;
            if (pos <= elemStart) break;
        }

        if (fileDataPos < 0 || fileDataLen <= 0) return null;

        string cleanName = string.IsNullOrWhiteSpace(fileName) ? "embedded.ttf" : fileName.Trim();
        string cleanMime = string.IsNullOrWhiteSpace(mimeType) ? string.Empty : mimeType.Trim();
        if (!IsFontAttachment(cleanName, cleanMime))
        {
            return null;
        }

        var fontBytes = new byte[fileDataLen];
        Buffer.BlockCopy(data, fileDataPos, fontBytes, 0, fileDataLen);
        return new MkvFontAttachment(cleanName, cleanMime, fontBytes);
    }

    private static bool IsFontAttachment(string fileName, string mimeType)
    {
        if (fileName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (mimeType.Contains("font", StringComparison.OrdinalIgnoreCase) ||
            mimeType.Contains("truetype", StringComparison.OrdinalIgnoreCase) ||
            mimeType.Contains("opentype", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static long ParseSeekHeadForElement(byte[] data, int start, int end, uint targetId)
    {
        int pos = start;
        while (pos < end)
        {
            int elemStart = pos;
            if (!ReadElementHeader(data, end, ref pos, out uint id, out long size))
            {
                break;
            }
            int elemEnd = size < 0 ? end : (int)Math.Min((long)end, pos + size);
            if (id == IdSeek)
            {
                uint seekId = 0;
                long seekPos = -1;
                int sPos = pos;
                while (sPos < elemEnd)
                {
                    int sStart = sPos;
                    if (!ReadElementHeader(data, elemEnd, ref sPos, out uint childId, out long childSize) ||
                        childSize < 0 || sPos + childSize > elemEnd)
                    {
                        break;
                    }
                    int len = (int)childSize;
                    if (childId == IdSeekId && len is >= 1 and <= 4)
                    {
                        seekId = (uint)ReadUInt(data, sPos, len);
                    }
                    else if (childId == IdSeekPosition && len is >= 1 and <= 8)
                    {
                        seekPos = (long)ReadUInt(data, sPos, len);
                    }
                    sPos += len;
                    if (sPos <= sStart) break;
                }

                if (seekId == targetId && seekPos >= 0)
                {
                    return seekPos;
                }
            }

            if (elemEnd <= elemStart) break;
            pos = elemEnd;
        }
        return -1;
    }

    private static long ParseTimestampScale(byte[] data, int start, int end)
    {
        int pos = start;
        while (pos < end)
        {
            int elemStart = pos;
            if (!ReadElementHeader(data, end, ref pos, out uint id, out long size) ||
                size < 0 || pos + size > end)
            {
                break;
            }
            if (id == IdTimestampScale && size is >= 1 and <= 8)
            {
                return (long)ReadUInt(data, pos, (int)size);
            }
            pos += (int)size;
            if (pos <= elemStart) break;
        }
        return -1;
    }

    private static void ParseTracksElement(
        byte[] data,
        int start,
        int end,
        long baseFileOffset,
        List<MkvTrackInfo> audio,
        List<MkvTrackInfo> subs)
    {
        int pos = start;
        while (pos < end)
        {
            int elemStart = pos;
            if (!ReadElementHeader(data, end, ref pos, out uint id, out long size))
            {
                break;
            }

            int elemEnd = size < 0 ? end : (int)Math.Min((long)end, pos + size);
            if (id == IdTrackEntry)
            {
                var track = ParseTrackEntry(data, pos, elemEnd, baseFileOffset);
                if (track is not null)
                {
                    if (track.TrackType == 2) audio.Add(track);
                    else if (track.TrackType == 17) subs.Add(track);
                }
            }

            if (elemEnd <= elemStart) break;
            pos = elemEnd;
        }
    }

    private static MkvTrackInfo? ParseTrackEntry(byte[] data, int start, int end, long baseFileOffset)
    {
        int trackNumber = 0;
        int trackType = 0;
        long trackTypeValueOffset = -1;
        bool flagDefault = true;
        bool flagForced = false;
        string language = "eng"; // Padrão da especificação Matroska quando ausente
        string? languageBcp47 = null;
        string? name = null;
        string? codecId = null;
        int codecPrivatePos = -1;
        int codecPrivateLen = 0;

        int pos = start;
        while (pos < end)
        {
            int elemStart = pos;
            if (!ReadElementHeader(data, end, ref pos, out uint id, out long size))
            {
                break;
            }
            if (size < 0 || pos + size > end)
            {
                break;
            }

            int payloadLen = (int)size;
            switch (id)
            {
                case IdTrackNumber:
                    trackNumber = (int)ReadUInt(data, pos, payloadLen);
                    break;
                case IdTrackType:
                    trackType = (int)ReadUInt(data, pos, payloadLen);
                    trackTypeValueOffset = payloadLen == 1 ? baseFileOffset + pos : -1;
                    break;
                case IdFlagDefault:
                    flagDefault = ReadUInt(data, pos, payloadLen) != 0;
                    break;
                case IdFlagForced:
                    flagForced = ReadUInt(data, pos, payloadLen) != 0;
                    break;
                case IdLanguage:
                    language = ReadString(data, pos, payloadLen, Encoding.ASCII);
                    break;
                case IdLanguageBcp47:
                    languageBcp47 = ReadString(data, pos, payloadLen, Encoding.UTF8);
                    break;
                case IdName:
                    name = ReadString(data, pos, payloadLen, Encoding.UTF8);
                    break;
                case IdCodecId:
                    codecId = ReadString(data, pos, payloadLen, Encoding.ASCII);
                    break;
                case IdCodecPrivate:
                    if (payloadLen > 0 && payloadLen <= MaxCodecPrivateBytes)
                    {
                        codecPrivatePos = pos;
                        codecPrivateLen = payloadLen;
                    }
                    break;
            }

            pos += payloadLen;
            if (pos <= elemStart) break;
        }

        if (trackType is not (2 or 17))
        {
            return null;
        }

        string? cleanCodecId = string.IsNullOrWhiteSpace(codecId) ? null : codecId.Trim();
        string? codecPrivateText = null;
        if (trackType == 17 &&
            codecPrivatePos >= 0 &&
            codecPrivateLen > 0 &&
            cleanCodecId is not null &&
            (cleanCodecId.Contains("ASS", StringComparison.OrdinalIgnoreCase) ||
             cleanCodecId.Contains("SSA", StringComparison.OrdinalIgnoreCase)))
        {
            codecPrivateText = ReadString(data, codecPrivatePos, codecPrivateLen, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(codecPrivateText))
            {
                codecPrivateText = null;
            }
        }

        return new MkvTrackInfo(
            TrackNumber: trackNumber,
            TrackType: trackType,
            Language: string.IsNullOrWhiteSpace(language) ? "eng" : language.Trim(),
            LanguageBcp47: string.IsNullOrWhiteSpace(languageBcp47) ? null : languageBcp47.Trim(),
            Name: string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            CodecId: cleanCodecId,
            FlagDefault: flagDefault,
            FlagForced: flagForced,
            CodecPrivate: codecPrivateText,
            TrackTypeValueOffset: trackTypeValueOffset);
    }

    internal static bool ReadElementHeader(byte[] data, int end, ref int pos, out uint id, out long size)
    {
        id = 0;
        size = 0;
        if (pos >= end) return false;

        // Element ID (1..4 bytes, preserva bit marcador)
        byte firstId = data[pos];
        if (firstId == 0) return false;
        int idLen = LeadingZeroCountByte(firstId) + 1;
        if (idLen > 4 || pos + idLen > end) return false;

        uint rawId = 0;
        for (int i = 0; i < idLen; i++)
        {
            rawId = (rawId << 8) | data[pos + i];
        }
        pos += idLen;
        id = rawId;

        if (pos >= end) return false;

        // Data Size (1..8 bytes, remove bit marcador)
        byte firstSize = data[pos];
        if (firstSize == 0) return false;
        int sizeLen = LeadingZeroCountByte(firstSize) + 1;
        if (sizeLen > 8 || pos + sizeLen > end) return false;

        byte mask = (byte)(0xFF >> sizeLen);
        long rawSize = firstSize & mask;
        bool allOnes = (firstSize & mask) == mask;

        for (int i = 1; i < sizeLen; i++)
        {
            byte b = data[pos + i];
            rawSize = (rawSize << 8) | b;
            if (b != 0xFF) allOnes = false;
        }
        pos += sizeLen;

        size = allOnes ? -1 : rawSize;
        return true;
    }

    internal static bool ReadVintValue(byte[] data, int end, ref int pos, out long value)
    {
        value = 0;
        if (pos >= end) return false;
        byte first = data[pos];
        if (first == 0) return false;
        int len = LeadingZeroCountByte(first) + 1;
        if (len > 8 || pos + len > end) return false;

        byte mask = (byte)(0xFF >> len);
        long raw = first & mask;
        for (int i = 1; i < len; i++)
        {
            raw = (raw << 8) | data[pos + i];
        }
        pos += len;
        value = raw;
        return true;
    }

    internal static int LeadingZeroCountByte(byte value)
    {
        int count = 0;
        byte mask = 0x80;
        while (mask != 0 && (value & mask) == 0)
        {
            count++;
            mask >>= 1;
        }
        return count;
    }

    internal static ulong ReadUInt(byte[] data, int pos, int len)
    {
        ulong result = 0;
        int clamped = Math.Min(len, 8);
        for (int i = 0; i < clamped; i++)
        {
            result = (result << 8) | data[pos + i];
        }
        return result;
    }

    internal static string ReadString(byte[] data, int pos, int len, Encoding enc)
    {
        if (len <= 0) return string.Empty;
        while (len > 0 && data[pos + len - 1] == 0)
        {
            len--;
        }
        if (len <= 0) return string.Empty;
        return enc.GetString(data, pos, len);
    }
}
