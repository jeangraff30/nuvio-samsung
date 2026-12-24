using System.Text;

namespace Nuvio.Tizen.Core.Subtitles;

public readonly record struct MkvAssBlock(
    int TrackNumber,
    long StartMs,
    long DurationMs,
    string RawChunk);

/// <summary>
/// Demuxer passivo e ultra-leve de blocos S_TEXT/ASS (e S_TEXT/SSA) a partir do fluxo bruto
/// que passa pelo LocalStreamProxy. Pula blocos de vídeo/áudio em O(1) sem cópia de memória
/// e captura apenas BlockGroup (0xA0) / SimpleBlock (0xA3) das faixas ASS do MKV.
/// </summary>
public sealed class MkvLiveAssDemuxer
{
    private const uint IdCluster = 0x1F43B675;
    private const uint IdTimestamp = 0xE7;
    private const uint IdBlockGroup = 0xA0;
    private const uint IdBlock = 0xA1;
    private const uint IdBlockDuration = 0x9B;
    private const uint IdSimpleBlock = 0xA3;
    private const byte EbmlVoidId = 0xEC;

    private const int MaxCarryBytes = 262_144;
    private const int MaxAssElementBytes = 1_048_576;

    private enum ParseState
    {
        SeekingCluster,
        InCluster
    }

    private readonly object _sync = new();
    private readonly HashSet<int> _assTracks;
    private readonly double _ticksToMs;
    private readonly Action<MkvAssBlock> _onBlock;
    private readonly bool _maskAssBlocksForPlayer;
    private long _maskedBlockCount;

    private ParseState _state = ParseState.SeekingCluster;
    private long _expectedByteOffset = -1;
    private long _skipRemaining;
    private long _clusterTimeMs;
    private long _clusterEndByteOffset = long.MaxValue;
    private byte[] _carry = Array.Empty<byte>();
    private int _carryLen;

    public long MaskedBlockCount => Interlocked.Read(ref _maskedBlockCount);

    public MkvLiveAssDemuxer(
        IEnumerable<int> assTrackNumbers,
        long timestampScaleNs,
        Action<MkvAssBlock> onBlock,
        bool maskAssBlocksForPlayer = false)
    {
        _assTracks = new HashSet<int>(assTrackNumbers);
        _ticksToMs = (timestampScaleNs > 0 ? timestampScaleNs : 1_000_000L) / 1_000_000.0;
        _onBlock = onBlock;
        _maskAssBlocksForPlayer = maskAssBlocksForPlayer;
    }

    public void Feed(long streamByteOffset, byte[] buffer, int offset, int count)
    {
        if (count <= 0 || _assTracks.Count == 0) return;

        lock (_sync)
        {
            // Se houve salto (HTTP Range / seek / nova conexão), reinicia sincronização no próximo Cluster
            if (_expectedByteOffset >= 0 && streamByteOffset != _expectedByteOffset)
            {
                ResetState();
            }

            long chunkStartOffset = streamByteOffset;
            _expectedByteOffset = streamByteOffset + count;

            // Caminho rápido O(1): pulando payload gigante de vídeo/áudio sem tocar nos bytes
            if (_skipRemaining > 0 && _carryLen == 0)
            {
                if (_skipRemaining >= count)
                {
                    _skipRemaining -= count;
                    return;
                }

                int skipNow = (int)_skipRemaining;
                offset += skipNow;
                count -= skipNow;
                chunkStartOffset += skipNow;
                _skipRemaining = 0;
            }

            byte[] workBuf;
            int workPos;
            int workEnd;
            long baseOffset;

            if (_carryLen > 0)
            {
                int combined = _carryLen + count;
                if (combined > MaxCarryBytes + count)
                {
                    // Segurança contra crescimento anômalo
                    ResetState();
                    workBuf = buffer;
                    workPos = offset;
                    workEnd = offset + count;
                    baseOffset = chunkStartOffset - offset;
                }
                else
                {
                    if (_carry.Length < combined)
                    {
                        Array.Resize(ref _carry, Math.Max(combined, _carry.Length * 2));
                    }
                    Buffer.BlockCopy(buffer, offset, _carry, _carryLen, count);
                    workBuf = _carry;
                    workPos = 0;
                    workEnd = combined;
                    baseOffset = chunkStartOffset - _carryLen;
                    _carryLen = 0;
                }
            }
            else
            {
                workBuf = buffer;
                workPos = offset;
                workEnd = offset + count;
                baseOffset = chunkStartOffset - offset;
            }

            int origOffset = offset;
            int origCount = count;
            long origChunkStart = chunkStartOffset;

            ProcessBuffer(workBuf, ref workPos, workEnd, baseOffset, buffer, origOffset, origCount, origChunkStart);

            int leftover = workEnd - workPos;
            if (leftover > 0)
            {
                if (leftover > MaxCarryBytes)
                {
                    // Elemento muito grande ou dessincronizado: descarta sobra e volta a buscar Cluster
                    ResetState();
                }
                else
                {
                    if (_carry.Length < leftover)
                    {
                        _carry = new byte[Math.Max(leftover, 4096)];
                    }
                    Buffer.BlockCopy(workBuf, workPos, _carry, 0, leftover);
                    _carryLen = leftover;
                }
            }
        }
    }

