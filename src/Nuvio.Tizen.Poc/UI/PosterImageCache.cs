using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Diagnostics;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Path = System.IO.Path;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Disk-cached async image loader for DALi ImageView with priority-separated concurrency throttling,
/// RAM-indexed cache lookups (zero UI-thread disk I/O), IPv4-first sockets + automatic wsrv.nl fallback
/// for unreachable TMDB endpoints, valid format extensions, and safe TMDB downsizing.
/// </summary>
public sealed class PosterImageCache : IDisposable
{
    private sealed class BoxedUrl
    {
        public volatile string Value = string.Empty;
    }

    private sealed record ImageSlotRect(float X, float Y, float Width, float Height);

    private static readonly Regex TmdbSizeRegex = new(
        @"(https?://image\.tmdb\.org/t/p/)(original|w\d+)(/)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _visibleSemaphore = new(8, 8);
    private readonly SemaphoreSlim _preloadSemaphore = new(4, 4);
    private readonly ConcurrentDictionary<string, Task<string?>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _knownCachedFiles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Width, int Height)> _dimensionCache = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<ImageView, BoxedUrl> _expectedUrlByView = new();
    private readonly ConditionalWeakTable<ImageView, ImageSlotRect> _slotRectByView = new();

    private int _writesSinceTrim;
    private int _trimRunning;
    private int _tmdbConsecutiveFailures;
    private long _tmdbProxyUntilTicks;

