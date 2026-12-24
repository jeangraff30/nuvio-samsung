using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Nuvio.Tizen.Core.Proxy;

public sealed record ProxyMetricsSnapshot
{
    public string BaseUrl { get; init; } = string.Empty;
    public string? LastResolvedUrl { get; init; }
    public int LastStatusCode { get; init; }
    public long BytesTransferred { get; init; }
    public double CurrentMbps { get; init; }
    public string? LastError { get; init; }
    public int ActiveRequests { get; init; }
}

/// <summary>
/// Loopback HTTP/1.1 proxy (127.0.0.1) that resolves redirects, injects custom headers
/// for Debrid/addon streams, rewrites HLS playlists so sub-requests preserve headers,
/// forwards byte-range requests (206), and reports throughput telemetry without buffering media in RAM.
/// </summary>
public sealed class LocalStreamProxy : IDisposable
{
    private static readonly Regex HlsUriAttributeRegex = new(
        @"URI=""(?<uri>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record TailCacheEntry(long StartOffset, byte[] Bytes);
    private readonly record struct BytePatch(long Offset, byte Value);

    private sealed class StreamRegistration
    {
        private Uri? _pinnedUri;
        private TailCacheEntry? _tailCache;

        public Uri OriginalUri { get; }
        public IReadOnlyDictionary<string, string> Headers { get; }
        public string? ContentTypeOverride { get; }
        public long TotalContentLength { get; }
        public byte[]? HeadCache { get; }
        public Action<long, byte[], int, int>? OnStreamBytes { get; }
        public BytePatch[]? BytePatches { get; }
        public bool HasSensitiveAuthHeaders { get; }

        public Uri? PinnedUri
        {
            get => Volatile.Read(ref _pinnedUri);
            set => Volatile.Write(ref _pinnedUri, value);
        }

        public TailCacheEntry? TailCache
        {
            get => Volatile.Read(ref _tailCache);
            set => Volatile.Write(ref _tailCache, value);
        }

        public StreamRegistration(
            Uri originalUri,
            IReadOnlyDictionary<string, string> headers,
            string? contentTypeOverride,
            Uri? initialPinnedUri,
            byte[]? headCache,
            long totalContentLength,
            Action<long, byte[], int, int>? onStreamBytes = null,
            TailCacheEntry? initialTailCache = null,
            BytePatch[]? bytePatches = null)
        {
            OriginalUri = originalUri;
            Headers = headers;
            ContentTypeOverride = contentTypeOverride;
            _pinnedUri = initialPinnedUri;
            HeadCache = headCache;
            _tailCache = initialTailCache;
            TotalContentLength = totalContentLength;
            OnStreamBytes = onStreamBytes;
            BytePatches = bytePatches;
            HasSensitiveAuthHeaders = headers.Keys.Any(k =>
                k.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Cookie", StringComparison.OrdinalIgnoreCase));
        }
    }

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailers", "Transfer-Encoding", "Upgrade", "Content-Length"
    };

    private sealed record InlineContentEntry(byte[] Bytes, string ContentType);

    private readonly ConcurrentDictionary<string, StreamRegistration> _registrations = new();
    private readonly ConcurrentQueue<string> _registrationOrder = new();
    private readonly ConcurrentDictionary<string, InlineContentEntry> _inlineEntries = new();
    private readonly ConcurrentQueue<string> _inlineOrder = new();
    private readonly HttpClient _httpClient;
    private readonly CancellationTokenSource _cts = new();
    private readonly int _requestedPort;

    private TcpListener? _listener;
    private Task? _acceptTask;
    private int _disposed;

    private long _bytesTransferred;
    private int _activeRequests;
    private int _lastStatusCode;
    private string? _lastResolvedUrl;
    private string? _lastError;

    // Throughput window tracking
    private readonly object _rateLock = new();
    private long _windowStartTicks = Environment.TickCount64;
    private long _windowBytes;
    private long _lastByteTicks;
    private double _lastMbps;

    public int Port { get; private set; }
    public string BaseUrl => Port > 0 ? $"http://127.0.0.1:{Port}" : string.Empty;
    public HttpClient UpstreamHttpClient => _httpClient;

    public LocalStreamProxy(int port = 0, HttpMessageHandler? customHandler = null)
    {
        _requestedPort = port;
        if (customHandler is not null)
        {
            _httpClient = new HttpClient(customHandler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
                MaxConnectionsPerServer = 12,
                ConnectTimeout = TimeSpan.FromSeconds(12),
                UseCookies = false,
                ConnectCallback = ConnectIpv4FirstAsync
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }
    }

    /// <summary>
    /// IPv4-first DNS + TCP_NODELAY com auto-tuning nativo do kernel Linux (evita estourar RAM em TVs Tizen 32-bit ARM).
    /// </summary>
    private static async ValueTask<Stream> ConnectIpv4FirstAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        Array.Sort(addresses, static (a, b) =>
        {
            int rankA = a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
            int rankB = b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
            return rankA.CompareTo(rankB);
        });

        Exception? lastEx = null;
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.NoDelay = true;
                using var ipCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ipCts.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(ip, context.DnsEndPoint.Port, ipCts.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
                try { socket.Dispose(); } catch { }
            }
            catch
            {
                try { socket.Dispose(); } catch { }
                throw;
            }
        }

        throw lastEx ?? new SocketException((int)SocketError.HostUnreachable);
    }