    private void ResetState()
    {
        _state = ParseState.SeekingCluster;
        _skipRemaining = 0;
        _clusterTimeMs = 0;
        _clusterEndByteOffset = long.MaxValue;
        _carryLen = 0;
    }

    private void ProcessBuffer(
        byte[] data,
        ref int pos,
        int end,
        long baseOffset,
        byte[] callerBuf,
        int callerOffset,
        int callerCount,
        long callerFileStart)
    {
        void TryMaskElementInCallerBuffer(int elemStartInData)
        {
            if (!_maskAssBlocksForPlayer) return;
            long elemFileOffset = baseOffset + elemStartInData;
            if (elemFileOffset >= callerFileStart && elemFileOffset < callerFileStart + callerCount)
            {
                int idx = callerOffset + (int)(elemFileOffset - callerFileStart);
                byte idByte = callerBuf[idx];
                if (idByte == 0xA0 || idByte == 0xA3)
                {
                    // Substitui 1 único byte (BlockGroup 0xA0 ou SimpleBlock 0xA3 -> EBML Void 0xEC):
                    // preserva 100% do tamanho VINT, offsets de Cluster/Cues e faixas de vídeo/áudio,
                    // impedindo o mmplayer/media-server da Samsung de travar com 200+ blocos ASS/s de karaokê!
                    callerBuf[idx] = EbmlVoidId;
                    Interlocked.Increment(ref _maskedBlockCount);
                }
            }
        }
        while (pos < end)
        {
            if (_skipRemaining > 0)
            {
                long avail = end - pos;
                if (_skipRemaining >= avail)
                {
                    _skipRemaining -= avail;
                    pos = end;
                    return;
                }
                pos += (int)_skipRemaining;
                _skipRemaining = 0;
                continue;
            }

            if (_state == ParseState.SeekingCluster)
            {
                int found = FindClusterSync(data, pos, end);
                if (found < 0)
                {
                    // Mantém até 3 bytes finais caso 0x1F 0x43 0xB6 0x75 esteja partido entre dois chunks
                    pos = Math.Max(pos, end - 3);
                    return;
                }

                pos = found;
                int probe = pos;
                if (!MkvTrackMetadataParser.ReadElementHeader(data, end, ref probe, out uint id, out long size))
                {
                    // Cabeçalho do Cluster partido no fim do chunk
                    return;
                }

                if (id != IdCluster)
                {
                    pos++;
                    continue;
                }

                pos = probe;
                _state = ParseState.InCluster;
                _clusterTimeMs = 0;
                _clusterEndByteOffset = size > 0 ? (baseOffset + pos + size) : long.MaxValue;
                continue;
            }

            // ParseState.InCluster
            long currentFilePos = baseOffset + pos;
            if (currentFilePos >= _clusterEndByteOffset)
            {
                _state = ParseState.SeekingCluster;
                continue;
            }

            // Precisa de pelo menos 12 bytes para ler qualquer ID(1..4) + Size(1..8) sem ambiguidade
            if (end - pos < 12)
            {
                int peekPos = pos;
                if (!MkvTrackMetadataParser.ReadElementHeader(data, end, ref peekPos, out _, out _))
                {
                    return; // Aguarda próximo chunk
                }
            }

            int elemStart = pos;
            if (!MkvTrackMetadataParser.ReadElementHeader(data, end, ref pos, out uint elemId, out long elemSize))
            {
                _state = ParseState.SeekingCluster;
                pos = elemStart + 1;
                continue;
            }

            if (elemId == IdCluster)
            {
                _clusterTimeMs = 0;
                _clusterEndByteOffset = elemSize > 0 ? (baseOffset + pos + elemSize) : long.MaxValue;
                continue;
            }

            if (elemSize < 0)
            {
                // Elemento de tamanho desconhecido inesperado dentro do Cluster
                _state = ParseState.SeekingCluster;
                continue;
            }

            if (elemId == IdTimestamp)
            {
                if (elemSize > 8)
                {
                    SkipElement(elemSize, ref pos, end);
                    continue;
                }
                if (pos + elemSize > end)
                {
                    pos = elemStart;
                    return;
                }
                ulong rawTs = MkvTrackMetadataParser.ReadUInt(data, pos, (int)elemSize);
                _clusterTimeMs = (long)Math.Round(rawTs * _ticksToMs);
                pos += (int)elemSize;
                continue;
            }

            if (elemId == IdBlockGroup)
            {
                if (elemSize == 0 || elemSize > MaxAssElementBytes)
                {
                    // BlockGroup grande (>48KB) é vídeo/áudio — pula em O(1)
                    SkipElement(elemSize, ref pos, end);
                    continue;
                }
                if (pos + elemSize > end)
                {
                    pos = elemStart;
                    return; // Aguarda completar o BlockGroup no próximo chunk
                }
                if (ParseBlockGroup(data, pos, pos + (int)elemSize))
                {
                    TryMaskElementInCallerBuffer(elemStart);
                }
                pos += (int)elemSize;
                continue;
            }

            if (elemId == IdSimpleBlock)
            {
                // Espia o trackNumber (VINT) no início do SimpleBlock para pular vídeo/áudio imediatamente
                if (elemSize < 5)
                {
                    SkipElement(elemSize, ref pos, end);
                    continue;
                }
                if (end - pos < 4)
                {
                    pos = elemStart;
                    return;
                }
                int trackPos = pos;
                if (!MkvTrackMetadataParser.ReadVintValue(data, end, ref trackPos, out long trackNum))
                {
                    pos = elemStart;
                    return;
                }
                if (!_assTracks.Contains((int)trackNum) || elemSize > MaxAssElementBytes)
                {
                    SkipElement(elemSize, ref pos, end);
                    continue;
                }
                if (pos + elemSize > end)
                {
                    pos = elemStart;
                    return;
                }
                if (ParseBlockPayload(data, pos, pos + (int)elemSize, durationMs: 4000))
                {
                    TryMaskElementInCallerBuffer(elemStart);
                }
                pos += (int)elemSize;
                continue;
            }

            // Qualquer outro elemento do Cluster (Position, PrevSize, Void, etc.) -> pula em O(1)
            SkipElement(elemSize, ref pos, end);
        }
    }

