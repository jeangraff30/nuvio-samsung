using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Server;

public sealed class LanControlCallbacks
{
    public Func<LanConfigSnapshot>? GetConfig { get; init; }
    public Func<Task<DeviceLoginSession?>>? StartTvLoginAsync { get; init; }
    public Func<Task<string?>>? SyncNowAsync { get; init; }
    public Func<string, Task<string?>>? AddAddonAsync { get; init; }
    public Func<string, Task>? RemoveAddonAsync { get; init; }
    public Action<string>? SearchRequested { get; init; }
}

public sealed record LanServerStateSnapshot(
    bool IsRunning,
    string BaseUrl,
    string AccessPin,
    DateTimeOffset? ExpiresAtUtc)
{
    public string FormattedPin =>
        AccessPin.Length == 6 ? $"{AccessPin[..3]} {AccessPin[3..]}" : AccessPin;

    public int RemainingSeconds =>
        IsRunning && ExpiresAtUtc is { } exp
            ? Math.Max(0, (int)Math.Ceiling((exp - DateTimeOffset.UtcNow).TotalSeconds))
            : 0;
}

/// <summary>
/// On-demand, PIN-protected LAN companion &amp; live-diagnostics HTTP server (default port 8787).
/// Security properties:
/// - OFF by default at app startup (zero listening sockets until user enables in Settings -> Diagnostics).
/// - Generates a fresh cryptographic 6-digit PIN on every Start(); required via X-Nuvio-Pin on all /api/* calls.
/// - Constant-time PIN verification + brute-force lockout (5 failures -> 60s lockout).
/// - Strict Host validation (blocks DNS rebinding) and Origin/Sec-Fetch-Site validation (blocks CSRF).
/// - Least-privilege surface: no remote playback injection, no remote backend override, no plaintext passwords/Debrid keys, no remote logout.
/// - Automatic session timeout (default 10 minutes) that closes the socket and clears the PIN.
/// </summary>
public sealed class LanControlServer : IDisposable
{
    public static readonly TimeSpan DefaultSessionTimeout = TimeSpan.FromMinutes(10);
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxFailedPinAttempts = 5;
    private static readonly TimeSpan PinLockoutDuration = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly object _gate = new();
    private readonly Func<LanStatusResponse> _statusProvider;
    private readonly LanControlCallbacks _callbacks;
    private readonly int _requestedPort;
    private readonly TimeSpan _sessionTimeout;

    private TcpListener? _listener;
    private CancellationTokenSource? _sessionCts;
    private Timer? _expiryTimer;
    private int _disposed;

    private int _failedPinAttempts;
    private DateTimeOffset _lockoutUntilUtc = DateTimeOffset.MinValue;

    public bool IsRunning { get; private set; }
    public int Port { get; private set; }
    public string LanAddress { get; private set; } = "127.0.0.1";
    public string AccessPin { get; private set; } = string.Empty;
    public DateTimeOffset? ExpiresAtUtc { get; private set; }
    public string BaseUrl => IsRunning && Port > 0 ? $"http://{LanAddress}:{Port}" : string.Empty;

    public event Action<LanServerStateSnapshot>? StateChanged;

    public LanControlServer(
        Func<LanStatusResponse> statusProvider,
        int port = 8787,
        LanControlCallbacks? callbacks = null,
        TimeSpan? sessionTimeout = null)
    {
        _statusProvider = statusProvider;
        _requestedPort = port;
        _callbacks = callbacks ?? new LanControlCallbacks();
        _sessionTimeout = sessionTimeout is { } t && t > TimeSpan.Zero ? t : DefaultSessionTimeout;
    }

    public LanServerStateSnapshot GetStateSnapshot()
    {
        lock (_gate)
        {
            return new LanServerStateSnapshot(IsRunning, BaseUrl, AccessPin, ExpiresAtUtc);
        }
    }