    public PosterImageCache()
    {
        var baseCache = global::Tizen.Applications.Application.Current.DirectoryInfo.Cache;
        _cacheDir = Path.Combine(baseCache, "posters");
        Directory.CreateDirectory(_cacheDir);

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            MaxConnectionsPerServer = 10,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(3.5),
            AllowAutoRedirect = true,
            // Force IPv4 first on Tizen dual-stack networks (fixes 8s+ IPv6 blackhole timeouts on image.tmdb.org)
            ConnectCallback = async (context, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
                var ordered = addresses
                    .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                    .ToArray();

                Exception? lastEx = null;
                foreach (var addr in ordered)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true
                    };
                    try
                    {
                        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        connectCts.CancelAfter(TimeSpan.FromSeconds(3.5));
                        await socket.ConnectAsync(addr, context.DnsEndPoint.Port, connectCts.Token).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        socket.Dispose();
                        if (ct.IsCancellationRequested) throw;
                    }
                }
                throw lastEx ?? new SocketException((int)SocketError.HostUnreachable);
            }
        };

        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(9) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (SMART-TV; LINUX; Tizen 9.0) AppleWebKit/537.36 (KHTML, like Gecko) NuvioTV/2.1");
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "image/jpeg, image/png, image/webp, image/*;q=0.8");

        // Indexação síncrona ultrarrápida (~1-3ms) para que ao reabrir o app todas as capas em disco deem HIT no frame 1!
        var swInit = Stopwatch.StartNew();
        int indexed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_cacheDir))
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is ".jpg" or ".png" or ".webp" or ".gif" or ".svg")
                {
                    _knownCachedFiles[Path.GetFileNameWithoutExtension(path)] = path;
                    indexed++;
                }
            }
        }
        catch { }
        swInit.Stop();
        NuvioDiagnosticsLog.Write("IMG", $"Cache indexado na abertura: {indexed} capas em {swInit.ElapsedMilliseconds}ms");

        // Limpeza de arquivos corrompidos/.tmp continua em background sem bloquear startup
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(_cacheDir))
                {
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    if (ext is ".img" or ".tmp")
                    {
                        try { File.Delete(path); } catch { }
                    }
                    else if (ext is ".jpg" or ".png" or ".webp" or ".gif" or ".svg")
                    {
                        var fi = new FileInfo(path);
                        if (fi.Length < 64)
                        {
                            _knownCachedFiles.TryRemove(Path.GetFileNameWithoutExtension(path), out _);
                            try { fi.Delete(); } catch { }
                        }
                    }
                }
            }
            catch { }
        });
    }

    public static string OptimizeImageUrl(string url, bool isBackdrop, int maxWidthHint = 0, bool allowTmdbUpgrade = false)
    {
        var trimmed = url.Trim();
        if (allowTmdbUpgrade && isBackdrop && trimmed.Contains("episodes.metahub.space/", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed
                .Replace("/w300.jpg", "/w780.jpg", StringComparison.OrdinalIgnoreCase)
                .Replace("/w500.jpg", "/w780.jpg", StringComparison.OrdinalIgnoreCase);
            return trimmed;
        }
        if (!trimmed.Contains("image.tmdb.org/t/p/", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        // TMDB CDN rasteriza .svg para .png automaticamente; evita ícone de imagem quebrada no DALi
        if (trimmed.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4] + ".png";
        }

        bool isLogo = trimmed.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

        int targetW;
        if (isLogo)
        {
            // Tamanhos oficiais TMDB para logos: w45, w92, w154, w185, w300, w500, original
            targetW = maxWidthHint is > 0 and <= 300 ? 300 : 500;
        }
        else if (isBackdrop)
        {
            // Tamanhos oficiais TMDB para backdrops/stills: w300, w780, w1280, original
            if (maxWidthHint is > 0 and <= 340) targetW = 300;
            else if (maxWidthHint is > 0 and <= 820) targetW = 780;
            else targetW = 1280;
        }
        else
        {
            // Tamanhos oficiais TMDB para pôsteres: w92, w154, w185, w342, w500, w780, original
            targetW = maxWidthHint is > 0 and <= 360 ? 342 : 500;
        }

        return TmdbSizeRegex.Replace(trimmed, m =>
        {
            var current = m.Groups[2].Value;
            if (!allowTmdbUpgrade &&
                !current.Equals("original", StringComparison.OrdinalIgnoreCase) &&
                current.Length > 1 &&
                int.TryParse(current[1..], out int curW) &&
                curW <= targetW)
            {
                return m.Value; // Preserva tamanhos menores exceto quando upgrade HD for solicitado (ex.: Post-Play fullscreen)
            }
            return $"{m.Groups[1].Value}w{targetW}{m.Groups[3].Value}";
        });
    }

    public void Preload(string? rawUrl, bool isBackdrop = false, int maxWidthHint = 0, bool upgradeSmallTmdb = false)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return;
        var cleanRaw = rawUrl.Trim();
        var url = OptimizeImageUrl(cleanRaw, isBackdrop, maxWidthHint, allowTmdbUpgrade: upgradeSmallTmdb);
        var key = GetUrlHash(url);
        if (_knownCachedFiles.ContainsKey(key)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await GetOrStartDownloadAsync(url, cleanRaw, key, isPreload: true).ConfigureAwait(false);
            }
            catch
            {
                // Ignore background preload errors.
            }
        });
    }

    /// <summary>
    /// Returns up to <paramref name="maxCount"/> local raster image paths already indexed on disk (0ms, no network).
    /// Used by the Nuvio TV-style login poster wall.
    /// </summary>
    public IReadOnlyList<string> GetCachedPosterPaths(int maxCount)
    {
        if (maxCount <= 0 || _knownCachedFiles.IsEmpty) return Array.Empty<string>();

        var result = new List<string>(Math.Min(maxCount, _knownCachedFiles.Count));
        foreach (var path in _knownCachedFiles.Values)
        {
            if (result.Count >= maxCount) break;
            var ext = Path.GetExtension(path);
            if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(path);
            }
        }
        return result;
    }

    /// <summary>
    /// Downloads a batch of poster URLs into the local disk cache in parallel so they hit in 0ms on first paint.
    /// Respects <paramref name="ct"/> as a hard timeout bound without throwing on individual image failures.
    /// </summary>
    public async Task PreloadBatchAsync(IEnumerable<string> rawUrls, int desiredWidth, CancellationToken ct)
    {
        if (rawUrls is null) return;

        var tasks = new List<Task>();
        foreach (var rawUrl in rawUrls)
        {
            if (ct.IsCancellationRequested) break;
            if (string.IsNullOrWhiteSpace(rawUrl)) continue;

            var cleanRaw = rawUrl.Trim();
            var url = OptimizeImageUrl(cleanRaw, isBackdrop: false, maxWidthHint: desiredWidth);
            var key = GetUrlHash(url);
            if (_knownCachedFiles.ContainsKey(key)) continue;

            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await GetOrStartDownloadAsync(url, cleanRaw, key, isPreload: false).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore individual poster download failures during startup preload.
                }
            }));
        }

        if (tasks.Count == 0) return;

        var allDone = Task.WhenAll(tasks);
        try
        {
            await Task.WhenAny(allDone, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Bounded startup wait expired — proceed with whatever posters finished.
        }
    }

    public void LoadInto(
        ImageView target,
        string? rawUrl,
        bool isBackdrop = false,
        int desiredWidth = 0,
        int desiredHeight = 0,
        bool clearBeforeLoad = false,
        bool fadeInOnLoad = false,
        bool upgradeSmallTmdb = false,
        string? lowResFallbackUrl = null,
        int minNativeWidth = 0)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            ReleaseFrom(target);
            return;
        }

        var cleanRaw = rawUrl.Trim();
        var url = OptimizeImageUrl(cleanRaw, isBackdrop, desiredWidth, allowTmdbUpgrade: upgradeSmallTmdb);
        var key = GetUrlHash(url);
        var box = _expectedUrlByView.GetOrCreateValue(target);
        box.Value = url;
        CaptureOriginalSlot(target);

        if (_knownCachedFiles.TryGetValue(key, out var cachedPath))
        {
            if (minNativeWidth > 0 &&
                !string.IsNullOrWhiteSpace(lowResFallbackUrl) &&
                !string.Equals(lowResFallbackUrl.Trim(), cleanRaw, StringComparison.OrdinalIgnoreCase) &&
                TryGetCachedDimensions(cachedPath, out int cachedW, out _) &&
                cachedW > 0 && cachedW < minNativeWidth)
            {
                LoadInto(target, lowResFallbackUrl, isBackdrop, desiredWidth, desiredHeight, clearBeforeLoad, fadeInOnLoad, upgradeSmallTmdb: upgradeSmallTmdb);
                return;
            }
            try
            {
                ApplyAspectPreservingLayout(target, cachedPath, desiredWidth, desiredHeight);
                if (clearBeforeLoad)
                {
                    target.Opacity = 0f;
                    target.ResourceUrl = string.Empty;
                }
                if (fadeInOnLoad)
                {
                    bool alreadyShowingSame = !clearBeforeLoad &&
                                              string.Equals(target.ResourceUrl, cachedPath, StringComparison.Ordinal) &&
                                              target.Opacity >= 0.98f;
                    if (alreadyShowingSame)
                    {
                        return;
                    }
                    ApplyImageWithSafeFadeIn(target, cachedPath);
                }
                else
                {
                    target.Opacity = 1f;
                    target.ResourceUrl = cachedPath;
                }
            }
            catch { /* ignore */ }
            return;
        }

        if (clearBeforeLoad)
        {
            try
            {
                target.Opacity = 0f;
                target.ResourceUrl = string.Empty;
            }
            catch { /* ignore */ }
        }

        _ = LoadAsync(target, url, cleanRaw, key, isBackdrop, desiredWidth, desiredHeight, fadeInOnLoad, upgradeSmallTmdb, lowResFallbackUrl, minNativeWidth);
    }

    private static void ApplyImageWithSafeFadeIn(ImageView target, string localPath)
    {
        // Use 0.01f instead of 0f so DALi's renderer NEVER culls texture decode/upload for zero-alpha ImageViews!
        target.Opacity = 0.01f;
        bool faded = false;
        global::Tizen.NUI.Timer? safetyTimer = null;
        EventHandler<ImageView.ResourceReadyEventArgs>? onReady = null;

        void TriggerFade()
        {
            if (faded) return;
            faded = true;
            try { if (onReady is not null) target.ResourceReady -= onReady; } catch { }
            var t = safetyTimer;
            safetyTimer = null;
            if (t is not null) { try { t.Stop(); t.Dispose(); } catch { } }
            try
            {
                if (target.GetParent() is not null)
                {
                    UiAnimationHelper.FadeIn(target, 240);
                }
            }
            catch
            {
                try { target.Opacity = 1f; } catch { }
            }
        }

        onReady = (_, _) => TriggerFade();
        target.ResourceReady += onReady;
        target.ResourceUrl = localPath;

        if (target.LoadingStatus == ImageView.LoadingStatusType.Ready)
        {
            TriggerFade();
            return;
        }

        // Safety fallback: if DALi already had the texture resident and skips firing ResourceReady, guarantee visibility
        try
        {
            safetyTimer = new global::Tizen.NUI.Timer(320u);
            safetyTimer.Tick += (_, _) =>
            {
                TriggerFade();
                return false;
            };
            safetyTimer.Start();
        }
        catch
        {
            TriggerFade();
        }
    }

    private ImageSlotRect CaptureOriginalSlot(ImageView target)
    {
        return _slotRectByView.GetValue(target, v => new ImageSlotRect(v.PositionX, v.PositionY, v.SizeWidth, v.SizeHeight));
    }

    private void ApplyAspectPreservingLayout(ImageView target, string localPath, int desiredWidth, int desiredHeight)
    {
        try
        {
            var slot = CaptureOriginalSlot(target);
            if (slot.Width <= 1f || slot.Height <= 1f)
            {
                if (desiredWidth > 0) target.DesiredWidth = desiredWidth;
                if (desiredHeight > 0) target.DesiredHeight = desiredHeight;
                return;
            }

            if (!TryGetCachedDimensions(localPath, out int imgW, out int imgH) || imgW <= 0 || imgH <= 0)
            {
                if (desiredWidth > 0) target.DesiredWidth = desiredWidth;
                if (desiredHeight > 0) target.DesiredHeight = desiredHeight;
                return;
            }

            float imgAspect = (float)imgW / imgH;
            float slotAspect = slot.Width / slot.Height;

            if (target.FittingMode == FittingModeType.ShrinkToFit)
            {
                // Logos e selos: calcula tamanho exato preservando proporção dentro do slot (ZERO esticamento/distorção!)
                float scale = MathF.Min(slot.Width / imgW, slot.Height / imgH);
                float fitW = MathF.Max(1f, MathF.Round(imgW * scale));
                float fitH = MathF.Max(1f, MathF.Round(imgH * scale));

                bool leftAlignedSlot = slot.Width >= 380f;
                float newX = leftAlignedSlot ? slot.X : slot.X + (slot.Width - fitW) * 0.5f;
                float newY = leftAlignedSlot ? slot.Y + (slot.Height - fitH) : slot.Y + (slot.Height - fitH) * 0.5f;

                target.Position = new Position(newX, newY);
                target.Size = new Size(fitW, fitH);
                target.PixelArea = new RelativeVector4(0f, 0f, 1f, 1f);
                target.DesiredWidth = Math.Max(1, (int)MathF.Ceiling(fitW));
                target.DesiredHeight = Math.Max(1, (int)MathF.Ceiling(fitH));
            }
            else
            {
                // Capas / Backdrops / Continue Watching: center-crop real via PixelArea (object-fit: cover, ZERO distorção!)
                target.Position = new Position(slot.X, slot.Y);
                target.Size = new Size(slot.Width, slot.Height);

                if (imgAspect > slotAspect * 1.01f)
                {
                    float uw = slotAspect / imgAspect;
                    float u = (1f - uw) * 0.5f;
                    target.PixelArea = new RelativeVector4(u, 0f, uw, 1f);

                    int decH = desiredHeight > 0 ? desiredHeight : (int)MathF.Ceiling(slot.Height);
                    int decW = Math.Max(decH, (int)MathF.Ceiling(decH * imgAspect));
                    target.DesiredWidth = Math.Min(imgW, decW);
                    target.DesiredHeight = Math.Min(imgH, decH);
                }
                else if (imgAspect < slotAspect * 0.99f)
                {
                    float vh = imgAspect / slotAspect;
                    // Leve viés para o topo (22%) para não cortar rostos em capas verticais
                    float v = (1f - vh) * 0.22f;
                    target.PixelArea = new RelativeVector4(0f, v, 1f, vh);

                    int decW = desiredWidth > 0 ? desiredWidth : (int)MathF.Ceiling(slot.Width);
                    int decH = Math.Max(decW, (int)MathF.Ceiling(decW / imgAspect));
                    target.DesiredWidth = Math.Min(imgW, decW);
                    target.DesiredHeight = Math.Min(imgH, decH);
                }
                else
                {
                    target.PixelArea = new RelativeVector4(0f, 0f, 1f, 1f);
                    if (desiredWidth > 0) target.DesiredWidth = desiredWidth;
                    if (desiredHeight > 0) target.DesiredHeight = desiredHeight;
                }
            }
        }
        catch { /* ignore */ }
    }

    private bool TryGetCachedDimensions(string localPath, out int width, out int height)
    {
        if (_dimensionCache.TryGetValue(localPath, out var cached))
        {
            width = cached.Width;
            height = cached.Height;
            return width > 0 && height > 0;
        }

        if (TryReadImageDimensions(localPath, out width, out height))
        {
            _dimensionCache[localPath] = (width, height);
            return true;
        }

        width = 0;
        height = 0;
        return false;
    }

    private static bool TryReadImageDimensions(string path, out int width, out int height)
    {
        width = 0;
        height = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> hdr = stackalloc byte[32];
            int read = fs.Read(hdr);
            if (read < 16) return false;

            // PNG: 89 50 4E 47 0D 0A 1A 0A, IHDR width@16..19, height@20..23 (big-endian)
            if (read >= 24 && hdr[0] == 0x89 && hdr[1] == 0x50 && hdr[2] == 0x4E && hdr[3] == 0x47)
            {
                width = (hdr[16] << 24) | (hdr[17] << 16) | (hdr[18] << 8) | hdr[19];
                height = (hdr[20] << 24) | (hdr[21] << 16) | (hdr[22] << 8) | hdr[23];
                return width > 0 && height > 0;
            }

            // WebP: RIFF....WEBP (VP8 / VP8L / VP8X)
            if (read >= 30 && hdr[0] == 'R' && hdr[1] == 'I' && hdr[2] == 'F' && hdr[3] == 'F' &&
                hdr[8] == 'W' && hdr[9] == 'E' && hdr[10] == 'B' && hdr[11] == 'P')
            {
                if (hdr[12] == 'V' && hdr[13] == 'P' && hdr[14] == '8' && hdr[15] == ' ')
                {
                    width = ((hdr[26] | (hdr[27] << 8)) & 0x3FFF);
                    height = ((hdr[28] | (hdr[29] << 8)) & 0x3FFF);
                    return width > 0 && height > 0;
                }
                if (hdr[12] == 'V' && hdr[13] == 'P' && hdr[14] == '8' && hdr[15] == 'L')
                {
                    uint bits = (uint)(hdr[21] | (hdr[22] << 8) | (hdr[23] << 16) | (hdr[24] << 24));
                    width = (int)(bits & 0x3FFF) + 1;
                    height = (int)((bits >> 14) & 0x3FFF) + 1;
                    return width > 0 && height > 0;
                }
                if (hdr[12] == 'V' && hdr[13] == 'P' && hdr[14] == '8' && hdr[15] == 'X')
                {
                    width = (hdr[24] | (hdr[25] << 8) | (hdr[26] << 16)) + 1;
                    height = (hdr[27] | (hdr[28] << 8) | (hdr[29] << 16)) + 1;
                    return width > 0 && height > 0;
                }
            }

            // JPEG: FF D8 ... scan markers for SOF0..SOF3
            if (hdr[0] == 0xFF && hdr[1] == 0xD8)
            {
                fs.Position = 2;
                Span<byte> buf = stackalloc byte[8];
                while (fs.Position < fs.Length - 8)
                {
                    int b = fs.ReadByte();
                    if (b < 0) break;
                    if (b != 0xFF) continue;
                    int marker = fs.ReadByte();
                    while (marker == 0xFF) marker = fs.ReadByte();
                    if (marker < 0 || marker == 0xD9 || marker == 0xDA) break;
                    if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) continue;

                    int lenHi = fs.ReadByte();
                    int lenLo = fs.ReadByte();
                    if (lenHi < 0 || lenLo < 0) break;
                    int segLen = (lenHi << 8) | lenLo;
                    if (segLen < 2) break;

                    if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
                    {
                        if (fs.Read(buf[..5]) == 5)
                        {
                            height = (buf[1] << 8) | buf[2];
                            width = (buf[3] << 8) | buf[4];
                            return width > 0 && height > 0;
                        }
                        break;
                    }
                    fs.Seek(segLen - 2, SeekOrigin.Current);
                }
            }
        }
        catch { /* ignore */ }
        return false;
    }

    private async Task LoadAsync(
        ImageView target,
        string url,
        string fallbackRawUrl,
        string key,
        bool isBackdrop,
        int desiredWidth,
        int desiredHeight,
        bool fadeInOnLoad = false,
        bool upgradeSmallTmdb = false,
        string? lowResFallbackUrl = null,
        int minNativeWidth = 0)
    {
        var path = await GetOrStartDownloadAsync(url, fallbackRawUrl, key, isPreload: false).ConfigureAwait(false);
        if (string.IsNullOrEmpty(path))
        {
            if (!string.IsNullOrWhiteSpace(lowResFallbackUrl) &&
                !string.Equals(lowResFallbackUrl.Trim(), fallbackRawUrl, StringComparison.OrdinalIgnoreCase))
            {
                UiThreadDispatcher.Post(() =>
                {
                    if (_expectedUrlByView.TryGetValue(target, out var box) &&
                        string.Equals(box.Value, url, StringComparison.Ordinal))
                    {
                        LoadInto(target, lowResFallbackUrl, isBackdrop, desiredWidth, desiredHeight, clearBeforeLoad: false, fadeInOnLoad: fadeInOnLoad, upgradeSmallTmdb: upgradeSmallTmdb);
                    }
                });
            }
            return;
        }

        // Pré-lê dimensões em background para zero I/O na thread de UI
        TryGetCachedDimensions(path, out int imgW, out _);

        if (minNativeWidth > 0 &&
            !string.IsNullOrWhiteSpace(lowResFallbackUrl) &&
            !string.Equals(lowResFallbackUrl.Trim(), fallbackRawUrl, StringComparison.OrdinalIgnoreCase) &&
            imgW > 0 && imgW < minNativeWidth)
        {
            UiThreadDispatcher.Post(() =>
            {
                if (_expectedUrlByView.TryGetValue(target, out var box) &&
                    string.Equals(box.Value, url, StringComparison.Ordinal))
                {
                    LoadInto(target, lowResFallbackUrl, isBackdrop, desiredWidth, desiredHeight, clearBeforeLoad: false, fadeInOnLoad: fadeInOnLoad, upgradeSmallTmdb: upgradeSmallTmdb);
                }
            });
            return;
        }

        UiThreadDispatcher.Post(() =>
        {
            if (_expectedUrlByView.TryGetValue(target, out var box) &&
                string.Equals(box.Value, url, StringComparison.Ordinal))
            {
                try
                {
                    ApplyAspectPreservingLayout(target, path, desiredWidth, desiredHeight);
                    if (fadeInOnLoad)
                    {
                        ApplyImageWithSafeFadeIn(target, path);
                    }
                    else
                    {
                        target.Opacity = 1f;
                        target.ResourceUrl = path;
                    }
                }
                catch
                {
                    try { target.Opacity = 1f; } catch { /* ignore */ }
                }
            }
        });
    }

    private Task<string?> GetOrStartDownloadAsync(string url, string fallbackRawUrl, string key, bool isPreload)
    {
        return _inFlight.GetOrAdd(url, u => DownloadAndCleanupAsync(u, fallbackRawUrl, key, isPreload));
    }

    private async Task<string?> DownloadAndCleanupAsync(string url, string fallbackRawUrl, string key, bool isPreload)
    {
        try
        {
            return await DownloadToCacheAsync(url, fallbackRawUrl, key, isPreload).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(url, out _);
        }
    }

    private async Task<string?> DownloadToCacheAsync(string url, string fallbackRawUrl, string key, bool isPreload)
    {
        if (_knownCachedFiles.TryGetValue(key, out var alreadyCached) && File.Exists(alreadyCached))
        {
            return alreadyCached;
        }

        var existingOnDisk = TryFindExistingDiskFile(key);
        if (existingOnDisk is not null)
        {
            _knownCachedFiles[key] = existingOnDisk;
            return existingOnDisk;
        }

        var gate = isPreload ? _preloadSemaphore : _visibleSemaphore;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_knownCachedFiles.TryGetValue(key, out var cached) && File.Exists(cached))
            {
                return cached;
            }

            var sw = Stopwatch.StartNew();
            bool isTmdb = url.Contains("image.tmdb.org", StringComparison.OrdinalIgnoreCase);
            bool useTmdbProxy = isTmdb && Environment.TickCount64 < Interlocked.Read(ref _tmdbProxyUntilTicks);
            byte[]? bytes;

            if (useTmdbProxy)
            {
                bytes = await TryFetchImageBytesAsync(BuildWsrvProxyUrl(url), retryOnce: false).ConfigureAwait(false);
                if (bytes is null)
                {
                    // Fallback back to direct TMDB if Cloudflare wsrv.nl hiccups
                    bytes = await TryFetchImageBytesAsync(url, retryOnce: false).ConfigureAwait(false);
                }
            }
            else
            {
                bytes = await TryFetchImageBytesAsync(url, retryOnce: false).ConfigureAwait(false);
                if (bytes is not null && isTmdb)
                {
                    Interlocked.Exchange(ref _tmdbConsecutiveFailures, 0);
                }
                else if (bytes is null && isTmdb)
                {
                    int fails = Interlocked.Increment(ref _tmdbConsecutiveFailures);
                    if (fails >= 2)
                    {
                        long until = Environment.TickCount64 + 5 * 60_000L;
                        if (Interlocked.Exchange(ref _tmdbProxyUntilTicks, until) < Environment.TickCount64)
                        {
                            NuvioDiagnosticsLog.Write("IMG", "TMDB direto sem resposta — ativando fallback rápido wsrv.nl por 5min");
                        }
                    }
                    // Fallback imediato via wsrv.nl (Cloudflare, ~80ms) em vez de travar 24s tentando o mesmo host
                    bytes = await TryFetchImageBytesAsync(BuildWsrvProxyUrl(url), retryOnce: false).ConfigureAwait(false);
                }
                else if (bytes is null && !isPreload)
                {
                    // Retry once directly, then fall back to wsrv.nl proxy (handles exotic CDN TLS/AVIF/rate-limit issues!)
                    bytes = await TryFetchImageBytesAsync(url, retryOnce: false).ConfigureAwait(false)
                        ?? await TryFetchImageBytesAsync(BuildWsrvProxyUrl(url), retryOnce: false).ConfigureAwait(false);
                }
            }

            if (bytes is null && !string.Equals(url, fallbackRawUrl, StringComparison.Ordinal))
            {
                bytes = await TryFetchImageBytesAsync(useTmdbProxy ? BuildWsrvProxyUrl(fallbackRawUrl) : fallbackRawUrl, retryOnce: false).ConfigureAwait(false);
            }

            if (bytes is null)
            {
                NuvioDiagnosticsLog.Write("IMG", $"FAIL {(isPreload ? "PRE" : "VIS")} {sw.ElapsedMilliseconds}ms {url}");
                return null;
            }

            var ext = DetectImageExtension(bytes);
            if (ext is null)
            {
                return null;
            }

            var finalPath = Path.Combine(_cacheDir, key + ext);
            var tmp = finalPath + "." + Environment.CurrentManagedThreadId + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            File.Move(tmp, finalPath, overwrite: true);
            _knownCachedFiles[key] = finalPath;
            sw.Stop();
            if (!isPreload || sw.ElapsedMilliseconds >= 400)
            {
                var via = useTmdbProxy ? " [proxy]" : string.Empty;
                NuvioDiagnosticsLog.Write("IMG", $"MISS {(isPreload ? "PRE" : "VIS")} {sw.ElapsedMilliseconds}ms ({bytes.Length / 1024}KB){via} {url}");
            }

            ScheduleTrimIfNeeded();
            return finalPath;
        }
        catch
        {
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private const int MaxImageBytes = 8 * 1024 * 1024;

    private async Task<byte[]?> TryFetchImageBytesAsync(string url, bool retryOnce)
    {
        int attempts = retryOnce ? 2 : 1;
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    if ((int)resp.StatusCode is >= 400 and < 500 and not 429)
                    {
                        return null; // 404/403 não resolve com retry na mesma URL
                    }
                    continue;
                }

                // Rejeita antes de alocar se Content-Length já exceder o teto de 8 MiB
                if (resp.Content.Headers.ContentLength is > MaxImageBytes)
                {
                    return null;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                int initialCap = resp.Content.Headers.ContentLength is > 0 and <= MaxImageBytes
                    ? (int)resp.Content.Headers.ContentLength.Value
                    : 32 * 1024;
                using var ms = new MemoryStream(initialCap);
                var buf = new byte[16 * 1024];
                int total = 0;
                int read;
                while ((read = await stream.ReadAsync(buf.AsMemory(0, buf.Length)).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxImageBytes)
                    {
                        return null;
                    }
                    ms.Write(buf, 0, read);
                }

                return total >= 64 ? ms.ToArray() : null;
            }
            catch
            {
                if (attempt + 1 < attempts)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }
            }
        }
        return null;
    }

    private static string? DetectImageExtension(byte[] bytes)
    {
        if (bytes.Length < 12) return null;

        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ".jpg";

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ".png";

        // WEBP: RIFF....WEBP
        if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
            bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return ".webp";

        // GIF: GIF8
        if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38)
            return ".gif";

        // SVG (rejeita páginas HTML de erro como <!DOCTYPE html>)
        int headLen = Math.Min(bytes.Length, 512);
        var head = Encoding.UTF8.GetString(bytes, 0, headLen);
        if (head.Contains("<svg", StringComparison.OrdinalIgnoreCase))
            return ".svg";

        return null;
    }

    private string? TryFindExistingDiskFile(string key)
    {
        foreach (var ext in new[] { ".jpg", ".png", ".webp", ".gif", ".svg" })
        {
            var candidate = Path.Combine(_cacheDir, key + ext);
            if (File.Exists(candidate))
            {
                var fi = new FileInfo(candidate);
                if (fi.Length >= 64) return candidate;
            }
        }
        return null;
    }

    private void ScheduleTrimIfNeeded()
    {
        if (Interlocked.Increment(ref _writesSinceTrim) < 25) return;
        if (Interlocked.CompareExchange(ref _trimRunning, 1, 0) != 0) return;

        Interlocked.Exchange(ref _writesSinceTrim, 0);
        _ = Task.Run(() =>
        {
            try
            {
                TrimCacheIfNeeded();
            }
            finally
            {
                Interlocked.Exchange(ref _trimRunning, 0);
            }
        });
    }

    private static string BuildWsrvProxyUrl(string url) =>
        $"https://wsrv.nl/?url={Uri.EscapeDataString(url)}&output=webp&q=85";

    private static string GetUrlHash(string url)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    private void TrimCacheIfNeeded()
    {
        try
        {
            var files = new DirectoryInfo(_cacheDir).GetFiles()
                .Where(f => f.Extension.ToLowerInvariant() is ".jpg" or ".png" or ".webp" or ".gif" or ".svg")
                .ToArray();
            long totalBytes = files.Sum(f => f.Length);
            if (files.Length <= 450 && totalBytes <= 110L * 1024L * 1024L) return;

            var ordered = files.OrderBy(x => x.LastWriteTimeUtc).ToList();
            int remainingCount = ordered.Count;
            long remainingBytes = totalBytes;

            foreach (var f in ordered)
            {
                if (remainingCount <= 360 && remainingBytes <= 85L * 1024L * 1024L) break;
                try
                {
                    long len = f.Length;
                    _knownCachedFiles.TryRemove(Path.GetFileNameWithoutExtension(f.Name), out _);
                    f.Delete();
                    remainingCount--;
                    remainingBytes -= len;
                }
                catch { /* ignore */ }
            }
        }
        catch
        {
            // Ignore cache cleanup errors.
        }
    }

    public void ReleaseFrom(ImageView target, bool resetOpacityToZero = false)
    {
        if (_expectedUrlByView.TryGetValue(target, out var box))
        {
            box.Value = string.Empty;
        }
        _expectedUrlByView.Remove(target);
        try
        {
            target.ResourceUrl = string.Empty;
            target.Opacity = resetOpacityToZero ? 0f : 1f;
            target.PixelArea = new RelativeVector4(0f, 0f, 1f, 1f);
            if (_slotRectByView.TryGetValue(target, out var slot) && slot.Width > 1f && slot.Height > 1f)
            {
                target.Position = new Position(slot.X, slot.Y);
                target.Size = new Size(slot.Width, slot.Height);
            }
        }
        catch { /* ignore */ }
    }

    public (int FilesRemoved, long BytesFreed) ClearCache()
    {
        int removed = 0;
        long bytes = 0;
        _knownCachedFiles.Clear();
        try
        {
            var files = new DirectoryInfo(_cacheDir).GetFiles();
            foreach (var f in files)
            {
                try
                {
                    long len = f.Length;
                    f.Delete();
                    removed++;
                    bytes += len;
                }
                catch
                {
                    // Skip locked files.
                }
            }
        }
        catch
        {
            // Ignore directory read errors.
        }
        return (removed, bytes);
    }

    public void Dispose()
    {
        _http.Dispose();
        _visibleSemaphore.Dispose();
        _preloadSemaphore.Dispose();
    }
}