using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Server;

public sealed class LanControlCallbacks
{
    public Func<LanConfigSnapshot>? GetConfig { get; init; }
    public Func<string?, string?, string?, Task<string?>>? ConfigureServerAsync { get; init; }
    public Func<Task<DeviceLoginSession?>>? StartTvLoginAsync { get; init; }
    public Func<string, string, Task<string?>>? EmailLoginAsync { get; init; }
    public Func<Task<string?>>? SyncNowAsync { get; init; }
    public Func<Task>? LogoutAsync { get; init; }
    public Func<string, Task<string?>>? AddAddonAsync { get; init; }
    public Func<string, Task>? RemoveAddonAsync { get; init; }
    public Func<string?, string?, string?, Task>? SaveDebridKeysAsync { get; init; }
    public Action<string>? SearchRequested { get; init; }
}

/// <summary>
/// LAN HTTP server (default port 8787) providing mobile remote configuration for
/// Nuvio Supabase login/sync, Stremio addons, Debrid keys, TV search, direct stream testing,
/// and live telemetry.
/// </summary>
public sealed class LanControlServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly Func<LanStatusResponse> _statusProvider;
    private readonly Action<StreamPlaybackRequest> _onPlayRequested;
    private readonly Action<LanCommandRequest> _onCommandRequested;
    private readonly LanControlCallbacks _callbacks;
    private readonly CancellationTokenSource _cts = new();
    private readonly int _requestedPort;

    private TcpListener? _listener;
    private Task? _acceptTask;
    private int _disposed;

    public int Port { get; private set; }
    public string LanAddress { get; private set; } = "127.0.0.1";
    public string BaseUrl => Port > 0 ? $"http://{LanAddress}:{Port}" : string.Empty;

    public LanControlServer(
        Func<LanStatusResponse> statusProvider,
        Action<StreamPlaybackRequest> onPlayRequested,
        Action<LanCommandRequest> onCommandRequested,
        int port = 8787,
        LanControlCallbacks? callbacks = null)
    {
        _statusProvider = statusProvider;
        _onPlayRequested = onPlayRequested;
        _onCommandRequested = onCommandRequested;
        _requestedPort = port;
        _callbacks = callbacks ?? new LanControlCallbacks();
    }

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        try
        {
            _listener = new TcpListener(IPAddress.Any, _requestedPort);
            _listener.Start(32);
        }
        catch (SocketException) when (_requestedPort != 0)
        {
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start(32);
        }

        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        LanAddress = GetLocalLanIpAddress();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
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

            var method = req.Value.Method.ToUpperInvariant();
            var targetParts = req.Value.Target.Split('?', 2);
            var path = targetParts[0];
            var queryStr = targetParts.Length > 1 ? targetParts[1] : string.Empty;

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
                        else if (k.Equals("limit", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out var n)) limit = n;
                    }
                }
                var entries = NuvioDiagnosticsLog.GetSnapshot(limit, tag);
                var json = JsonSerializer.Serialize(new { count = entries.Count, entries }, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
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
                var cfg = _callbacks.GetConfig?.Invoke() ?? new LanConfigSnapshot();
                var json = JsonSerializer.Serialize(cfg, JsonOptions);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/play")
            {
                var playReq = JsonSerializer.Deserialize<StreamPlaybackRequest>(req.Value.Body, JsonOptions);
                if (playReq is null || string.IsNullOrWhiteSpace(playReq.Url))
                {
                    await WriteJsonErrorAsync(stream, 400, "URL obrigatória", ct).ConfigureAwait(false);
                    return;
                }

                _onPlayRequested(playReq);
                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/command")
            {
                var cmdReq = JsonSerializer.Deserialize<LanCommandRequest>(req.Value.Body, JsonOptions);
                if (cmdReq is null || string.IsNullOrWhiteSpace(cmdReq.Command))
                {
                    await WriteJsonErrorAsync(stream, 400, "Comando inválido", ct).ConfigureAwait(false);
                    return;
                }

                _onCommandRequested(cmdReq);
                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/api/nuvio/server")
            {
                if (_callbacks.ConfigureServerAsync is null)
                {
                    await WriteJsonErrorAsync(stream, 501, "Não suportado", ct).ConfigureAwait(false);
                    return;
                }

                var obj = JsonNode.Parse(req.Value.Body)?.AsObject();
                var err = await _callbacks.ConfigureServerAsync(
                    obj?["backendUrl"]?.GetValue<string>(),
                    obj?["publishableKey"]?.GetValue<string>(),
                    obj?["discoveryUrl"]?.GetValue<string>()).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(err))
                {
                    await WriteJsonErrorAsync(stream, 400, err, ct).ConfigureAwait(false);
                    return;
                }

                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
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

            if (method == "POST" && path == "/api/nuvio/login/email")
            {
                if (_callbacks.EmailLoginAsync is null)
                {
                    await WriteJsonErrorAsync(stream, 501, "Login por email não configurado", ct).ConfigureAwait(false);
                    return;
                }

                var obj = JsonNode.Parse(req.Value.Body)?.AsObject();
                var email = obj?["email"]?.GetValue<string>() ?? string.Empty;
                var password = obj?["password"]?.GetValue<string>() ?? string.Empty;
                var err = await _callbacks.EmailLoginAsync(email, password).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(err))
                {
                    await WriteJsonErrorAsync(stream, 400, err, ct).ConfigureAwait(false);
                    return;
                }

                await WriteJsonOkAsync(stream, ct).ConfigureAwait(false);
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

            if (method == "POST" && path == "/api/nuvio/logout")
            {
                if (_callbacks.LogoutAsync is not null)
                {
                    await _callbacks.LogoutAsync().ConfigureAwait(false);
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

            if (method == "POST" && path == "/api/debrid")
            {
                if (_callbacks.SaveDebridKeysAsync is null)
                {
                    await WriteJsonErrorAsync(stream, 501, "Debrid não configurado", ct).ConfigureAwait(false);
                    return;
                }

                var obj = JsonNode.Parse(req.Value.Body)?.AsObject();
                await _callbacks.SaveDebridKeysAsync(
                    obj?["torboxApiKey"]?.GetValue<string>(),
                    obj?["premiumizeApiKey"]?.GetValue<string>(),
                    obj?["realDebridApiKey"]?.GetValue<string>()).ConfigureAwait(false);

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

    private static Task WriteJsonOkAsync(Stream stream, CancellationToken ct) =>
        WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", """{"ok":true}""", ct);

    private static Task WriteJsonErrorAsync(Stream stream, int code, string error, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { ok = false, error }, JsonOptions);
        return WriteResponseAsync(stream, code, code == 400 ? "Bad Request" : "Error", "application/json; charset=utf-8", payload, ct);
    }

    private static async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var headerBytes = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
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

        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0 && lines[i][..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(lines[i][(colon + 1)..].Trim(), out contentLength);
            }
        }

        string body = string.Empty;
        if (contentLength > 0 && contentLength <= 256 * 1024)
        {
            int bodyOffset = headerEnd + 4;
            int alreadyRead = Math.Max(0, totalRead - bodyOffset);
            var bodyBytes = new byte[contentLength];
            int copied = Math.Min(alreadyRead, contentLength);
            if (copied > 0)
            {
                Buffer.BlockCopy(buffer, bodyOffset, bodyBytes, 0, copied);
            }

            while (copied < contentLength)
            {
                int n = await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }
                copied += n;
            }

            body = Encoding.UTF8.GetString(bodyBytes, 0, copied);
        }

        return new ParsedLanRequest(parts[0], parts[1], body);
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
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _cts.Cancel();
        try { _listener?.Stop(); } catch { /* ignore */ }
        _cts.Dispose();
    }

    private readonly record struct ParsedLanRequest(string Method, string Target, string Body);

    private const string MobilePageHtml = """
<!DOCTYPE html>
<html lang="pt-BR">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width,initial-scale=1" />
  <title>Nuvio TV — Painel Tizen 9/10</title>
  <style>
    :root { --bg:#0D0D0F; --card:#161618; --field:#242424; --accent:#38BDF8; --text:#FFF; --muted:#B3B3B3; --ok:#22C55E; --warn:#F59E0B; --err:#EF4444; }
    * { box-sizing:border-box; font-family:-nuvio-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif; }
    body { margin:0; padding:14px; background:var(--bg); color:var(--text); }
    .wrap { max-width:720px; margin:0 auto; display:flex; flex-direction:column; gap:12px; }
    .tabs { display:flex; gap:6px; flex-wrap:wrap; }
    .tab { flex:1; min-width:110px; text-align:center; padding:10px 8px; border-radius:10px; background:#1A1A1E; border:1px solid #2E2E36; color:var(--muted); font-size:13px; font-weight:600; cursor:pointer; }
    .tab.active { background:var(--accent); color:#05131E; border-color:var(--accent); }
    .panel { display:none; flex-direction:column; gap:12px; }
    .panel.active { display:flex; }
    .card { background:var(--card); border:1px solid #2A2A30; border-radius:14px; padding:15px; }
    h1 { margin:0 0 4px; font-size:19px; }
    h2 { margin:0 0 10px; font-size:15px; color:var(--accent); }
    p.sub { margin:0; color:var(--muted); font-size:13px; line-height:1.4; }
    label { display:block; font-size:12px; color:var(--muted); margin:10px 0 4px; }
    input, textarea { width:100%; background:var(--field); color:var(--text); border:1px solid #35353E; border-radius:10px; padding:10px 12px; font-size:14px; }
    textarea { min-height:66px; font-family:monospace; }
    .row { display:flex; gap:8px; flex-wrap:wrap; margin-top:10px; align-items:center; }
    button { background:#2A2A32; color:#fff; border:1px solid #3C3C46; border-radius:10px; padding:10px 14px; font-size:13px; font-weight:600; cursor:pointer; }
    button.primary { background:var(--accent); color:#05131E; border-color:var(--accent); }
    button.danger { background:#3B1618; border-color:var(--err); color:#FCA5A5; }
    .badge { display:inline-block; padding:3px 9px; border-radius:99px; font-size:12px; font-weight:600; background:#24242C; color:var(--muted); }
    .badge.ok { background:#123522; color:#4ADE80; }
    .badge.warn { background:#382609; color:#FBBF24; }
    .tv-code { font-size:28px; font-weight:800; letter-spacing:4px; color:var(--accent); margin:8px 0; }
    .addon-item { display:flex; justify-content:space-between; align-items:center; gap:8px; padding:8px 10px; background:#1F1F24; border-radius:10px; margin-top:6px; font-size:12px; word-break:break-all; }
    pre { margin:0; background:#0A0A0C; padding:12px; border-radius:10px; font-size:12px; overflow:auto; color:#D4D4D8; }
    a.btn-link { display:inline-block; background:var(--ok); color:#04210E; text-decoration:none; padding:10px 14px; border-radius:10px; font-weight:700; font-size:13px; }
  </style>
</head>
<body>
  <div class="wrap">
    <div class="card">
      <h1>Nuvio TV — Controle Tizen 9/10</h1>
      <p class="sub" id="summaryBar">Carregando estado da TV...</p>
    </div>

    <div class="tabs">
      <div class="tab active" onclick="showTab('nuvio', this)">Conta Nuvio</div>
      <div class="tab" onclick="showTab('addons', this)">Addons &amp; Debrid</div>
      <div class="tab" onclick="showTab('search', this)">Buscar</div>
      <div class="tab" onclick="showTab('player', this)">Player &amp; Logs</div>
    </div>

    <div id="tab-nuvio" class="panel active">
      <div class="card">
        <h2>Conectar Conta Nuvio (Sync automático de Addons &amp; Debrid)</h2>
        <div id="accountStatus" class="sub">Verificando...</div>
        <div id="tvLoginBox" style="display:none; margin-top:12px; padding:12px; background:#10141B; border:1px solid #264863; border-radius:12px;">
          <div class="sub">Código para aprovar no navegador:</div>
          <div class="tv-code" id="tvUserCode">----</div>
          <a id="tvLoginLink" class="btn-link" href="#" target="_blank" rel="noopener">Abrir página de login Nuvio</a>
          <div class="sub" id="tvLoginPollMsg" style="margin-top:8px;">Aguardando aprovação...</div>
        </div>
        <div class="row">
          <button class="primary" onclick="startTvLogin()">🔑 Gerar Código Login TV</button>
          <button onclick="syncNow()">🔄 Sincronizar Agora</button>
          <button class="danger" onclick="logoutNuvio()">Sair</button>
        </div>
      </div>

      <div class="card">
        <h2>Ou entrar com Email e Senha</h2>
        <label>Email</label>
        <input id="loginEmail" type="email" placeholder="seu@email.com" />
        <label>Senha</label>
        <input id="loginPassword" type="password" placeholder="••••••••" />
        <div class="row">
          <button class="primary" onclick="loginWithEmail()">Entrar e Sincronizar</button>
        </div>
        <div id="emailLoginMsg" class="sub" style="margin-top:8px;"></div>
      </div>

      <div class="card">
        <h2>Servidor Supabase / Self-Hosted (Opcional)</h2>
        <p class="sub">Se usar servidor próprio Nuvio, informe o domínio de discovery (<code>/.well-known/nuvio</code>) ou URL + Key.</p>
        <label>Domínio Self-Hosted (Discovery)</label>
        <input id="discoveryUrl" placeholder="https://seu-nuvio.exemplo.com" />
        <label>Ou URL Supabase Manual</label>
        <input id="backendUrl" placeholder="https://xxxx.supabase.co" />
        <label>Anon / Publishable Key</label>
        <input id="publishableKey" placeholder="eyJ..." />
        <div class="row">
          <button onclick="saveServer()">Salvar Servidor</button>
        </div>
        <div id="serverMsg" class="sub" style="margin-top:8px;"></div>
      </div>
    </div>

    <div id="tab-addons" class="panel">
      <div class="card">
        <h2>Addons Stremio Instalados</h2>
        <label>Adicionar URL do Addon (manifest.json)</label>
        <input id="addonUrlInput" placeholder="https://torrentio.strem.fun/.../manifest.json" />
        <div class="row">
          <button class="primary" onclick="addAddon()">+ Adicionar Addon</button>
        </div>
        <div id="addonMsg" class="sub" style="margin-top:8px;"></div>
        <div id="addonList" style="margin-top:10px;"></div>
      </div>

      <div class="card">
        <h2>Chaves Debrid Diretas (Opcional — além do Sync)</h2>
        <p class="sub">Se seus addons retornarem <code>infoHash</code> / <code>clientResolve</code>, configure sua API key abaixo.</p>
        <label>TorBox API Key <span id="tbBadge" class="badge">...</span></label>
        <input id="torboxKey" type="password" placeholder="Deixe vazio para manter atual" />
        <label>Premiumize API Key <span id="pmBadge" class="badge">...</span></label>
        <input id="premiumizeKey" type="password" placeholder="Deixe vazio para manter atual" />
        <label>Real-Debrid API Key <span id="rdBadge" class="badge">...</span></label>
        <input id="realDebridKey" type="password" placeholder="Deixe vazio para manter atual" />
        <div class="row">
          <button class="primary" onclick="saveDebrid()">Salvar Chaves Debrid</button>
        </div>
        <div id="debridMsg" class="sub" style="margin-top:8px;"></div>
      </div>
    </div>

    <div id="tab-search" class="panel">
      <div class="card">
        <h2>Buscar Filmes &amp; Séries na TV</h2>
        <label>Nome do filme ou série</label>
        <input id="searchQuery" placeholder="Ex: Interstellar, Breaking Bad..." />
        <div class="row">
          <button class="primary" onclick="sendSearch()">🔍 Buscar na TV</button>
        </div>
        <div id="searchMsg" class="sub" style="margin-top:8px;"></div>
      </div>
    </div>

    <div id="tab-player" class="panel">
      <div class="card">
        <h2>Testar URL Direta de Vídeo</h2>
        <label>Título</label>
        <input id="title" value="Teste Direto" />
        <label>URL (MKV / MP4 / HLS .m3u8)</label>
        <input id="url" placeholder="https://..." />
        <label>Headers (1 por linha: Chave: Valor)</label>
        <textarea id="headers" placeholder="User-Agent: NuvioTV/1.0"></textarea>
        <label>URL Legenda .srt / .vtt (opcional)</label>
        <input id="subtitleUrl" placeholder="https://.../legenda.srt" />
        <div class="row">
          <button class="primary" onclick="sendPlay()">▶ Reproduzir</button>
          <button onclick="cmd('toggle_pause')">⏯ Play/Pause</button>
          <button onclick="cmd('cycle_audio')">🔊 Áudio</button>
          <button onclick="cmd('cycle_subtitle')">💬 Legenda</button>
          <button onclick="cmd('cycle_aspect')">📐 Aspect</button>
          <button onclick="cmd('toggle_blur')">🌫 Blur DALi</button>
          <button class="danger" onclick="cmd('stop')">⏹ Parar</button>
        </div>
        <div id="playMsg" class="sub" style="margin-top:8px;"></div>
      </div>

      <div class="card">
        <h2>Telemetria ao Vivo</h2>
        <pre id="telemetry">Carregando...</pre>
      </div>
    </div>
  </div>

  <script>
    function showTab(name, el) {
      document.querySelectorAll('.tab').forEach(t => t.classList.remove('active'));
      document.querySelectorAll('.panel').forEach(p => p.classList.remove('active'));
      el.classList.add('active');
      document.getElementById('tab-' + name).classList.add('active');
    }

    async function postJson(url, body) {
      const r = await fetch(url, { method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(body || {}) });
      return await r.json();
    }

    async function refreshConfig() {
      try {
        const r = await fetch('/api/config');
        if (!r.ok) return;
        const c = await r.json();
        const srvOk = c.backendUrl && c.hasPublishableKey;
        const authTxt = c.isAuthenticated ? `Conectado: ${c.email || 'Conta Nuvio'}` : 'Não logado';
        document.getElementById('summaryBar').innerHTML =
          `<span class="badge ${srvOk ? 'ok' : 'warn'}">${srvOk ? 'Supabase OK' : 'Sem Key Supabase'}</span> ` +
          `<span class="badge ${c.isAuthenticated ? 'ok' : ''}">${authTxt}</span> ` +
          `<span class="badge">${(c.addonUrls || []).length} addons</span>`;

        document.getElementById('accountStatus').textContent =
          `Servidor: ${c.backendUrl || '(não configurado)'} | Conta: ${authTxt} | Perfil ativo: #${c.activeProfileId}`;

        const box = document.getElementById('tvLoginBox');
        if (c.pendingTvLogin && !c.isAuthenticated) {
          box.style.display = 'block';
          document.getElementById('tvUserCode').textContent = c.pendingTvLogin.userCode;
          const lnk = document.getElementById('tvLoginLink');
          lnk.href = c.pendingTvLogin.verificationUriComplete;
          lnk.textContent = 'Abrir ' + c.pendingTvLogin.verificationUriComplete;
          document.getElementById('tvLoginPollMsg').textContent = c.tvLoginStatus || 'Aguardando aprovação...';
        } else {
          box.style.display = 'none';
        }

        const list = document.getElementById('addonList');
        list.innerHTML = '';
        (c.addonUrls || []).forEach(u => {
          const d = document.createElement('div');
          d.className = 'addon-item';
          const title = (c.addonNames && c.addonNames[u]) ? `<b>${c.addonNames[u]}</b> — ${u}` : u;
          d.innerHTML = `<span>${title}</span>`;
          const btn = document.createElement('button');
          btn.className = 'danger';
          btn.textContent = 'Remover';
          btn.onclick = () => removeAddon(u);
          d.appendChild(btn);
          list.appendChild(d);
        });

        setBadge('tbBadge', c.hasTorboxKey);
        setBadge('pmBadge', c.hasPremiumizeKey);
        setBadge('rdBadge', c.hasRealDebridKey);
      } catch (e) {}
    }

    function setBadge(id, on) {
      const el = document.getElementById(id);
      el.textContent = on ? 'Configurado ✓' : 'Vazio';
      el.className = 'badge ' + (on ? 'ok' : '');
    }

    async function startTvLogin() {
      const res = await postJson('/api/nuvio/login/start', {});
      await refreshConfig();
      if (!res.ok) alert(res.error || 'Erro ao iniciar login');
    }

    async function loginWithEmail() {
      const msg = document.getElementById('emailLoginMsg');
      msg.textContent = 'Autenticando e sincronizando...';
      const res = await postJson('/api/nuvio/login/email', {
        email: document.getElementById('loginEmail').value,
        password: document.getElementById('loginPassword').value
      });
      msg.textContent = res.ok ? 'Conectado e sincronizado!' : ('Erro: ' + res.error);
      refreshConfig();
    }

    async function syncNow() {
      const res = await postJson('/api/nuvio/sync', {});
      alert(res.ok ? 'Sincronizado com sucesso!' : ('Erro: ' + res.error));
      refreshConfig();
    }

    async function logoutNuvio() {
      await postJson('/api/nuvio/logout', {});
      refreshConfig();
    }

    async function saveServer() {
      const msg = document.getElementById('serverMsg');
      msg.textContent = 'Salvando...';
      const res = await postJson('/api/nuvio/server', {
        discoveryUrl: document.getElementById('discoveryUrl').value,
        backendUrl: document.getElementById('backendUrl').value,
        publishableKey: document.getElementById('publishableKey').value
      });
      msg.textContent = res.ok ? 'Servidor salvo!' : ('Erro: ' + res.error);
      refreshConfig();
    }

    async function addAddon() {
      const msg = document.getElementById('addonMsg');
      msg.textContent = 'Validando manifest.json...';
      const res = await postJson('/api/addons/add', { url: document.getElementById('addonUrlInput').value });
      msg.textContent = res.ok ? 'Addon adicionado!' : ('Erro: ' + res.error);
      if (res.ok) document.getElementById('addonUrlInput').value = '';
      refreshConfig();
    }

    async function removeAddon(url) {
      await postJson('/api/addons/remove', { url });
      refreshConfig();
    }

    async function saveDebrid() {
      const msg = document.getElementById('debridMsg');
      const body = {};
      const tb = document.getElementById('torboxKey').value.trim();
      const pm = document.getElementById('premiumizeKey').value.trim();
      const rd = document.getElementById('realDebridKey').value.trim();
      if (tb) body.torboxApiKey = tb;
      if (pm) body.premiumizeApiKey = pm;
      if (rd) body.realDebridApiKey = rd;
      await postJson('/api/debrid', body);
      msg.textContent = 'Chaves salvas na TV!';
      refreshConfig();
    }

    async function sendSearch() {
      const q = document.getElementById('searchQuery').value.trim();
      const res = await postJson('/api/search', { query: q });
      document.getElementById('searchMsg').textContent = res.ok ? `Buscando "${q}" na TV!` : ('Erro: ' + res.error);
    }

    async function sendPlay() {
      const rawHeaders = document.getElementById('headers').value;
      const headers = {};
      rawHeaders.split('\n').forEach(l => {
        const i = l.indexOf(':');
        if (i > 0) headers[l.slice(0, i).trim()] = l.slice(i + 1).trim();
      });
      const res = await postJson('/api/play', {
        url: document.getElementById('url').value.trim(),
        title: document.getElementById('title').value.trim() || 'Stream de Teste',
        useProxy: true,
        headers,
        subtitleUrl: document.getElementById('subtitleUrl').value.trim() || null
      });
      document.getElementById('playMsg').textContent = res.ok ? 'Enviado!' : ('Erro: ' + res.error);
    }

    async function cmd(name) {
      await postJson('/api/command', { command: name });
    }

    async function pollTelemetry() {
      try {
        const r = await fetch('/api/status');
        if (r.ok) {
          document.getElementById('telemetry').textContent = JSON.stringify(await r.json(), null, 2);
        }
      } catch (e) {}
    }

    refreshConfig();
    pollTelemetry();
    setInterval(() => { refreshConfig(); pollTelemetry(); }, 2000);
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
    #logBox { padding:12px 16px; font-size:12.5px; line-height:1.5; white-space:pre-wrap; word-break:break-word; }
    .row { padding:2px 0; border-bottom:1px solid #171b24; }
    .ts { color:#6b7280; margin-right:8px; }
    .tag { display:inline-block; min-width:58px; font-weight:700; margin-right:8px; }
    .t-IMG { color:#38bdf8; } .t-PLAYER { color:#34d399; } .t-HOME { color:#a78bfa; } .t-SYNC { color:#fbbf24; } .t-KEY { color:#f472b6; }
  </style>
</head>
<body>
  <header>
    <h1>Nuvio TV Logs</h1>
    <button class="active" onclick="setTag('', this)">ALL</button>
    <button onclick="setTag('IMG', this)">IMG</button>
    <button onclick="setTag('PLAYER', this)">PLAYER</button>
    <button onclick="setTag('HOME', this)">HOME</button>
    <button onclick="setTag('SYNC', this)">SYNC</button>
    <button id="pauseBtn" onclick="togglePause()">Pausar</button>
    <button class="danger" onclick="clearLogs()">Limpar</button>
    <span id="meta">Conectando...</span>
  </header>
  <div id="logBox"></div>
  <script>
    let activeTag = '';
    let paused = false;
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
      await fetch('/api/logs/clear', { method: 'POST' });
      fetchLogs();
    }
    async function fetchLogs() {
      if (paused) return;
      try {
        const q = activeTag ? `?tag=${encodeURIComponent(activeTag)}&limit=300` : '?limit=300';
        const r = await fetch('/api/logs' + q);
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
        document.getElementById('meta').textContent = 'Desconectado';
      }
    }
    function escapeHtml(s) {
      return String(s || '').replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
    }
    fetchLogs();
    setInterval(fetchLogs, 2000);
  </script>
</body>
</html>
""";
}
