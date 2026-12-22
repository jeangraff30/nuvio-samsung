using System.Text;

namespace Nuvio.Tizen.Core.Utils;

/// <summary>
/// Pure C# zero-dependency ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level M, Versions 1–10).
/// Encodes up to 213 UTF-8 bytes offline with zero network calls or external NuGet dependencies.
/// </summary>
public static class QrCodeEncoder
{
    private readonly record struct VersionSpec(
        int Version,
        int TotalDataCodewords,
        int EcPerBlock,
        int Group1Blocks,
        int Group1DataCodewords,
        int Group2Blocks,
        int Group2DataCodewords,
        int[] AlignmentCenters);

    private static readonly VersionSpec[] Versions =
    {
        new(1,   16, 10, 1, 16, 0,  0, Array.Empty<int>()),
        new(2,   28, 16, 1, 28, 0,  0, new[] { 6, 18 }),
        new(3,   44, 26, 1, 44, 0,  0, new[] { 6, 22 }),
        new(4,   64, 18, 2, 32, 0,  0, new[] { 6, 26 }),
        new(5,   86, 24, 2, 43, 0,  0, new[] { 6, 30 }),
        new(6,  108, 16, 4, 27, 0,  0, new[] { 6, 34 }),
        new(7,  124, 18, 4, 31, 0,  0, new[] { 6, 22, 38 }),
        new(8,  154, 22, 2, 38, 2, 39, new[] { 6, 24, 42 }),
        new(9,  182, 22, 3, 36, 2, 37, new[] { 6, 26, 46 }),
        new(10, 216, 26, 4, 43, 1, 44, new[] { 6, 28, 50 }),
    };

    private static readonly byte[] GfExp = new byte[512];
    private static readonly byte[] GfLog = new byte[256];

