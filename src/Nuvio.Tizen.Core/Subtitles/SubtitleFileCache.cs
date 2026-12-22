using System.Security.Cryptography;
using System.Text;

namespace Nuvio.Tizen.Core.Subtitles;

/// <summary>
/// Portado de SubtitleFileCache.kt (NuvioTV Android):
/// cache em disco com limite de arquivos/tamanho (LRU simples) para evitar re-download de legendas externas.
/// </summary>
public sealed class SubtitleFileCache
{
    private const int MaxFiles = 40;
    private const long MaxTotalBytes = 12 * 1024 * 1024; // 12 MB
    private readonly string _cacheDir;

    public SubtitleFileCache(string? baseDirectory = null)
    {
        var root = !string.IsNullOrWhiteSpace(baseDirectory)
            ? baseDirectory!
            : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nuvio_subtitle_cache");
        _cacheDir = root;
        try
        {
            Directory.CreateDirectory(_cacheDir);
        }
        catch
        {
            // Sem permissão de escrita: opera em modo no-op sem falhar
        }
    }

    public async Task<byte[]?> TryReadAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var path = GetPathForUrl(url);
            if (!File.Exists(path)) return null;
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public async Task SaveAsync(string url, byte[] data, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || data is null || data.Length == 0 || data.Length > 4 * 1024 * 1024)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_cacheDir);
            var path = GetPathForUrl(url);
            await File.WriteAllBytesAsync(path, data, ct).ConfigureAwait(false);
            TrimCacheIfNeeded();
        }
        catch
        {
            // Ignora falhas de disco
        }
    }

    private string GetPathForUrl(string url)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(url.Trim()));
        var key = Convert.ToHexString(hashBytes)[..24].ToLowerInvariant();
        return System.IO.Path.Combine(_cacheDir, $"{key}.sub");
    }

    private void TrimCacheIfNeeded()
    {
        try
        {
            var files = new DirectoryInfo(_cacheDir)
                .GetFiles("*.sub")
                .OrderByDescending(f => f.LastAccessTimeUtc)
                .ToList();

            long total = 0;
            for (int i = 0; i < files.Count; i++)
            {
                total += files[i].Length;
                if (i >= MaxFiles || total > MaxTotalBytes)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
        }
        catch
        {
            // Ignora erro de limpeza
        }
    }
}
