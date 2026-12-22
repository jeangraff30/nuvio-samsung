using System.Buffers.Binary;

namespace Nuvio.Tizen.Core.Subtitles;

public sealed record OpenSubtitlesHashResult(string Hash, long FileSize);

/// <summary>
/// Portado de OpenSubtitlesHasher.kt (NuvioTV Android):
/// calcula o hash oficial OpenSubtitles (tamanho + soma little-endian dos primeiros 64 KB + últimos 64 KB).
/// Reutiliza o buffer inicial de 64 KB já lido no probe de cabeçalho MKV para economizar 1 requisição HTTP.
/// </summary>
public static class OpenSubtitlesHasher
{
    private const int ChunkSize = 65536;

    public static async Task<OpenSubtitlesHashResult?> ComputeAsync(
        HttpClient httpClient,
        string url,
        long fileSize,
        IReadOnlyDictionary<string, string>? headers = null,
        byte[]? headChunk64Kb = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || fileSize < ChunkSize * 2)
        {
            return null;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        try
        {
            ulong hash = (ulong)fileSize;

            if (headChunk64Kb is not null && headChunk64Kb.Length >= ChunkSize)
            {
                hash += SumChunkLittleEndian(headChunk64Kb, ChunkSize);
            }
            else
            {
                var head = await DownloadRangeAsync(httpClient, uri, 0, ChunkSize, headers, ct).ConfigureAwait(false);
                if (head is null || head.Length < ChunkSize) return null;
                hash += SumChunkLittleEndian(head, ChunkSize);
            }

            var tail = await DownloadRangeAsync(httpClient, uri, fileSize - ChunkSize, ChunkSize, headers, ct).ConfigureAwait(false);
            if (tail is null || tail.Length < ChunkSize) return null;
            hash += SumChunkLittleEndian(tail, ChunkSize);

            return new OpenSubtitlesHashResult(hash.ToString("x16"), fileSize);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<byte[]?> DownloadRangeAsync(
        HttpClient httpClient,
        Uri uri,
        long offset,
        int length,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("Range", $"bytes={offset}-{offset + length - 1}");
        if (headers is not null)
        {
            foreach (var kv in headers)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) &&
                    !kv.Key.Equals("Range", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kv.Value))
                {
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }
        }

        using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode && (int)resp.StatusCode != 206)
        {
            return null;
        }

        var buf = new byte[length];
        int totalRead = 0;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        while (totalRead < length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(totalRead, length - totalRead), ct).ConfigureAwait(false);
            if (n <= 0) break;
            totalRead += n;
        }

        return totalRead == length ? buf : null;
    }

    private static ulong SumChunkLittleEndian(byte[] buffer, int length)
    {
        ulong sum = 0;
        int limit = length - (length % 8);
        for (int i = 0; i < limit; i += 8)
        {
            sum += BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(i, 8));
        }
        return sum;
    }
}