    /// <summary>
    /// Executa probe/requisição usando o mesmo pool TCP+TLS aquecido do proxy (evita segundo handshake na abertura do vídeo).
    /// </summary>
    public async Task<(HttpResponseMessage Response, Uri FinalUri)> SendWithRedirectsAsync(
        HttpMethod method,
        Uri initialUri,
        IReadOnlyDictionary<string, string>? customHeaders,
        IReadOnlyDictionary<string, string>? incomingHeaders,
        CancellationToken ct)
    {
        var envelope = await SendWithManualRedirectsAsync(
            method,
            initialUri,
            customHeaders ?? new Dictionary<string, string>(),
            incomingHeaders ?? new Dictionary<string, string>(),
            ct).ConfigureAwait(false);
        return (envelope.Response, envelope.FinalUri);
    }

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        _listener = new TcpListener(IPAddress.Loopback, _requestedPort);
        _listener.Start(64);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public string RegisterStream(
        string upstreamUrl,
        IReadOnlyDictionary<string, string>? headers = null,
        string? contentTypeOverride = null,
        string? fileExtension = null,
        string? pinnedResolvedUrl = null,
        byte[]? headCache = null,
        long totalContentLength = -1,
        Action<long, byte[], int, int>? onStreamBytes = null,
        byte[]? tailCache = null,
        long tailCacheStartOffset = -1,
        IReadOnlyDictionary<long, byte>? bytePatches = null)
    {
        if (Port == 0)
        {
            throw new InvalidOperationException("LocalStreamProxy must be started before registering streams.");
        }

        if (!Uri.TryCreate(upstreamUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Upstream URL must be an absolute http/https URI.", nameof(upstreamUrl));
        }

        Uri? pinnedUri = null;
        if (!string.IsNullOrWhiteSpace(pinnedResolvedUrl) &&
            Uri.TryCreate(pinnedResolvedUrl, UriKind.Absolute, out var parsedPinned) &&
            (parsedPinned.Scheme == Uri.UriSchemeHttp || parsedPinned.Scheme == Uri.UriSchemeHttps) &&
            !string.Equals(parsedPinned.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal))
        {
            pinnedUri = parsedPinned;
        }

        TailCacheEntry? initialTail = tailCache is { Length: > 0 } && tailCacheStartOffset >= 0
            ? new TailCacheEntry(tailCacheStartOffset, tailCache)
            : null;

        BytePatch[]? patchArray = bytePatches is { Count: > 0 }
            ? bytePatches.Where(kv => kv.Key >= 0).OrderBy(kv => kv.Key).Select(kv => new BytePatch(kv.Key, kv.Value)).ToArray()
            : null;

        var headerCopy = headers is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);

        var token = Guid.NewGuid().ToString("N")[..12];
        _registrations[token] = new StreamRegistration(uri, headerCopy, contentTypeOverride, pinnedUri, headCache, totalContentLength, onStreamBytes, initialTail, patchArray);
        _registrationOrder.Enqueue(token);

        while (_registrationOrder.Count > 32 && _registrationOrder.TryDequeue(out var oldest))
        {
            _registrations.TryRemove(oldest, out _);
        }

        var ext = (fileExtension ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        if (!string.IsNullOrEmpty(ext))
        {
            return $"{BaseUrl}/stream/{token}/video.{ext}";
        }

        var path = uri.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith(".m3u8", StringComparison.Ordinal))
        {
            return $"{BaseUrl}/stream/{token}/master.m3u8";
        }
        if (path.EndsWith(".mp4", StringComparison.Ordinal))
        {
            return $"{BaseUrl}/stream/{token}/video.mp4";
        }
        if (path.EndsWith(".mkv", StringComparison.Ordinal))
        {
            return $"{BaseUrl}/stream/{token}/video.mkv";
        }
        return $"{BaseUrl}/stream/{token}";
    }

    /// <summary>
    /// Registers an in-memory text payload (e.g. a filtered 1080p HLS master playlist) to be served
    /// directly from RAM over 127.0.0.1 in 0ms.
    /// </summary>
    public string RegisterInlineContent(
        string content,
        string contentType = "application/vnd.nuvio.mpegurl; charset=utf-8",
        string fileName = "master.m3u8")
    {
        if (Port == 0)
        {
            throw new InvalidOperationException("LocalStreamProxy must be started before registering inline content.");
        }

        var token = Guid.NewGuid().ToString("N")[..12];
        var bytes = Encoding.UTF8.GetBytes(content);
        _inlineEntries[token] = new InlineContentEntry(bytes, contentType);
        _inlineOrder.Enqueue(token);

        while (_inlineOrder.Count > 12 && _inlineOrder.TryDequeue(out var oldest))
        {
            _inlineEntries.TryRemove(oldest, out _);
        }

        var safeName = string.IsNullOrWhiteSpace(fileName) ? "master.m3u8" : fileName.Trim().TrimStart('/');
        return $"{BaseUrl}/inline/{token}/{safeName}";
    }