    public void Start()
    {
        LanServerStateSnapshot snapshot;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || IsRunning)
            {
                return;
            }

            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Any, _requestedPort);
                listener.Start(32);
            }
            catch (SocketException) when (_requestedPort != 0)
            {
                listener = new TcpListener(IPAddress.Any, 0);
                listener.Start(32);
            }

            var cts = new CancellationTokenSource();
            _listener = listener;
            _sessionCts = cts;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            LanAddress = GetLocalLanIpAddress();
            AccessPin = RandomNumberGenerator.GetInt32(100_000, 1_000_000).ToString("D6");
            ExpiresAtUtc = DateTimeOffset.UtcNow.Add(_sessionTimeout);
            _failedPinAttempts = 0;
            _lockoutUntilUtc = DateTimeOffset.MinValue;
            IsRunning = true;

            _expiryTimer?.Dispose();
            _expiryTimer = new Timer(_ => Stop(), null, _sessionTimeout, Timeout.InfiniteTimeSpan);

            snapshot = new LanServerStateSnapshot(true, BaseUrl, AccessPin, ExpiresAtUtc);
            _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        }

        NuvioDiagnosticsLog.Write("LAN", $"Servidor temporário ativado em {snapshot.BaseUrl} (expira em {(int)_sessionTimeout.TotalMinutes} min)");
        StateChanged?.Invoke(snapshot);
    }

    public void Stop()
    {
        LanServerStateSnapshot? snapshot = null;
        TcpListener? listenerToStop;
        CancellationTokenSource? ctsToCancel;
        Timer? timerToDispose;

        lock (_gate)
        {
            if (!IsRunning && _listener is null)
            {
                return;
            }

            IsRunning = false;
            Port = 0;
            AccessPin = string.Empty;
            ExpiresAtUtc = null;
            _failedPinAttempts = 0;
            _lockoutUntilUtc = DateTimeOffset.MinValue;

            listenerToStop = _listener;
            _listener = null;
            ctsToCancel = _sessionCts;
            _sessionCts = null;
            timerToDispose = _expiryTimer;
            _expiryTimer = null;

            snapshot = new LanServerStateSnapshot(false, string.Empty, string.Empty, null);
        }

        try { timerToDispose?.Dispose(); } catch { }
        try { ctsToCancel?.Cancel(); } catch { }
        try { listenerToStop?.Stop(); } catch { }
        try { ctsToCancel?.Dispose(); } catch { }

        NuvioDiagnosticsLog.Write("LAN", "Servidor temporário desativado (porta fechada)");
        if (snapshot is not null)
        {
            StateChanged?.Invoke(snapshot);
        }
    }

    public static string GetLocalLanIpAddress()
    {
        try
        {
            var candidates = new List<(int Score, string Ip)>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var props = ni.GetIPProperties();
                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(addr.Address))
                    {
                        continue;
                    }

                    var ipStr = addr.Address.ToString();
                    int score = ipStr.StartsWith("192.168.", StringComparison.Ordinal) ? 3
                        : ipStr.StartsWith("10.", StringComparison.Ordinal) ? 2
                        : ipStr.StartsWith("172.", StringComparison.Ordinal) ? 1
                        : 0;
                    candidates.Add((score, ipStr));
                }
            }

            if (candidates.Count > 0)
            {
                return candidates.OrderByDescending(c => c.Score).First().Ip;
            }
        }
        catch
        {
            // Ignore interface enumeration issues.
        }

        return "127.0.0.1";
    }

    public static string MaskSensitiveUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return rawUrl;
        }

        var path = uri.AbsolutePath;
        bool endsWithManifest = path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        // Mask long config/token segments common in Torrentio/AIOStreams/Debrid addon URLs
        for (int i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            bool isManifest = seg.Equals("manifest.json", StringComparison.OrdinalIgnoreCase);
            bool looksSensitive = !isManifest &&
                (seg.Length >= 20 || seg.Contains('=') || seg.Contains('|') || seg.Contains('%'));
            if (looksSensitive)
            {
                segments[i] = "***";
            }
        }

        var safePath = segments.Length > 0 ? "/" + string.Join("/", segments) : (endsWithManifest ? "/manifest.json" : string.Empty);
        var hostPort = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var querySuffix = string.IsNullOrEmpty(uri.Query) ? string.Empty : "?***";
        return $"{uri.Scheme}://{hostPort}{safePath}{querySuffix}";
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch
            {
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var _ = client;
            client.ReceiveTimeout = 15_000;
            client.SendTimeout = 15_000;
            await using var stream = client.GetStream();

            var req = await ReadRequestAsync(stream, ct).ConfigureAwait(false);
            if (req is null)
            {
                return;
            }

            // 1. Anti-DNS-Rebinding: reject unknown Host headers
            if (!IsAllowedHostHeader(req.Value.Headers))
            {
                await WriteJsonErrorAsync(stream, 403, "Host não autorizado", ct).ConfigureAwait(false);
                return;
            }

            var method = req.Value.Method.ToUpperInvariant();
            var targetParts = req.Value.Target.Split('?', 2);
            var path = targetParts[0];
            var queryStr = targetParts.Length > 1 ? targetParts[1] : string.Empty;

            // 2. Anti-CSRF: reject cross-site fetches and mismatched Origin on state-changing requests
            if (!IsSameOriginRequest(method, req.Value.Headers))
            {
                await WriteJsonErrorAsync(stream, 403, "Origem cross-site bloqueada", ct).ConfigureAwait(false);
                return;
            }

            // Static HTML shells (contain zero secrets; prompt user for the 6-digit PIN displayed on TV)
            if (method == "GET" && path == "/")
            {
                await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", MobilePageHtml, ct).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/logs")
            {
                await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", LogsViewerHtml, ct).ConfigureAwait(false);
                return;
            }

            // 3. Mandatory 6-digit PIN verification for ALL /api/* endpoints
            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                var pinCheck = ValidatePinHeader(req.Value.Headers);
                if (pinCheck == PinCheckResult.LockedOut)
                {
                    await WriteJsonErrorAsync(stream, 429, "Muitas tentativas incorretas. Aguarde 60s.", ct).ConfigureAwait(false);
                    return;
                }
                if (pinCheck != PinCheckResult.Valid)
                {
                    await WriteJsonErrorAsync(stream, 401, "PIN inválido ou ausente", ct).ConfigureAwait(false);
                    return;
                }
            }

            if (method == "POST" && path == "/api/auth/verify")
            {
                var state = GetStateSnapshot();
                var payload = JsonSerializer.Serialize(new { ok = true, expiresInSeconds = state.RemainingSeconds }, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", payload, ct).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/api/logs")
            {
                string? tag = null;
                int limit = 250;
                foreach (var pair in queryStr.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2)
                    {
                        var k = Uri.UnescapeDataString(kv[0]);
                        var v = Uri.UnescapeDataString(kv[1]);
                        if (k.Equals("tag", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v)) tag = v;
                        else if (k.Equals("limit", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out var n)) limit = Math.Clamp(n, 1, 500);
                    }
                }
                var entries = NuvioDiagnosticsLog.GetSnapshot(limit, tag);
                var json = JsonSerializer.Serialize(new { count = entries.Count, entries }, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/api/logs/download")
            {
                var logText = NuvioDiagnosticsLog.BuildDownloadableLogText();
                var fileName = $"nuvio-tv-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
                await WriteResponseAsync(
                    stream,
                    200,
                    "OK",
                    "text/plain; charset=utf-8",
                    logText,
                    ct,
                    extraHeaders: $"Content-Disposition: attachment; filename=\"{fileName}\"\r\n").ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/logs/clear")
            {
                NuvioDiagnosticsLog.Clear();
                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/api/status")
            {
                var json = JsonSerializer.Serialize(_statusProvider(), JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/api/config")
            {
                var rawCfg = _callbacks.GetConfig?.Invoke() ?? new LanConfigSnapshot();
                var redactedCfg = rawCfg with
                {
                    AddonUrls = rawCfg.AddonUrls.Select(MaskSensitiveUrl).ToList()
                };
                var json = JsonSerializer.Serialize(redactedCfg, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/nuvio/login/start")
            {
                if (_callbacks.StartTvLoginAsync is null)
                {
                    await WriteJsonErrorAsync(stream, 501, "Login TV não configurado", ct).ConfigureAwait(false);
                    return;
                }

                var session = await _callbacks.StartTvLoginAsync().ConfigureAwait(false);
                if (session is null)
                {
                    await WriteJsonErrorAsync(stream, 400, "Falha ao iniciar Login TV", ct).ConfigureAwait(false);
                    return;
                }

                var payload = JsonSerializer.Serialize(new { ok = true, session }, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", payload, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/nuvio/sync")
            {
                if (_callbacks.SyncNowAsync is null)
                {
                    await WriteJsonErrorAsync(stream, 501, "Sync não configurado", ct).ConfigureAwait(false);
                    return;
                }

                var err = await _callbacks.SyncNowAsync().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(err))
                {
                    await WriteJsonErrorAsync(stream, 400, err, ct).ConfigureAwait(false);
                    return;
                }

                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/addons/add")
            {
                if (_callbacks.AddAddonAsync is null)
                {
                    await WriteJsonErrorAsync(stream, 501, "Addons não configurado", ct).ConfigureAwait(false);
                    return;
                }

                var obj = JsonNode.Parse(req.Value.Body)?.AsObject();
                var addonUrl = obj?["url"]?.GetValue<string>() ?? string.Empty;
                var err = await _callbacks.AddAddonAsync(addonUrl).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(err))
                {
                    await WriteJsonErrorAsync(stream, 400, err, ct).ConfigureAwait(false);
                    return;
                }

                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/addons/remove")
            {
                if (_callbacks.RemoveAddonAsync is null)
                {
                    await WriteJsonErrorAsync(stream, 501, "Addons não configurado", ct).ConfigureAwait(false);
                    return;
                }

                var obj = JsonNode.Parse(req.Value.Body)?.AsObject();
                var addonUrl = obj?["url"]?.GetValue<string>() ?? string.Empty;
                await _callbacks.RemoveAddonAsync(addonUrl).ConfigureAwait(false);
                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/search")
            {
                var obj = JsonNode.Parse(req.Value.Body)?.AsObject();
                var query = (obj?["query"]?.GetValue<string>() ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(query))
                {
                    await WriteJsonErrorAsync(stream, 400, "Digite um título para buscar", ct).ConfigureAwait(false);
                    return;
                }

                _callbacks.SearchRequested?.Invoke(query);
                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            await WriteResponseAsync(stream, 404, "Not Found", "application/json", """{"error":"Not found"}""", ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                if (client.Connected)
                {
                    await using var s = client.GetStream();
                    await WriteJsonErrorAsync(s, 500, ex.Message, ct).ConfigureAwait(false);
                }
            }
            catch { /* ignore */ }
        }
    }

    private enum PinCheckResult { Valid, Invalid, LockedOut }

    private PinCheckResult ValidatePinHeader(Dictionary<string, string> headers)
    {
        lock (_gate)
        {
            if (!IsRunning || string.IsNullOrEmpty(AccessPin))
            {
                return PinCheckResult.Invalid;
            }

            var now = DateTimeOffset.UtcNow;
            if (now < _lockoutUntilUtc)
            {
                return PinCheckResult.LockedOut;
            }

            if (!headers.TryGetValue("X-Nuvio-Pin", out var rawPin) || string.IsNullOrWhiteSpace(rawPin))
            {
                return PinCheckResult.Invalid;
            }

            var provided = rawPin.Trim().Replace(" ", string.Empty, StringComparison.Ordinal);
            var providedBytes = Encoding.UTF8.GetBytes(provided);
            var expectedBytes = Encoding.UTF8.GetBytes(AccessPin);

            bool match = providedBytes.Length == expectedBytes.Length &&
                         CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);

            if (match)
            {
                _failedPinAttempts = 0;
                _lockoutUntilUtc = DateTimeOffset.MinValue;
                return PinCheckResult.Valid;
            }

            _failedPinAttempts++;
            if (_failedPinAttempts >= MaxFailedPinAttempts)
            {
                _lockoutUntilUtc = now.Add(PinLockoutDuration);
                _failedPinAttempts = 0;
                NuvioDiagnosticsLog.Write("LAN", "Bloqueio temporário de 60s por excesso de tentativas de PIN incorreto");
                return PinCheckResult.LockedOut;
            }

            return PinCheckResult.Invalid;
        }
    }

    private bool IsAllowedHostHeader(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Host", out var hostHeader) || string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        string host = hostHeader.Trim();
        int port;
        string lanIp;
        lock (_gate)
        {
            port = Port;
            lanIp = LanAddress;
        }

        bool MatchHost(string expectedHost)
        {
            if (host.Equals($"{expectedHost}:{port}", StringComparison.OrdinalIgnoreCase)) return true;
            if (port == 80 && host.Equals(expectedHost, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        if (MatchHost("127.0.0.1") || MatchHost("localhost") || MatchHost("[::1]") || MatchHost(lanIp))
        {
            return true;
        }

        // Also allow any local IPv4 interface bound on this device (e.g. Wi-Fi + Ethernet simultaneously)
        var colonIdx = host.LastIndexOf(':');
        if (colonIdx > 0 && int.TryParse(host[(colonIdx + 1)..], out var reqPort) && reqPort == port)
        {
            var reqHost = host[..colonIdx];
            if (IPAddress.TryParse(reqHost, out var ip) && IsPrivateLanAddress(ip))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPrivateLanAddress(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168);
    }

    private static bool IsSameOriginRequest(string method, Dictionary<string, string> headers)
    {
        if (headers.TryGetValue("Sec-Fetch-Site", out var fetchSite) &&
            fetchSite.Equals("cross-site", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (headers.TryGetValue("Origin", out var origin) && !string.IsNullOrWhiteSpace(origin))
        {
            if (!headers.TryGetValue("Host", out var host) || string.IsNullOrWhiteSpace(host))
            {
                return false;
            }
            if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var originUri))
            {
                return false;
            }
            var originHostPort = originUri.IsDefaultPort ? originUri.Host : $"{originUri.Host}:{originUri.Port}";
            if (!originHostPort.Equals(host.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static Task WriteJsonOkAsync(Stream stream, CancellationToken ct) =>
        WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", """{"ok":true}""", ct);

    private static Task WriteJsonErrorAsync(Stream stream, int code, string error, CancellationToken ct)
    {
        var reason = code switch
        {
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            429 => "Too Many Requests",
            501 => "Not Implemented",
            _ => "Error"
        };
        var payload = JsonSerializer.Serialize(new { ok = false, error }, JsonOptions);
        return WriteResponseAsync(stream, code, reason, "application/json; charset=utf-8", payload, ct);
    }

    private static async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        CancellationToken ct,
        string? extraHeaders = null)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var headerBytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            (extraHeaders ?? string.Empty) +
            "X-Content-Type-Options: nosniff\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<ParsedLanRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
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
        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var key = lines[i][..colon].Trim();
            var val = lines[i][(colon + 1)..].Trim();
            headers[key] = val;
            if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(val, out contentLength);
            }
        }

        int bodyStart = headerEnd + 4;
        if (contentLength <= 0)
        {
            return new ParsedLanRequest(parts[0], parts[1], string.Empty, headers);
        }

        contentLength = Math.Min(contentLength, MaxBodyBytes);
        var bodyBytes = new byte[contentLength];
        int alreadyHave = Math.Min(totalRead - bodyStart, contentLength);
        if (alreadyHave > 0)
        {
            Buffer.BlockCopy(buffer, bodyStart, bodyBytes, 0, alreadyHave);
        }

        int offset = alreadyHave;
        while (offset < contentLength)
        {
            int n = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }
            offset += n;
        }

        return new ParsedLanRequest(parts[0], parts[1], Encoding.UTF8.GetString(bodyBytes, 0, offset), headers);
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }

    private readonly record struct ParsedLanRequest(
        string Method,
        string Target,
        string Body,
        Dictionary<string, string> Headers);

    private const string MobilePageHtml = """
<!doctype html>
<html lang="pt-BR">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Nuvio TV — Acesso Temporário</title>
  <style>
    :root { --bg:#121318; --card:#1c1d24; --border:#2e3140; --text:#f5f5f7; --muted:#9ea3b0; --accent:#ffffff; --ok:#30d158; --err:#ff453a; }
    * { box-sizing:border-box; }
    body { margin:0; font-family:-apple-system,BlinkMacSystemFont,Segoe UI,Roboto,sans-serif; background:var(--bg); color:var(--text); padding:18px; max-width:740px; margin-inline:auto; }
    h1 { font-size:21px; margin:0 0 4px; }
    .sub { color:var(--muted); font-size:13px; margin:0 0 16px; }
    .card { background:var(--card); border:1px solid var(--border); border-radius:16px; padding:16px; margin-bottom:14px; }
    .tabs { display:flex; gap:8px; margin-bottom:14px; flex-wrap:wrap; }
    .tab { flex:1; min-width:110px; text-align:center; padding:10px 12px; border-radius:12px; background:var(--card); border:1px solid var(--border); color:var(--muted); font-weight:600; font-size:13px; cursor:pointer; }
    .tab.active { background:#fff; color:#111; border-color:#fff; }
    .panel { display:none; }
    .panel.active { display:block; }
    label { display:block; font-size:12px; color:var(--muted); margin:10px 0 4px; font-weight:600; }
    input { width:100%; padding:11px 12px; border-radius:10px; border:1px solid var(--border); background:#111218; color:var(--text); font-size:14px; }
    .pin-input { font-size:24px; letter-spacing:8px; text-align:center; font-weight:700; }
    button { background:#fff; color:#111; border:0; border-radius:10px; padding:10px 15px; font-weight:700; cursor:pointer; font-size:13px; margin-top:10px; margin-right:6px; }
    button.sec { background:#2a2d3a; color:#fff; }
    button.danger { background:#3a1d20; color:#ff9f9a; }
    .msg { font-size:13px; margin-top:8px; color:var(--muted); min-height:18px; }
    .ok { color:var(--ok); }
    .err { color:var(--err); }
    .addon-item { display:flex; align-items:center; justify-content:space-between; gap:10px; padding:9px 10px; background:#14151c; border-radius:10px; margin-top:6px; font-size:12px; word-break:break-all; }
    pre { background:#0d0e14; padding:12px; border-radius:10px; overflow:auto; font-size:12px; max-height:280px; color:#cbd5e1; }
    .hidden { display:none !important; }
  </style>
</head>
<body>
  <h1>Nuvio TV — Painel Temporário</h1>
  <p class="sub">Sessão protegida por PIN · expira automaticamente · <a href="/logs" style="color:#fff">Abrir Logs ao Vivo</a></p>

  <div id="pinGate" class="card">
    <h3 style="margin:0 0 6px">Digite o PIN exibido na TV</h3>
    <p class="sub" style="margin-bottom:10px">Veja o código de 6 dígitos em Ajustes → Diagnóstico Técnico na TV.</p>
    <input id="pinField" class="pin-input" type="tel" maxlength="6" inputmode="numeric" placeholder="000000" />
    <button onclick="unlockPin()">Conectar</button>
    <div id="pinMsg" class="msg"></div>
  </div>

  <div id="mainApp" class="hidden">
    <div class="tabs">
      <div class="tab active" onclick="showTab('addons', this)">Addons</div>
      <div class="tab" onclick="showTab('search', this)">Busca TV</div>
      <div class="tab" onclick="showTab('status', this)">Status &amp; Sync</div>
    </div>

    <div id="tab-addons" class="panel active">
      <div class="card">
        <h3 style="margin:0 0 6px">Adicionar Addon Stremio</h3>
        <label>URL do Manifest</label>
        <input id="addonUrl" placeholder="https://v3-cinemeta.strem.io/manifest.json" />
        <button onclick="addAddon()">Adicionar</button>
        <div id="addonMsg" class="msg"></div>
      </div>
      <div class="card">
        <h3 style="margin:0 0 6px">Addons instalados (URLs mascaradas)</h3>
        <div id="addonList" class="sub">Carregando...</div>
      </div>
    </div>

    <div id="tab-search" class="panel">
      <div class="card">
        <h3 style="margin:0 0 6px">Buscar na TV pelo celular</h3>
        <input id="searchQuery" placeholder="Digite o nome de um filme ou série..." />
        <button onclick="sendSearch()">Buscar na TV</button>
        <div id="searchMsg" class="msg"></div>
      </div>
    </div>

    <div id="tab-status" class="panel">
      <div class="card">
        <h3 style="margin:0 0 6px">Conta &amp; Sincronização</h3>
        <div id="accountSummary" class="sub">Carregando...</div>
        <button class="sec" onclick="syncNow()">Sincronizar Conta Agora</button>
        <button class="sec" onclick="window.location.href='/logs'">Ver Logs ao Vivo</button>
        <button class="danger" onclick="lockPin()">Bloquear Sessão</button>
        <div id="syncMsg" class="msg"></div>
      </div>
      <div class="card">
        <h3 style="margin:0 0 6px">Telemetria</h3>
        <pre id="telemetry">Carregando...</pre>
      </div>
    </div>
  </div>

  <script>
    let pin = sessionStorage.getItem('nuvio_lan_pin') || '';
    let pollTimer = null;

    function showTab(id, el) {
      document.querySelectorAll('.tab').forEach(t => t.classList.remove('active'));
      document.querySelectorAll('.panel').forEach(p => p.classList.remove('active'));
      el.classList.add('active');
      document.getElementById('tab-' + id).classList.add('active');
    }

    function lockPin(reason) {
      pin = '';
      sessionStorage.removeItem('nuvio_lan_pin');
      if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
      document.getElementById('mainApp').classList.add('hidden');
      document.getElementById('pinGate').classList.remove('hidden');
      document.getElementById('pinMsg').textContent = reason || '';
    }

    async function apiFetch(url, opts = {}) {
      const headers = Object.assign({ 'X-Nuvio-Pin': pin }, opts.headers || {});
      const r = await fetch(url, Object.assign({}, opts, { headers }));
      if (r.status === 401 || r.status === 403 || r.status === 429) {
        const data = await r.json().catch(() => ({}));
        lockPin(data.error || 'Sessão expirada ou PIN inválido.');
        return null;
      }
      return r;
    }

    async function unlockPin() {
      const candidate = document.getElementById('pinField').value.replace(/\D/g, '');
      const msg = document.getElementById('pinMsg');
      if (candidate.length !== 6) {
        msg.className = 'msg err';
        msg.textContent = 'Informe os 6 dígitos do PIN exibido na TV.';
        return;
      }
      pin = candidate;
      const r = await fetch('/api/auth/verify', { method: 'POST', headers: { 'X-Nuvio-Pin': pin } });
      const data = await r.json().catch(() => ({}));
      if (!r.ok || !data.ok) {
        pin = '';
        msg.className = 'msg err';
        msg.textContent = data.error || 'PIN incorreto.';
        return;
      }
      sessionStorage.setItem('nuvio_lan_pin', pin);
      msg.textContent = '';
      document.getElementById('pinGate').classList.add('hidden');
      document.getElementById('mainApp').classList.remove('hidden');
      await refreshAll();
      pollTimer = setInterval(refreshAll, 3000);
    }

    async function refreshAll() {
      const [cfgR, stR] = await Promise.all([apiFetch('/api/config'), apiFetch('/api/status')]);
      if (cfgR && cfgR.ok) {
        const cfg = await cfgR.json();
        document.getElementById('accountSummary').textContent =
          cfg.isAuthenticated ? `Conectado: ${cfg.email || 'Conta Nuvio'} · Perfil #${cfg.activeProfileId}` : 'Não conectado (use Código TV no app)';
        const list = document.getElementById('addonList');
        const urls = cfg.addonUrls || [];
        list.innerHTML = urls.length === 0
          ? '<span class="sub">Nenhum addon instalado.</span>'
          : urls.map(u => `<div class="addon-item"><span>${escapeHtml(u)}</span></div>`).join('');
      }
      if (stR && stR.ok) {
        document.getElementById('telemetry').textContent = JSON.stringify(await stR.json(), null, 2);
      }
    }

    async function addAddon() {
      const url = document.getElementById('addonUrl').value.trim();
      const msg = document.getElementById('addonMsg');
      if (!url) return;
      const r = await apiFetch('/api/addons/add', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ url }) });
      if (!r) return;
      const d = await r.json().catch(() => ({}));
      msg.className = d.ok ? 'msg ok' : 'msg err';
      msg.textContent = d.ok ? 'Addon adicionado!' : (d.error || 'Erro ao adicionar');
      if (d.ok) { document.getElementById('addonUrl').value = ''; refreshAll(); }
    }

    async function sendSearch() {
      const query = document.getElementById('searchQuery').value.trim();
      const msg = document.getElementById('searchMsg');
      if (!query) return;
      const r = await apiFetch('/api/search', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ query }) });
      if (!r) return;
      const d = await r.json().catch(() => ({}));
      msg.className = d.ok ? 'msg ok' : 'msg err';
      msg.textContent = d.ok ? 'Busca enviada para a TV!' : (d.error || 'Erro');
    }

    async function syncNow() {
      const msg = document.getElementById('syncMsg');
      const r = await apiFetch('/api/nuvio/sync', { method: 'POST' });
      if (!r) return;
      const d = await r.json().catch(() => ({}));
      msg.className = d.ok ? 'msg ok' : 'msg err';
      msg.textContent = d.ok ? 'Sincronizado!' : (d.error || 'Erro');
      refreshAll();
    }

    function escapeHtml(s) {
      return String(s || '').replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
    }

    if (pin.length === 6) {
      document.getElementById('pinField').value = pin;
      unlockPin();
    }
  </script>
</body>
</html>
""";

    private const string LogsViewerHtml = """
<!doctype html>
<html lang="pt-BR">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Nuvio TV — Logs ao Vivo</title>
  <style>
    body { margin:0; font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; background:#0f1117; color:#e5e7eb; }
    header { position:sticky; top:0; background:#161922; border-bottom:1px solid #262b38; padding:12px 16px; display:flex; flex-wrap:wrap; gap:8px; align-items:center; }
    h1 { font-size:15px; margin:0 12px 0 0; color:#fff; font-family:system-ui,sans-serif; }
    button { background:#232836; color:#e5e7eb; border:1px solid #32394c; border-radius:8px; padding:6px 11px; cursor:pointer; font-size:12px; }
    button.active { background:#fff; color:#111; border-color:#fff; font-weight:600; }
    button.danger { border-color:#7f1d1d; color:#fca5a5; }
    #meta { margin-left:auto; font-size:12px; color:#9ca3af; }
    #pinGate { max-width:380px; margin:64px auto; background:#161922; border:1px solid #262b38; border-radius:14px; padding:20px; font-family:system-ui,sans-serif; }
    #pinField { width:100%; box-sizing:border-box; padding:12px; font-size:24px; letter-spacing:8px; text-align:center; background:#0f1117; color:#fff; border:1px solid #32394c; border-radius:10px; margin:10px 0; }
    #logBox { padding:12px 16px; font-size:12.5px; line-height:1.5; white-space:pre-wrap; word-break:break-word; }
    .row { padding:2px 0; border-bottom:1px solid #171b24; }
    .ts { color:#6b7280; margin-right:8px; }
    .tag { display:inline-block; min-width:58px; font-weight:700; margin-right:8px; }
    .t-IMG { color:#38bdf8; } .t-PLAYER { color:#34d399; } .t-SUB { color:#f59e0b; } .t-CRASH { color:#ef4444; } .t-MEM { color:#22d3ee; } .t-HOME { color:#a78bfa; } .t-SYNC { color:#fbbf24; } .t-KEY { color:#f472b6; } .t-LAN { color:#fb7185; }
    .hidden { display:none !important; }
  </style>
</head>
<body>
  <div id="pinGate">
    <h2 style="margin:0 0 6px; font-size:18px;">Nuvio TV — Logs Protegidos</h2>
    <div style="font-size:13px; color:#9ca3af;">Informe o PIN de 6 dígitos exibido em Ajustes → Diagnóstico na TV:</div>
    <input id="pinField" type="tel" maxlength="6" inputmode="numeric" placeholder="000000" />
    <button class="active" style="width:100%; padding:10px;" onclick="unlockLogs()">Desbloquear Logs</button>
    <div id="pinErr" style="color:#fca5a5; font-size:12px; margin-top:8px;"></div>
  </div>

  <div id="logsShell" class="hidden">
    <header>
      <h1>Nuvio TV Logs</h1>
      <button class="active" onclick="setTag('', this)">ALL</button>
      <button onclick="setTag('SUB', this)">SUB</button>
      <button onclick="setTag('PLAYER', this)">PLAYER</button>
      <button onclick="setTag('CRASH', this)">CRASH</button>
      <button onclick="setTag('IMG', this)">IMG</button>
      <button onclick="setTag('HOME', this)">HOME</button>
      <button onclick="setTag('SYNC', this)">SYNC</button>
      <button id="pauseBtn" onclick="togglePause()">Pausar</button>
      <button onclick="downloadLogs()" style="background:#1d4ed8; color:#fff; border-color:#2563eb; font-weight:600;">Baixar Log (.txt)</button>
      <button class="danger" onclick="clearLogs()">Limpar</button>
      <span id="meta">Conectando...</span>
    </header>
    <div id="logBox"></div>
  </div>

  <script>
    let pin = sessionStorage.getItem('nuvio_lan_pin') || '';
    let activeTag = '';
    let paused = false;
    let timer = null;

    function lockLogs(err) {
      pin = '';
      sessionStorage.removeItem('nuvio_lan_pin');
      if (timer) { clearInterval(timer); timer = null; }
      document.getElementById('logsShell').classList.add('hidden');
      document.getElementById('pinGate').classList.remove('hidden');
      document.getElementById('pinErr').textContent = err || '';
    }

    async function unlockLogs() {
      const candidate = document.getElementById('pinField').value.replace(/\D/g, '');
      if (candidate.length !== 6) {
        document.getElementById('pinErr').textContent = 'Digite os 6 dígitos do PIN.';
        return;
      }
      pin = candidate;
      const r = await fetch('/api/auth/verify', { method: 'POST', headers: { 'X-Nuvio-Pin': pin } });
      const d = await r.json().catch(() => ({}));
      if (!r.ok || !d.ok) {
        pin = '';
        document.getElementById('pinErr').textContent = d.error || 'PIN incorreto.';
        return;
      }
      sessionStorage.setItem('nuvio_lan_pin', pin);
      document.getElementById('pinGate').classList.add('hidden');
      document.getElementById('logsShell').classList.remove('hidden');
      fetchLogs();
      timer = setInterval(fetchLogs, 2000);
    }

    function setTag(t, btn) {
      activeTag = t;
      document.querySelectorAll('header button').forEach(b => b.classList.remove('active'));
      btn.classList.add('active');
      fetchLogs();
    }
    function togglePause() {
      paused = !paused;
      document.getElementById('pauseBtn').textContent = paused ? 'Retomar' : 'Pausar';
    }
    async function clearLogs() {
      const r = await fetch('/api/logs/clear', { method: 'POST', headers: { 'X-Nuvio-Pin': pin } });
      if (r.status === 401 || r.status === 403 || r.status === 429) { lockLogs('Sessão expirada.'); return; }
      fetchLogs();
    }
    async function downloadLogs() {
      if (!pin) return;
      try {
        const r = await fetch('/api/logs/download', { headers: { 'X-Nuvio-Pin': pin } });
        if (r.status === 401 || r.status === 403 || r.status === 429) { lockLogs('Sessão expirada.'); return; }
        if (!r.ok) return;
        const text = await r.text();
        const blob = new Blob([text], { type: 'text/plain;charset=utf-8' });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        const ts = new Date().toISOString().replace(/[:.]/g, '-').slice(0, 19);
        a.href = url;
        a.download = `nuvio-tv-logs-${ts}.txt`;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 3000);
      } catch (e) {
        document.getElementById('meta').textContent = 'Erro ao baixar log';
      }
    }
    async function fetchLogs() {
      if (paused || !pin) return;
      try {
        const q = activeTag ? `?tag=${encodeURIComponent(activeTag)}&limit=300` : '?limit=300';
        const r = await fetch('/api/logs' + q, { headers: { 'X-Nuvio-Pin': pin } });
        if (r.status === 401 || r.status === 403 || r.status === 429) { lockLogs('Sessão expirada ou PIN alterado.'); return; }
        if (!r.ok) return;
        const data = await r.json();
        const box = document.getElementById('logBox');
        const atBottom = (window.innerHeight + window.scrollY) >= (document.body.offsetHeight - 60);
        box.innerHTML = (data.entries || []).map(e =>
          `<div class="row"><span class="ts">${e.timestamp}</span><span class="tag t-${e.tag}">[${e.tag}]</span><span>${escapeHtml(e.message)}</span></div>`
        ).join('');
        document.getElementById('meta').textContent = `${data.count || 0} eventos · auto 2s`;
        if (atBottom) window.scrollTo(0, document.body.scrollHeight);
      } catch (e) {
        document.getElementById('meta').textContent = 'Desconectado (servidor desligado na TV)';
      }
    }
    function escapeHtml(s) {
      return String(s || '').replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
    }

    if (pin.length === 6) {
      document.getElementById('pinField').value = pin;
      unlockLogs();
    }
  </script>
</body>
</html>
""";
}