    private void SkipElement(long size, ref int pos, int end)
    {
        long avail = end - pos;
        if (size <= avail)
        {
            pos += (int)size;
        }
        else
        {
            _skipRemaining = size - avail;
            pos = end;
        }
    }

    private bool ParseBlockGroup(byte[] data, int start, int end)
    {
        int blockPos = -1;
        int blockLen = 0;
        long durationMs = 4000;

        int pos = start;
        while (pos < end)
        {
            int elemStart = pos;
            if (!MkvTrackMetadataParser.ReadElementHeader(data, end, ref pos, out uint id, out long size) ||
                size < 0 || pos + size > end)
            {
                break;
            }

            int payloadLen = (int)size;
            if (id == IdBlock)
            {
                blockPos = pos;
                blockLen = payloadLen;
            }
            else if (id == IdBlockDuration && payloadLen is >= 1 and <= 8)
            {
                ulong rawDur = MkvTrackMetadataParser.ReadUInt(data, pos, payloadLen);
                long computed = (long)Math.Round(rawDur * _ticksToMs);
                if (computed > 0)
                {
                    durationMs = computed;
                }
            }

            pos += payloadLen;
            if (pos <= elemStart) break;
        }

        if (blockPos >= 0 && blockLen >= 5)
        {
            return ParseBlockPayload(data, blockPos, blockPos + blockLen, durationMs);
        }
        return false;
    }

    private bool ParseBlockPayload(byte[] data, int start, int end, long durationMs)
    {
        int pos = start;
        if (!MkvTrackMetadataParser.ReadVintValue(data, end, ref pos, out long trackNum))
        {
            return false;
        }

        int trackNumber = (int)trackNum;
        if (!_assTracks.Contains(trackNumber))
        {
            return false;
        }

        // 2 bytes signed big-endian relative timestamp + 1 byte flags
        if (pos + 3 >= end) return true;
        short relTicks = (short)((data[pos] << 8) | data[pos + 1]);
        byte flags = data[pos + 2];
        pos += 3;

        // Lacing (bits 1-2): raríssimo em S_TEXT/ASS; se presente, ignora com segurança
        int lacing = (flags >> 1) & 0x03;
        if (lacing != 0) return true;

        int textLen = end - pos;
        if (textLen <= 0) return true;

        string rawChunk = MkvTrackMetadataParser.ReadString(data, pos, textLen, Encoding.UTF8);
        if (!string.IsNullOrWhiteSpace(rawChunk))
        {
            long startMs = Math.Max(0, _clusterTimeMs + (long)Math.Round(relTicks * _ticksToMs));
            _onBlock(new MkvAssBlock(trackNumber, startMs, durationMs > 0 ? durationMs : 4000, rawChunk));
        }
        return true;
    }

    private static int FindClusterSync(byte[] data, int start, int end)
    {
        var span = data.AsSpan(start, end - start);
        int rel = 0;
        while (rel <= span.Length - 4)
        {
            int idx = span[rel..].IndexOf((byte)0x1F);
            if (idx < 0) return -1;
            int abs = rel + idx;
            if (abs + 3 >= span.Length) return -1;
            if (span[abs + 1] == 0x43 && span[abs + 2] == 0xB6 && span[abs + 3] == 0x75)
            {
                return start + abs;
            }
            rel = abs + 1;
        }
        return -1;
    }
}