    static QrCodeEncoder()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            GfExp[i] = (byte)x;
            GfLog[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
            {
                x ^= 0x11D;
            }
        }
        for (int i = 255; i < 512; i++)
        {
            GfExp[i] = GfExp[i - 255];
        }
    }

    private static byte GfMul(byte a, byte b)
    {
        if (a == 0 || b == 0) return 0;
        return GfExp[GfLog[a] + GfLog[b]];
    }

    private static byte[] BuildGeneratorPolynomial(int degree)
    {
        var poly = new byte[] { 1 };
        for (int i = 0; i < degree; i++)
        {
            var next = new byte[poly.Length + 1];
            byte root = GfExp[i];
            for (int j = 0; j < poly.Length; j++)
            {
                byte c = poly[j];
                next[j] ^= c;
                next[j + 1] ^= GfMul(c, root);
            }
            poly = next;
        }
        return poly;
    }

    private static byte[] ComputeRsRemainder(byte[] data, int ecLen)
    {
        var gen = BuildGeneratorPolynomial(ecLen);
        var rem = new byte[ecLen];
        for (int i = 0; i < data.Length; i++)
        {
            byte factor = (byte)(data[i] ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecLen - 1);
            rem[ecLen - 1] = 0;
            if (factor != 0)
            {
                for (int j = 0; j < ecLen; j++)
                {
                    rem[j] ^= GfMul(gen[j + 1], factor);
                }
            }
        }
        return rem;
    }

    /// <summary>
    /// Encodes UTF-8 text into a boolean QR module matrix [row, col] (true = dark module).
    /// </summary>
    public static bool[,] Encode(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            throw new ArgumentException("QR payload cannot be empty.", nameof(text));
        }

        var raw = Encoding.UTF8.GetBytes(text);
        VersionSpec? chosen = null;
        foreach (var v in Versions)
        {
            int countBits = v.Version <= 9 ? 8 : 16;
            int capBits = v.TotalDataCodewords * 8;
            int neededBits = 4 + countBits + raw.Length * 8;
            if (neededBits <= capBits)
            {
                chosen = v;
                break;
            }
        }

        if (chosen is null)
        {
            throw new ArgumentException($"QR payload too long ({raw.Length} UTF-8 bytes; max 213).", nameof(text));
        }

        var spec = chosen.Value;
        int ver = spec.Version;
        int capBitsTotal = spec.TotalDataCodewords * 8;

        var bits = new List<int>(capBitsTotal);
        void AppendBits(int value, int length)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                bits.Add((value >> i) & 1);
            }
        }

        AppendBits(0b0100, 4); // Byte mode
        AppendBits(raw.Length, ver <= 9 ? 8 : 16);
        foreach (var b in raw)
        {
            AppendBits(b, 8);
        }

        int terminator = Math.Min(4, capBitsTotal - bits.Count);
        AppendBits(0, terminator);
        while (bits.Count % 8 != 0)
        {
            bits.Add(0);
        }

        var dataCodewords = new List<byte>(spec.TotalDataCodewords);
        for (int i = 0; i < bits.Count; i += 8)
        {
            int v = 0;
            for (int j = 0; j < 8; j++)
            {
                v = (v << 1) | bits[i + j];
            }
            dataCodewords.Add((byte)v);
        }

        int padIdx = 0;
        while (dataCodewords.Count < spec.TotalDataCodewords)
        {
            dataCodewords.Add((padIdx & 1) == 0 ? (byte)0xEC : (byte)0x11);
            padIdx++;
        }

        var blocksData = new List<byte[]>(spec.Group1Blocks + spec.Group2Blocks);
        var blocksEc = new List<byte[]>(spec.Group1Blocks + spec.Group2Blocks);
        int offset = 0;

        for (int b = 0; b < spec.Group1Blocks; b++)
        {
            var blk = dataCodewords.GetRange(offset, spec.Group1DataCodewords).ToArray();
            offset += spec.Group1DataCodewords;
            blocksData.Add(blk);
            blocksEc.Add(ComputeRsRemainder(blk, spec.EcPerBlock));
        }

        for (int b = 0; b < spec.Group2Blocks; b++)
        {
            var blk = dataCodewords.GetRange(offset, spec.Group2DataCodewords).ToArray();
            offset += spec.Group2DataCodewords;
            blocksData.Add(blk);
            blocksEc.Add(ComputeRsRemainder(blk, spec.EcPerBlock));
        }

        int maxDataLen = Math.Max(spec.Group1DataCodewords, spec.Group2DataCodewords);
        var finalCodewords = new List<byte>(spec.TotalDataCodewords + (blocksData.Count * spec.EcPerBlock));

        for (int i = 0; i < maxDataLen; i++)
        {
            for (int b = 0; b < blocksData.Count; b++)
            {
                if (i < blocksData[b].Length)
                {
                    finalCodewords.Add(blocksData[b][i]);
                }
            }
        }

        for (int i = 0; i < spec.EcPerBlock; i++)
        {
            for (int b = 0; b < blocksEc.Count; b++)
            {
                finalCodewords.Add(blocksEc[b][i]);
            }
        }

        var codeBits = new List<int>(finalCodewords.Count * 8);
        foreach (var cw in finalCodewords)
        {
            for (int i = 7; i >= 0; i--)
            {
                codeBits.Add((cw >> i) & 1);
            }
        }

        int size = ver * 4 + 17;
        var modules = new bool[size, size];
        var isFunc = new bool[size, size];

        void SetFunc(int r, int c, bool dark)
        {
            if (r >= 0 && r < size && c >= 0 && c < size)
            {
                modules[r, c] = dark;
                isFunc[r, c] = true;
            }
        }

        void DrawFinder(int tr, int tc)
        {
            for (int dr = -1; dr <= 7; dr++)
            {
                for (int dc = -1; dc <= 7; dc++)
                {
                    int r = tr + dr;
                    int c = tc + dc;
                    if (r < 0 || r >= size || c < 0 || c >= size) continue;
                    bool inOuter = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6 && (dr == 0 || dr == 6 || dc == 0 || dc == 6);
                    bool inInner = dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4;
                    SetFunc(r, c, inOuter || inInner);
                }
            }
        }

        DrawFinder(0, 0);
        DrawFinder(0, size - 7);
        DrawFinder(size - 7, 0);

        foreach (int cr in spec.AlignmentCenters)
        {
            foreach (int cc in spec.AlignmentCenters)
            {
                if (isFunc[cr, cc]) continue;
                for (int dr = -2; dr <= 2; dr++)
                {
                    for (int dc = -2; dc <= 2; dc++)
                    {
                        bool dark = Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1;
                        SetFunc(cr + dr, cc + dc, dark);
                    }
                }
            }
        }

        for (int i = 8; i < size - 8; i++)
        {
            if (!isFunc[6, i]) SetFunc(6, i, (i & 1) == 0);
            if (!isFunc[i, 6]) SetFunc(i, 6, (i & 1) == 0);
        }

        SetFunc(4 * ver + 9, 8, true);

        // Reserve format info cells
        for (int i = 0; i < 9; i++)
        {
            if (!isFunc[8, i]) SetFunc(8, i, false);
            if (!isFunc[i, 8]) SetFunc(i, 8, false);
        }
        for (int i = 0; i < 8; i++)
        {
            if (!isFunc[8, size - 1 - i]) SetFunc(8, size - 1 - i, false);
            if (!isFunc[size - 1 - i, 8]) SetFunc(size - 1 - i, 8, false);
        }

        // Reserve version info cells (V7+)
        if (ver >= 7)
        {
            for (int i = 0; i < 6; i++)
            {
                for (int j = 0; j < 3; j++)
                {
                    SetFunc(i, size - 11 + j, false);
                    SetFunc(size - 11 + j, i, false);
                }
            }
        }

        // Place data bits in zigzag order
        int bitIdx = 0;
        bool upward = true;
        for (int col = size - 1; col > 0; col -= 2)
        {
            if (col == 6) col--;
            for (int step = 0; step < size; step++)
            {
                int r = upward ? (size - 1 - step) : step;
                for (int dc = 0; dc >= -1; dc--)
                {
                    int c = col + dc;
                    if (!isFunc[r, c])
                    {
                        bool dark = bitIdx < codeBits.Count && codeBits[bitIdx] == 1;
                        modules[r, c] = dark;
                        bitIdx++;
                    }
                }
            }
            upward = !upward;
        }

        bool[,]? bestGrid = null;
        int bestPenalty = int.MaxValue;

        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            for (int r = 0; r < size; r++)
            {
                for (int c = 0; c < size; c++)
                {
                    if (!isFunc[r, c] && MatchesMask(mask, r, c))
                    {
                        candidate[r, c] = !candidate[r, c];
                    }
                }
            }

            ApplyFormatAndVersionBits(candidate, ver, size, mask);
            int score = ComputePenalty(candidate, size);
            if (score < bestPenalty)
            {
                bestPenalty = score;
                bestGrid = candidate;
            }
        }

        return bestGrid!;
    }

    /// <summary>
    /// Renders UTF-8 text into a crisp integer-scaled RGBA8888 square pixel buffer of targetSizePx x targetSizePx
    /// on a pure white background with deep black modules, ready for Tizen.NUI PixelBuffer.
    /// </summary>
    public static byte[] RenderRgba(string text, int targetSizePx, int quietZoneModules = 3)
    {
        var matrix = Encode(text);
        int matSize = matrix.GetLength(0);
        int totalModules = matSize + (quietZoneModules * 2);
        int modulePx = Math.Max(1, targetSizePx / totalModules);
        int qrDrawPx = matSize * modulePx;
        int pad = Math.Max(0, (targetSizePx - qrDrawPx) / 2);

        var rgba = new byte[targetSizePx * targetSizePx * 4];
        // Fill pure opaque white background
        Array.Fill(rgba, (byte)255);

        for (int r = 0; r < matSize; r++)
        {
            int y0 = pad + (r * modulePx);
            for (int c = 0; c < matSize; c++)
            {
                if (!matrix[r, c]) continue;
                int x0 = pad + (c * modulePx);
                for (int dy = 0; dy < modulePx; dy++)
                {
                    int py = y0 + dy;
                    if (py < 0 || py >= targetSizePx) continue;
                    int rowOffset = py * targetSizePx * 4;
                    for (int dx = 0; dx < modulePx; dx++)
                    {
                        int px = x0 + dx;
                        if (px < 0 || px >= targetSizePx) continue;
                        int idx = rowOffset + (px * 4);
                        rgba[idx] = 16;
                        rgba[idx + 1] = 16;
                        rgba[idx + 2] = 18;
                        rgba[idx + 3] = 255;
                    }
                }
            }
        }

        return rgba;
    }

    private static bool MatchesMask(int mask, int r, int c) => mask switch
    {
        0 => ((r + c) & 1) == 0,
        1 => (r & 1) == 0,
        2 => (c % 3) == 0,
        3 => ((r + c) % 3) == 0,
        4 => (((r / 2) + (c / 3)) & 1) == 0,
        5 => ((r * c) % 2) + ((r * c) % 3) == 0,
        6 => ((((r * c) % 2) + ((r * c) % 3)) & 1) == 0,
        _ => ((((r + c) % 2) + ((r * c) % 3)) & 1) == 0
    };

    private static int ComputeFormatBits(int mask)
    {
        // ECC Level M = 0b00
        int data5 = (0b00 << 3) | mask;
        int rem = data5 << 10;
        for (int i = 4; i >= 0; i--)
        {
            if (((rem >> (i + 10)) & 1) != 0)
            {
                rem ^= (0x537 << i);
            }
        }
        return ((data5 << 10) | rem) ^ 0x5412;
    }

    private static int ComputeVersionBits(int version)
    {
        int rem = version << 12;
        for (int i = 5; i >= 0; i--)
        {
            if (((rem >> (i + 12)) & 1) != 0)
            {
                rem ^= (0x1F25 << i);
            }
        }
        return (version << 12) | rem;
    }

    private static void ApplyFormatAndVersionBits(bool[,] grid, int ver, int size, int mask)
    {
        int fb = ComputeFormatBits(mask);
        for (int i = 0; i < 6; i++)
        {
            grid[8, i] = ((fb >> (14 - i)) & 1) == 1;
        }
        grid[8, 7] = ((fb >> 8) & 1) == 1;
        grid[8, 8] = ((fb >> 7) & 1) == 1;
        grid[7, 8] = ((fb >> 6) & 1) == 1;
        for (int i = 0; i < 6; i++)
        {
            grid[5 - i, 8] = ((fb >> (5 - i)) & 1) == 1;
        }
        for (int i = 0; i < 8; i++)
        {
            grid[8, size - 1 - i] = ((fb >> i) & 1) == 1;
        }
        for (int i = 0; i < 7; i++)
        {
            grid[size - 1 - i, 8] = ((fb >> (14 - i)) & 1) == 1;
        }

        if (ver >= 7)
        {
            int vb = ComputeVersionBits(ver);
            for (int i = 0; i < 18; i++)
            {
                bool bit = ((vb >> i) & 1) == 1;
                int r = i / 3;
                int c = size - 11 + (i % 3);
                grid[r, c] = bit;
                grid[c, r] = bit;
            }
        }
    }

    private static int ComputePenalty(bool[,] grid, int size)
    {
        int score = 0;

        for (int r = 0; r < size; r++)
        {
            bool runColor = grid[r, 0];
            int runLen = 1;
            for (int c = 1; c < size; c++)
            {
                if (grid[r, c] == runColor)
                {
                    runLen++;
                }
                else
                {
                    if (runLen >= 5) score += 3 + (runLen - 5);
                    runColor = grid[r, c];
                    runLen = 1;
                }
            }
            if (runLen >= 5) score += 3 + (runLen - 5);
        }

        for (int c = 0; c < size; c++)
        {
            bool runColor = grid[0, c];
            int runLen = 1;
            for (int r = 1; r < size; r++)
            {
                if (grid[r, c] == runColor)
                {
                    runLen++;
                }
                else
                {
                    if (runLen >= 5) score += 3 + (runLen - 5);
                    runColor = grid[r, c];
                    runLen = 1;
                }
            }
            if (runLen >= 5) score += 3 + (runLen - 5);
        }

        for (int r = 0; r < size - 1; r++)
        {
            for (int c = 0; c < size - 1; c++)
            {
                bool v = grid[r, c];
                if (v == grid[r, c + 1] && v == grid[r + 1, c] && v == grid[r + 1, c + 1])
                {
                    score += 3;
                }
            }
        }

        int dark = 0;
        for (int r = 0; r < size; r++)
        {
            for (int c = 0; c < size; c++)
            {
                if (grid[r, c]) dark++;
            }
        }

        int total = size * size;
        int k = Math.Abs((dark * 20) - (total * 10)) / total;
        score += k * 10;
        return score;
    }
}