    public ProxyMetricsSnapshot GetMetrics()
    {
        double mbps;
        lock (_rateLock)
        {
            long now = Environment.TickCount64;
            if (now - _lastByteTicks > 2500)
            {
                _lastMbps = 0.0;
            }
            mbps = _lastMbps;
        }

        return new ProxyMetricsSnapshot
        {
            BaseUrl = BaseUrl,
            LastResolvedUrl = Volatile.Read(ref _lastResolvedUrl),
            LastStatusCode = Volatile.Read(ref _lastStatusCode),
            BytesTransferred = Interlocked.Read(ref _bytesTransferred),
            CurrentMbps = Math.Round(mbps, 2),
            LastError = Volatile.Read(ref _lastError),
            ActiveRequests = Volatile.Read(ref _activeRequests)
        };
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _lastError, ex.Message);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeRequests);
        try
        {
            client.NoDelay = true;
            client.SendBufferSize = 262_144;
            client.ReceiveBufferSize = 262_144;
            using var _ = client;
            await using var stream = client.GetStream();

            var request = await ReadHttpRequestHeaderAsync(stream, ct).ConfigureAwait(false);
            if (request is null)
            {
                return;
            }

            if (TryServeInlineTarget(request.Value.Target, out var inlineEntry))
            {
                bool isHead = request.Value.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
                var sbInline = new StringBuilder();
                sbInline.Append("HTTP/1.1 200 OK\r\n");
                sbInline.Append($"Content-Type: {inlineEntry.ContentType}\r\n");
                sbInline.Append($"Content-Length: {inlineEntry.Bytes.Length}\r\n");
                sbInline.Append("Cache-Control: no-cache\r\n");
                sbInline.Append("Connection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(sbInline.ToString()), ct).ConfigureAwait(false);
                if (!isHead)
                {
                    await stream.WriteAsync(inlineEntry.Bytes, ct).ConfigureAwait(false);
                    RecordBytes(inlineEntry.Bytes.Length);
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }

            if (!TryResolveTarget(request.Value.Target, out var token, out var upstreamUri, out var registration, out var isSubRequest))
            {
                await WriteSimpleErrorAsync(stream, 404, "Not Found", ct).ConfigureAwait(false);
                return;
            }

            var customHeaders = registration.Headers;
            var contentTypeOverride = registration.ContentTypeOverride;
            var method = request.Value.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
                ? HttpMethod.Head
                : HttpMethod.Get;

            // Fast-path 0ms: responde HEAD inicial direto dos metadados do probe sem round-trip na rede
            if (!isSubRequest && method == HttpMethod.Head && registration.TotalContentLength > 0)
            {
                var fastHead = BuildFastCachedHeaders(200, "OK", contentTypeOverride, registration.TotalContentLength, contentRange: null);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(fastHead), ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }

            // Fast-paths 0ms (HeadCache 256 KB, TailCache 128 KB para Cues/moov e Streaming Híbrido no HeadCache)
            if (!isSubRequest && method == HttpMethod.Get && registration.TotalContentLength > 0)
            {
                long rStart = 0;
                long rEnd = registration.TotalContentLength - 1;
                bool hasRangeHeader = request.Value.Headers.TryGetValue("Range", out var rawRange) && !string.IsNullOrWhiteSpace(rawRange);
                bool parsedRange = !hasRangeHeader || TryParseByteRange(rawRange!, registration.TotalContentLength, out rStart, out rEnd);

                if (parsedRange)
                {
                    // 1. Leitura inteiramente contida no HeadCache (0ms da RAM)
                    if (registration.HeadCache is { Length: > 0 } headCache && rEnd < headCache.Length)
                    {
                        int sliceLen = (int)(rEnd - rStart + 1);
                        var fastHeaders = hasRangeHeader
                            ? BuildFastCachedHeaders(206, "Partial Content", contentTypeOverride, sliceLen, $"bytes {rStart}-{rEnd}/{registration.TotalContentLength}")
                            : BuildFastCachedHeaders(200, "OK", contentTypeOverride, sliceLen, contentRange: null);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(fastHeaders), ct).ConfigureAwait(false);
                        if (registration.OnStreamBytes is { } headTap)
                        {
                            try { headTap(rStart, headCache, (int)rStart, sliceLen); } catch { }
                        }
                        await WritePossiblyPatchedSliceAsync(stream, headCache, (int)rStart, sliceLen, rStart, registration.BytePatches, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        RecordBytes(sliceLen);
                        return;
                    }

                    // 2. Leitura inteiramente contida no TailCache (0ms da RAM — MKV Cues / MP4 moov no final)
                    if (registration.TailCache is { } tailCache &&
                        rStart >= tailCache.StartOffset &&
                        rEnd < tailCache.StartOffset + tailCache.Bytes.Length)
                    {
                        int tailOffset = (int)(rStart - tailCache.StartOffset);
                        int sliceLen = (int)(rEnd - rStart + 1);
                        var fastHeaders = hasRangeHeader
                            ? BuildFastCachedHeaders(206, "Partial Content", contentTypeOverride, sliceLen, $"bytes {rStart}-{rEnd}/{registration.TotalContentLength}")
                            : BuildFastCachedHeaders(200, "OK", contentTypeOverride, sliceLen, contentRange: null);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(fastHeaders), ct).ConfigureAwait(false);
                        await WritePossiblyPatchedSliceAsync(stream, tailCache.Bytes, tailOffset, sliceLen, rStart, registration.BytePatches, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        RecordBytes(sliceLen);
                        return;
                    }

                    // 3. Streaming Híbrido: inicia o upstream a partir de HeadCache.Length EM PARALELO enquanto entrega os 256 KB da RAM em 0ms
                    if (registration.HeadCache is { Length: > 0 } hybridHead &&
                        rStart < hybridHead.Length &&
                        rEnd >= hybridHead.Length)
                    {
                        long contStart = hybridHead.Length;
                        var contHeaders = new Dictionary<string, string>(request.Value.Headers, StringComparer.OrdinalIgnoreCase)
                        {
                            ["Range"] = $"bytes={contStart}-{rEnd}"
                        };
                        var upstreamContinuationTask = SendWithPinnedRedirectsAsync(
                            HttpMethod.Get,
                            upstreamUri,
                            registration,
                            customHeaders,
                            contHeaders,
                            ct);

                        long totalReplyLen = rEnd - rStart + 1;
                        var hybridRespHeaders = hasRangeHeader
                            ? BuildFastCachedHeaders(206, "Partial Content", contentTypeOverride, totalReplyLen, $"bytes {rStart}-{rEnd}/{registration.TotalContentLength}")
                            : BuildFastCachedHeaders(200, "OK", contentTypeOverride, totalReplyLen, contentRange: null);
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(hybridRespHeaders), ct).ConfigureAwait(false);

                        int headSliceLen = (int)(hybridHead.Length - rStart);
                        if (registration.OnStreamBytes is { } hybridTap)
                        {
                            try { hybridTap(rStart, hybridHead, (int)rStart, headSliceLen); } catch { }
                        }
                        await WritePossiblyPatchedSliceAsync(stream, hybridHead, (int)rStart, headSliceLen, rStart, registration.BytePatches, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                        RecordBytes(headSliceLen);

                        using var contResult = await upstreamContinuationTask.ConfigureAwait(false);
                        var contResp = contResult.Response;
                        Volatile.Write(ref _lastResolvedUrl, contResult.FinalUri.ToString());
                        Volatile.Write(ref _lastStatusCode, (int)contResp.StatusCode);
                        Volatile.Write(ref _lastError, null);

                        if ((int)contResp.StatusCode is 206 or 200)
                        {
                            await using var contStream = await contResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            if ((int)contResp.StatusCode == 200)
                            {
                                // Servidor ignorou Range: descarta os bytes já enviados da RAM antes de bombear o resto
                                long toSkip = contStart;
                                var discard = new byte[16384];
                                while (toSkip > 0)
                                {
                                    int want = (int)Math.Min(discard.Length, toSkip);
                                    int got = await contStream.ReadAsync(discard.AsMemory(0, want), ct).ConfigureAwait(false);
                                    if (got <= 0) break;
                                    toSkip -= got;
                                }
                            }
                            await PumpWithReadAheadAsync(contStream, stream, contStart, registration.OnStreamBytes, registration.BytePatches, ct).ConfigureAwait(false);
                            await stream.FlushAsync(ct).ConfigureAwait(false);
                        }
                        return;
                    }
                }
            }

            using var upstreamResult = await SendWithPinnedRedirectsAsync(
                method,
                upstreamUri,
                isSubRequest ? null : registration,
                customHeaders,
                request.Value.Headers,
                ct).ConfigureAwait(false);

            var response = upstreamResult.Response;
            var finalUri = upstreamResult.FinalUri;

            Volatile.Write(ref _lastResolvedUrl, finalUri.ToString());
            Volatile.Write(ref _lastStatusCode, (int)response.StatusCode);
            Volatile.Write(ref _lastError, null);

            bool isPlaylist = method == HttpMethod.Get &&
                              (int)response.StatusCode is >= 200 and < 300 &&
                              IsHlsPlaylist(finalUri, response);

            if (isPlaylist)
            {
                var playlistText = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var rewritten = RewriteHlsPlaylist(playlistText, finalUri, token);
                var payload = Encoding.UTF8.GetBytes(rewritten);

                var sb = new StringBuilder();
                sb.Append($"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase ?? "OK"}\r\n");
                sb.Append("Content-Type: application/vnd.nuvio.mpegurl; charset=utf-8\r\n");
                sb.Append($"Content-Length: {payload.Length}\r\n");
                sb.Append("Cache-Control: no-cache\r\n");
                sb.Append("Connection: close\r\n\r\n");

                var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
                await stream.WriteAsync(payload, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                RecordBytes(payload.Length);
                return;
            }

            var headerText = BuildResponseHeaders(response, contentTypeOverride);
            var responseHeaderBytes = Encoding.ASCII.GetBytes(headerText);
            await stream.WriteAsync(responseHeaderBytes, ct).ConfigureAwait(false);

            if (method == HttpMethod.Head)
            {
                await stream.FlushAsync(ct).ConfigureAwait(false);
                return;
            }

            long startByteOffset = response.Content.Headers.ContentRange?.From ?? 0L;
            var byteTap = isSubRequest ? null : registration.OnStreamBytes;
            var bytePatches = isSubRequest ? null : registration.BytePatches;
            await using var upstreamStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await PumpWithReadAheadAsync(upstreamStream, stream, startByteOffset, byteTap, bytePatches, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown or client seek abort.
        }
        catch (IOException)
        {
            // Expected when player closes socket during seek/stop.
        }
        catch (SocketException)
        {
            // Expected on client disconnect.
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastError, ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRequests);
        }
    }

    private static async Task WritePossiblyPatchedSliceAsync(
        Stream clientStream,
        byte[] source,
        int offset,
        int length,
        long fileStartOffset,
        BytePatch[]? patches,
        CancellationToken ct)
    {
        if (patches is not { Length: > 0 } || length <= 0)
        {
            await clientStream.WriteAsync(source.AsMemory(offset, length), ct).ConfigureAwait(false);
            return;
        }

        long fileEndExclusive = fileStartOffset + length;
        bool overlaps = false;
        for (int i = 0; i < patches.Length; i++)
        {
            long p = patches[i].Offset;
            if (p >= fileStartOffset && p < fileEndExclusive)
            {
                overlaps = true;
                break;
            }
        }

        if (!overlaps)
        {
            await clientStream.WriteAsync(source.AsMemory(offset, length), ct).ConfigureAwait(false);
            return;
        }

        var copy = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Buffer.BlockCopy(source, offset, copy, 0, length);
            ApplyBytePatchesInPlace(copy, 0, length, fileStartOffset, patches);
            await clientStream.WriteAsync(copy.AsMemory(0, length), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    private static void ApplyBytePatchesInPlace(
        byte[] buffer,
        int offset,
        int length,
        long fileStartOffset,
        BytePatch[]? patches)
    {
        if (patches is not { Length: > 0 } || length <= 0) return;
        long fileEndExclusive = fileStartOffset + length;
        for (int i = 0; i < patches.Length; i++)
        {
            long p = patches[i].Offset;
            if (p >= fileStartOffset && p < fileEndExclusive)
            {
                buffer[offset + (int)(p - fileStartOffset)] = patches[i].Value;
            }
        }
    }

    /// <summary>
    /// Pipeline assíncrono de leitura antecipada (2 MB = 8 blocos de 256 KB por conexão via ArrayPool):
    /// lê da CDN/Debrid em paralelo enquanto entrega ao socket da TV, reduzindo micro-engasgos em 4K Remux
    /// sem bloquear seeks concorrentes (Range 206) e devolvendo todos os buffers ao pool no cancelamento.
    /// </summary>
    private async Task PumpWithReadAheadAsync(
        Stream upstreamStream,
        Stream clientStream,
        long startByteOffset,
        Action<long, byte[], int, int>? onStreamBytes,
        BytePatch[]? bytePatches,
        CancellationToken ct)
    {
        const int chunkSize = 262_144; // 256 KB
        const int maxBufferedChunks = 8; // 2 MB por stream ativo

        var channel = Channel.CreateBounded<(byte[] Buffer, int Length)>(new BoundedChannelOptions(maxBufferedChunks)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pipeCt = linkedCts.Token;

        var producer = Task.Run(async () =>
        {
            try
            {
                while (!pipeCt.IsCancellationRequested)
                {
                    var buf = ArrayPool<byte>.Shared.Rent(chunkSize);
                    int read;
                    try
                    {
                        read = await upstreamStream.ReadAsync(buf.AsMemory(0, chunkSize), pipeCt).ConfigureAwait(false);
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                        throw;
                    }

                    if (read <= 0)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                        break;
                    }

                    try
                    {
                        await channel.Writer.WriteAsync((buf, read), pipeCt).ConfigureAwait(false);
                    }
                    catch
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                        throw;
                    }
                }
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        try
        {
            long currentOffset = startByteOffset;
            await foreach (var (buf, len) in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    // Roda o tap ANTES de enviar para a TV (vê bytes originais do MKV para o libass)
                    // e aplica patches de 1 byte (ex.: TrackType 0x11 -> 0x20) antes do mmplayer da Samsung vê-los.
                    if (onStreamBytes is not null)
                    {
                        try { onStreamBytes(currentOffset, buf, 0, len); } catch { }
                    }
                    ApplyBytePatchesInPlace(buf, 0, len, currentOffset, bytePatches);
                    await clientStream.WriteAsync(buf.AsMemory(0, len), ct).ConfigureAwait(false);
                    RecordBytes(len);
                    currentOffset += len;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
        }
        finally
        {
            linkedCts.Cancel();
            // Drena quaisquer blocos restantes no canal para devolver ao ArrayPool sem vazamento
            while (channel.Reader.TryRead(out var leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }
            try { await producer.ConfigureAwait(false); } catch { /* cancelamento esperado no seek/stop */ }
        }
    }

    private static bool IsAllowedHttpScheme(Uri uri) =>
        uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static bool IsLoopbackOrLinkLocal(Uri uri)
    {
        if (uri.IsLoopback) return true;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(uri.Host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork && bytes[0] == 169 && bytes[1] == 254)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<UpstreamResponseEnvelope> SendWithManualRedirectsAsync(
        HttpMethod method,
        Uri initialUri,
        IReadOnlyDictionary<string, string> customHeaders,
        IReadOnlyDictionary<string, string> incomingHeaders,
        CancellationToken ct)
    {
        if (!IsAllowedHttpScheme(initialUri))
        {
            throw new HttpRequestException($"Blocked unsupported stream URI scheme: {initialUri.Scheme}");
        }

        bool initialIsLocal = IsLoopbackOrLinkLocal(initialUri);
        var currentUri = initialUri;
        for (int hop = 0; hop <= 10; hop++)
        {
            using var req = new HttpRequestMessage(method, currentUri);
            ApplyHeaders(req, customHeaders, incomingHeaders, isSameOrigin: hop == 0 || SameAuthority(initialUri, currentUri));

            var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is not null)
            {
                var nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(currentUri, resp.Headers.Location);
                resp.Dispose();
                if (!IsAllowedHttpScheme(nextUri) || (!initialIsLocal && IsLoopbackOrLinkLocal(nextUri)))
                {
                    throw new HttpRequestException("Blocked unsafe redirect target while resolving stream URL.");
                }
                currentUri = nextUri;
                continue;
            }

            return new UpstreamResponseEnvelope(resp, currentUri);
        }

        throw new HttpRequestException("Too many HTTP redirects while resolving stream URL.");
    }

    private static void ApplyHeaders(
        HttpRequestMessage req,
        IReadOnlyDictionary<string, string> customHeaders,
        IReadOnlyDictionary<string, string> incomingHeaders,
        bool isSameOrigin)
    {
        bool hasCustomUa = false;
        foreach (var kvp in customHeaders)
        {
            if (HopByHopHeaders.Contains(kvp.Key))
            {
                continue;
            }
            if ((kvp.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                 kvp.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) && !isSameOrigin)
            {
                continue;
            }
            if (kvp.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
            {
                hasCustomUa = true;
            }
            req.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
        }

        if (!hasCustomUa)
        {
            req.Headers.TryAddWithoutValidation("User-Agent", "NuvioTV-Tizen/0.1");
        }

        if (incomingHeaders.TryGetValue("Range", out var rangeValue) && !string.IsNullOrWhiteSpace(rangeValue))
        {
            req.Headers.TryAddWithoutValidation("Range", rangeValue);
        }
    }

    private static bool SameAuthority(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    /// <summary>
    /// Redirect Pinning (espelhando RedirectPinningDataSource do Nuvio Android):
    /// usa a URL final da CDN fixada para pular o redirecionador em seeks/ranges subsequentes,
    /// e limpa o pin + refaz a resolução a partir da URL original se a URL assinada expirar (403/404/410/5xx/erro de rede).
    /// </summary>
    private async Task<UpstreamResponseEnvelope> SendWithPinnedRedirectsAsync(
        HttpMethod method,
        Uri targetUri,
        StreamRegistration? registration,
        IReadOnlyDictionary<string, string> customHeaders,
        IReadOnlyDictionary<string, string> incomingHeaders,
        CancellationToken ct)
    {
        var pinned = registration?.PinnedUri;
        if (registration is not null && pinned is not null)
        {
            try
            {
                var pinnedResult = await SendWithManualRedirectsAsync(method, pinned, customHeaders, incomingHeaders, ct).ConfigureAwait(false);
                int status = (int)pinnedResult.Response.StatusCode;
                if (status is not (403 or 404 or 410) && status < 500)
                {
                    MaybePinResolvedUri(registration, pinnedResult.FinalUri);
                    return pinnedResult;
                }
                pinnedResult.Dispose();
                registration.PinnedUri = null;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                registration.PinnedUri = null;
            }
        }

        var fresh = await SendWithManualRedirectsAsync(method, targetUri, customHeaders, incomingHeaders, ct).ConfigureAwait(false);
        if (registration is not null)
        {
            MaybePinResolvedUri(registration, fresh.FinalUri);
        }
        return fresh;
    }

    private static void MaybePinResolvedUri(StreamRegistration reg, Uri resolvedUri)
    {
        if (string.Equals(resolvedUri.AbsoluteUri, reg.OriginalUri.AbsoluteUri, StringComparison.Ordinal))
        {
            return;
        }
        if (reg.HasSensitiveAuthHeaders && !SameAuthority(reg.OriginalUri, resolvedUri))
        {
            return;
        }
        reg.PinnedUri = resolvedUri;
    }

    public bool TryAttachTailCache(string proxyUrl, long startOffset, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl) || bytes is not { Length: > 0 } || startOffset < 0)
        {
            return false;
        }
        if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 && segments[0].Equals("stream", StringComparison.OrdinalIgnoreCase) &&
            _registrations.TryGetValue(segments[1], out var reg))
        {
            reg.TailCache = new TailCacheEntry(startOffset, bytes);
            return true;
        }
        return false;
    }

    private static bool TryParseByteRange(string rawRange, long totalLength, out long start, out long end)
    {
        start = 0;
        end = -1;
        if (totalLength <= 0 || string.IsNullOrWhiteSpace(rawRange) || !rawRange.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var spec = rawRange[6..].Trim();
        if (spec.Contains(','))
        {
            return false;
        }
        int dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }
        if (dash == 0)
        {
            // Suffix range: bytes=-131072
            if (!long.TryParse(spec[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
            {
                return false;
            }
            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
            return true;
        }
        if (!long.TryParse(spec[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out start))
        {
            return false;
        }
        if (dash == spec.Length - 1)
        {
            // Open-ended range: bytes=0-
            end = totalLength - 1;
        }
        else if (!long.TryParse(spec[(dash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out end))
        {
            return false;
        }
        if (start < 0 || end < start || start >= totalLength)
        {
            return false;
        }
        if (end >= totalLength)
        {
            end = totalLength - 1;
        }
        return true;
    }

    private static string BuildFastCachedHeaders(int statusCode, string reason, string? contentTypeOverride, long contentLength, string? contentRange)
    {
        var sb = new StringBuilder(256);
        sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
        sb.Append($"Content-Type: {(string.IsNullOrWhiteSpace(contentTypeOverride) ? "video/x-matroska" : contentTypeOverride)}\r\n");
        sb.Append($"Content-Length: {contentLength.ToString(CultureInfo.InvariantCulture)}\r\n");
        if (!string.IsNullOrWhiteSpace(contentRange))
        {
            sb.Append($"Content-Range: {contentRange}\r\n");
        }
        sb.Append("Accept-Ranges: bytes\r\n");
        sb.Append("transferMode.dlna.org: Streaming\r\n");
        sb.Append("contentFeatures.dlna.org: DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n");
        sb.Append("Connection: close\r\n\r\n");
        return sb.ToString();
    }

    private bool TryServeInlineTarget(string target, out InlineContentEntry entry)
    {
        entry = null!;
        var qIdx = target.IndexOf('?');
        var path = qIdx >= 0 ? target[..qIdx] : target;
        if (!path.StartsWith("/inline/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var rest = path["/inline/".Length..];
        var slashIdx = rest.IndexOf('/');
        var token = slashIdx >= 0 ? rest[..slashIdx] : rest;
        if (string.IsNullOrWhiteSpace(token)) return false;
        return _inlineEntries.TryGetValue(token, out entry!);
    }

    private bool TryResolveTarget(
        string target,
        out string token,
        out Uri upstreamUri,
        out StreamRegistration registration,
        out bool isSubRequest)
    {
        token = string.Empty;
        upstreamUri = null!;
        registration = null!;
        isSubRequest = false;

        var qIdx = target.IndexOf('?');
        var path = qIdx >= 0 ? target[..qIdx] : target;
        var query = qIdx >= 0 ? target[(qIdx + 1)..] : string.Empty;

        const string prefix = "/stream/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = path[prefix.Length..];
        var slashIdx = rest.IndexOf('/');
        token = slashIdx >= 0 ? rest[..slashIdx] : rest;
        var subPath = slashIdx >= 0 ? rest[(slashIdx + 1)..] : string.Empty;

        if (!_registrations.TryGetValue(token, out var reg))
        {
            return false;
        }

        registration = reg;
        if (subPath.Equals("sub", StringComparison.Ordinal))
        {
            isSubRequest = true;
            var encoded = ExtractQueryParam(query, "u");
            if (encoded is null)
            {
                return false;
            }
            try
            {
                var decoded = Encoding.UTF8.GetString(Base64UrlDecode(encoded));
                if (!Uri.TryCreate(decoded, UriKind.Absolute, out var parsed) ||
                    (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                {
                    return false;
                }
                upstreamUri = parsed;
                return true;
            }
            catch
            {
                return false;
            }
        }

        upstreamUri = reg.OriginalUri;
        return true;
    }

    private string RewriteHlsPlaylist(string playlist, Uri baseUri, string token)
    {
        var lines = playlist.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder(playlist.Length + 256);

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                sb.Append('\n');
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                var rewrittenTag = HlsUriAttributeRegex.Replace(trimmed, m =>
                {
                    var rawUri = m.Groups["uri"].Value;
                    var proxied = MakeProxySubUrl(baseUri, rawUri, token);
                    return $"URI=\"{proxied}\"";
                });
                sb.Append(rewrittenTag).Append('\n');
            }
            else
            {
                sb.Append(MakeProxySubUrl(baseUri, trimmed, token)).Append('\n');
            }
        }

        return sb.ToString();
    }

    private string MakeProxySubUrl(Uri baseUri, string rawRef, string token)
    {
        if (!Uri.TryCreate(baseUri, rawRef, out var resolved))
        {
            return rawRef;
        }
        var b64 = Base64UrlEncode(Encoding.UTF8.GetBytes(resolved.ToString()));
        return $"{BaseUrl}/stream/{token}/sub?u={b64}";
    }

    private static bool IsHlsPlaylist(Uri finalUri, HttpResponseMessage response)
    {
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrEmpty(contentType) &&
            (contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
             contentType.Contains("m3u8", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return finalUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildResponseHeaders(HttpResponseMessage response, string? contentTypeOverride)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase ?? "OK"}\r\n");

        var upstreamMediaType = response.Content.Headers.ContentType?.MediaType;
        bool isGenericOctet = string.IsNullOrWhiteSpace(upstreamMediaType) ||
            upstreamMediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
            upstreamMediaType.Equals("binary/octet-stream", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(contentTypeOverride) && isGenericOctet)
        {
            sb.Append($"Content-Type: {contentTypeOverride}\r\n");
        }
        else if (response.Content.Headers.ContentType is { } ctHeader)
        {
            sb.Append($"Content-Type: {ctHeader}\r\n");
        }
        else
        {
            sb.Append("Content-Type: video/x-matroska\r\n");
        }

        if (response.Content.Headers.ContentLength is { } contentLen)
        {
            sb.Append($"Content-Length: {contentLen.ToString(CultureInfo.InvariantCulture)}\r\n");
        }

        if (response.Content.Headers.ContentRange is { } contentRange)
        {
            sb.Append($"Content-Range: {contentRange}\r\n");
        }

        sb.Append("Accept-Ranges: bytes\r\n");
        sb.Append("transferMode.dlna.org: Streaming\r\n");
        sb.Append("contentFeatures.dlna.org: DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n");
        sb.Append("Connection: close\r\n\r\n");
        return sb.ToString();
    }

    private static async Task WriteSimpleErrorAsync(Stream stream, int code, string reason, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes($"{code} {reason}\n");
        var headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
    }

    private void RecordBytes(int byteCount)
    {
        Interlocked.Add(ref _bytesTransferred, byteCount);
        long totalWindow = Interlocked.Add(ref _windowBytes, byteCount);
        long now = Environment.TickCount64;
        Volatile.Write(ref _lastByteTicks, now);

        if (now - Volatile.Read(ref _windowStartTicks) < 500)
        {
            return;
        }

        lock (_rateLock)
        {
            long elapsed = now - _windowStartTicks;
            if (elapsed >= 500)
            {
                long captured = Interlocked.Exchange(ref _windowBytes, 0);
                _lastMbps = (captured * 8.0) / (elapsed * 1000.0);
                _windowStartTicks = now;
            }
        }
    }

    private static async Task<ParsedHttpRequest?> ReadHttpRequestHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16384];
        int totalRead = 0;
        int headerEnd = -1;

        while (totalRead < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            totalRead += n;
            headerEnd = FindHeaderEnd(buffer, totalRead);
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return null;
        }

        var headerStr = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerStr.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        var parts = lines[0].Split(' ', 3);
        if (parts.Length < 2)
        {
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        return new ParsedHttpRequest(parts[0], parts[1], headers);
    }

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static string? ExtractQueryParam(string query, string key)
    {
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0 && pair[..idx].Equals(key, StringComparison.Ordinal))
            {
                return pair[(idx + 1)..];
            }
        }
        return null;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
        }
        return Convert.FromBase64String(padded);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _cts.Cancel();
        try { _listener?.Stop(); } catch { /* ignore */ }
        _httpClient.Dispose();
        _cts.Dispose();
    }

    private readonly record struct ParsedHttpRequest(string Method, string Target, Dictionary<string, string> Headers);

    private sealed record UpstreamResponseEnvelope(HttpResponseMessage Response, Uri FinalUri) : IDisposable
    {
        public void Dispose() => Response.Dispose();
    }
}
