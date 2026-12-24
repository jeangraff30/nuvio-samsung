using System.Net;
using System.Net.Sockets;
using System.Text;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Server;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class LanControlServerTests
{
    [Fact]
    public void Starts_Disabled_By_Default_And_Generates_New_Pin_On_Start_Then_Clears_On_Stop()
    {
        using var server = new LanControlServer(
            statusProvider: () => new LanStatusResponse { TizenPlatformVersion = "9.0" },
            port: 0);

        Assert.False(server.IsRunning);
        Assert.Equal(string.Empty, server.AccessPin);
        Assert.Equal(string.Empty, server.BaseUrl);

        server.Start();
        Assert.True(server.IsRunning);
        Assert.Equal(6, server.AccessPin.Length);
        Assert.All(server.AccessPin, c => Assert.True(char.IsDigit(c)));
        Assert.NotNull(server.ExpiresAtUtc);

        server.Stop();
        Assert.False(server.IsRunning);
        Assert.Equal(string.Empty, server.AccessPin);
        Assert.Equal(string.Empty, server.BaseUrl);
        Assert.Null(server.ExpiresAtUtc);
    }

    [Fact]
    public async Task Rejects_Unauthenticated_Api_Requests_And_Locks_Out_After_BruteForce()
    {
        using var server = new LanControlServer(
            statusProvider: () => new LanStatusResponse { TizenPlatformVersion = "9.0" },
            port: 0);
        server.Start();

        var localBase = $"http://127.0.0.1:{server.Port}";
        using var client = new HttpClient();

        // HTML shell loads without leaking secrets (shows PIN lock gate)
        var html = await client.GetStringAsync($"{localBase}/");
        Assert.Contains("Nuvio TV", html);
        Assert.DoesNotContain(server.AccessPin, html);

        // Missing PIN -> 401
        var noPinResp = await client.GetAsync($"{localBase}/api/status");
        Assert.Equal(HttpStatusCode.Unauthorized, noPinResp.StatusCode);

        // 4 wrong PIN attempts -> 401, 5th -> 429 Too Many Requests
        var wrongPin = server.AccessPin == "000000" ? "999999" : "000000";
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{localBase}/api/status");
            req.Headers.Add("X-Nuvio-Pin", wrongPin);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        using var lockReq = new HttpRequestMessage(HttpMethod.Get, $"{localBase}/api/status");
        lockReq.Headers.Add("X-Nuvio-Pin", wrongPin);
        var lockResp = await client.SendAsync(lockReq);
        Assert.Equal((HttpStatusCode)429, lockResp.StatusCode);

        // Even valid PIN is blocked during lockout window
        using var duringLockReq = new HttpRequestMessage(HttpMethod.Get, $"{localBase}/api/status");
        duringLockReq.Headers.Add("X-Nuvio-Pin", server.AccessPin);
        var duringLockResp = await client.SendAsync(duringLockReq);
        Assert.Equal((HttpStatusCode)429, duringLockResp.StatusCode);
    }

    [Fact]
    public async Task Blocks_DnsRebinding_And_CrossSite_Csrf_Requests()
    {
        using var server = new LanControlServer(
            statusProvider: () => new LanStatusResponse { TizenPlatformVersion = "9.0" },
            port: 0);
        server.Start();

        // 1. Spoofed Host header (DNS rebinding) via raw TCP -> 403 Forbidden
        using (var tcp = new TcpClient("127.0.0.1", server.Port))
        await using (var ns = tcp.GetStream())
        {
            var raw = Encoding.ASCII.GetBytes($"GET /api/status HTTP/1.1\r\nHost: evil.attacker.example:{server.Port}\r\nX-Nuvio-Pin: {server.AccessPin}\r\nConnection: close\r\n\r\n");
            await ns.WriteAsync(raw);
            await ns.FlushAsync();
            using var reader = new StreamReader(ns, Encoding.ASCII);
            var statusLine = await reader.ReadLineAsync();
            Assert.NotNull(statusLine);
            Assert.Contains("403", statusLine);
        }

        // 2. Cross-origin POST with valid PIN -> 403 Forbidden
        var localBase = $"http://127.0.0.1:{server.Port}";
        using var client = new HttpClient();
        using var csrfReq = new HttpRequestMessage(HttpMethod.Post, $"{localBase}/api/search")
        {
            Content = new StringContent("""{"query":"Matrix"}""", Encoding.UTF8, "application/json")
        };
        csrfReq.Headers.Add("X-Nuvio-Pin", server.AccessPin);
        csrfReq.Headers.Add("Origin", "https://malicious.example");
        var csrfResp = await client.SendAsync(csrfReq);
        Assert.Equal(HttpStatusCode.Forbidden, csrfResp.StatusCode);

        // 3. Sec-Fetch-Site: cross-site -> 403 Forbidden
        using var fetchSiteReq = new HttpRequestMessage(HttpMethod.Get, $"{localBase}/api/status");
        fetchSiteReq.Headers.Add("X-Nuvio-Pin", server.AccessPin);
        fetchSiteReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        var fetchSiteResp = await client.SendAsync(fetchSiteReq);
        Assert.Equal(HttpStatusCode.Forbidden, fetchSiteResp.StatusCode);
    }

    [Fact]
    public async Task Serves_Safe_Endpoints_With_Valid_Pin_Masks_Addon_Secrets_And_Removes_Dangerous_Endpoints()
    {
        string? addedAddon = null;
        string? searchedQuery = null;

        var callbacks = new LanControlCallbacks
        {
            GetConfig = () => new LanConfigSnapshot
            {
                BackendUrl = "https://supabase.example.co",
                HasPublishableKey = true,
                IsAuthenticated = true,
                Email = "user@nuvio.tv",
                AddonUrls = new List<string>
                {
                    "https://torrentio.strem.fun/realdebrid=SUPER_SECRET_TOKEN_123456789/manifest.json",
                    "https://v3-cinemeta.strem.io/manifest.json"
                },
                HasTorboxKey = true
            },
            AddAddonAsync = url =>
            {
                addedAddon = url;
                return Task.FromResult<string?>(null);
            },
            SearchRequested = q => searchedQuery = q
        };

        using var server = new LanControlServer(
            statusProvider: () => new LanStatusResponse
            {
                TizenPlatformVersion = "9.0",
                Player = new PlayerTelemetrySnapshot { State = "Playing", VideoCodec = "HEVC" }
            },
            port: 0,
            callbacks: callbacks);
        server.Start();

        var localBase = $"http://127.0.0.1:{server.Port}";
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Add("X-Nuvio-Pin", server.AccessPin);

        // Verify PIN endpoint
        var verifyResp = await client.PostAsync($"{localBase}/api/auth/verify", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);

        // GET /api/status
        var statusJson = await client.GetStringAsync($"{localBase}/api/status");
        Assert.Contains("\"tizenPlatformVersion\":\"9.0\"", statusJson);
        Assert.Contains("\"videoCodec\":\"HEVC\"", statusJson);

        // GET /api/config masks embedded addon tokens
        var cfgJson = await client.GetStringAsync($"{localBase}/api/config");
        Assert.Contains("\"hasPublishableKey\":true", cfgJson);
        Assert.Contains("https://torrentio.strem.fun/***/manifest.json", cfgJson);
        Assert.DoesNotContain("SUPER_SECRET_TOKEN", cfgJson);

        // POST /api/addons/add & /api/search
        var addResp = await client.PostAsync($"{localBase}/api/addons/add", new StringContent("""{"url":"https://v3-cinemeta.strem.io/manifest.json"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, addResp.StatusCode);
        Assert.Equal("https://v3-cinemeta.strem.io/manifest.json", addedAddon);

        var searchResp = await client.PostAsync($"{localBase}/api/search", new StringContent("""{"query":"Matrix"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
        Assert.Equal("Matrix", searchedQuery);

        // Removed dangerous endpoints MUST return 404 NotFound even with valid PIN
        foreach (var removedPath in new[] { "/api/play", "/api/command", "/api/debrid", "/api/nuvio/logout", "/api/nuvio/server", "/api/nuvio/login/email" })
        {
            var resp = await client.PostAsync($"{localBase}{removedPath}", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
    }

    [Fact]
    public async Task Auto_Expires_Session_After_Timeout()
    {
        using var server = new LanControlServer(
            statusProvider: () => new LanStatusResponse { TizenPlatformVersion = "9.0" },
            port: 0,
            sessionTimeout: TimeSpan.FromMilliseconds(220));

        server.Start();
        Assert.True(server.IsRunning);

        await Task.Delay(500);
        Assert.False(server.IsRunning);
        Assert.Equal(string.Empty, server.AccessPin);
    }

    [Fact]
    public async Task Download_Logs_Endpoint_Requires_Pin_And_Exports_Flight_Recorder()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"nuvio_diag_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            File.WriteAllText(Path.Combine(tmpDir, "flight_recorder.log"), "01:02:03.000 [SUB] previous session marker\n");
            Nuvio.Tizen.Core.Diagnostics.NuvioDiagnosticsLog.InitializeCrashPersistence(tmpDir);
            Nuvio.Tizen.Core.Diagnostics.NuvioDiagnosticsLog.Write("SUB", "current session libass marker");

            using var server = new LanControlServer(
                statusProvider: () => new LanStatusResponse { TizenPlatformVersion = "9.0" },
                port: 0);
            server.Start();
            var localBase = $"http://127.0.0.1:{server.Port}";

            using var unauthClient = new HttpClient();
            var unauthResp = await unauthClient.GetAsync($"{localBase}/api/logs/download");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            using var authClient = new HttpClient();
            authClient.DefaultRequestHeaders.Add("X-Nuvio-Pin", server.AccessPin);
            var dlResp = await authClient.GetAsync($"{localBase}/api/logs/download");
            Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
            Assert.Contains("attachment", dlResp.Content.Headers.ContentDisposition?.ToString() ?? string.Empty);

            var body = await dlResp.Content.ReadAsStringAsync();
            Assert.Contains("previous session marker", body);
            Assert.Contains("current session libass marker", body);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
