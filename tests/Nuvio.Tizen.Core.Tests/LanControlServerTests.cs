using System.Net;
using System.Text;
using System.Text.Json;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Server;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class LanControlServerTests
{
    [Fact]
    public async Task Serves_Html_Status_Play_And_Command_Endpoints()
    {
        StreamPlaybackRequest? capturedPlay = null;
        LanCommandRequest? capturedCmd = null;

        using var server = new LanControlServer(
            statusProvider: () => new LanStatusResponse
            {
                TizenPlatformVersion = "9.0",
                BlurEnabled = true,
                Player = new PlayerTelemetrySnapshot { State = "Playing", VideoCodec = "HEVC" }
            },
            onPlayRequested: req => capturedPlay = req,
            onCommandRequested: cmd => capturedCmd = cmd,
            port: 0);
        server.Start();

        var localBase = $"http://127.0.0.1:{server.Port}";
        using var client = new HttpClient();

        // GET /
        var html = await client.GetStringAsync($"{localBase}/");
        Assert.Contains("Nuvio TV", html);
        Assert.Contains("/api/play", html);

        // GET /api/status
        var statusJson = await client.GetStringAsync($"{localBase}/api/status");
        Assert.Contains("\"tizenPlatformVersion\":\"9.0\"", statusJson);
        Assert.Contains("\"videoCodec\":\"HEVC\"", statusJson);

        // POST /api/play
        var playJson = JsonSerializer.Serialize(new StreamPlaybackRequest
        {
            Title = "RealDebrid 4K",
            Url = "https://cdn.example/movie.mkv",
            UseProxy = true,
            Headers = new Dictionary<string, string> { ["User-Agent"] = "CustomUA" }
        });
        var playResp = await client.PostAsync(
            $"{localBase}/api/play",
            new StringContent(playJson, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, playResp.StatusCode);
        Assert.NotNull(capturedPlay);
        Assert.Equal("RealDebrid 4K", capturedPlay!.Title);
        Assert.Equal("CustomUA", capturedPlay.Headers?["User-Agent"]);

        // POST /api/command
        var cmdResp = await client.PostAsync(
            $"{localBase}/api/command",
            new StringContent("""{"command":"toggle_blur"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, cmdResp.StatusCode);
        Assert.Equal("toggle_blur", capturedCmd?.Command);
    }

    [Fact]
    public async Task Serves_Config_Login_Addons_Debrid_And_Search_Without_Leaking_Secrets()
    {
        string? addedAddon = null;
        (string? tb, string? pm, string? rd) savedDebrid = default;
        string? searchedQuery = null;

        var callbacks = new LanControlCallbacks
        {
            GetConfig = () => new LanConfigSnapshot
            {
                BackendUrl = "https://supabase.example.co",
                HasPublishableKey = true,
                IsAuthenticated = true,
                Email = "user@nuvio.tv",
                AddonUrls = new List<string> { "https://v3-cinemeta.strem.io" },
                HasTorboxKey = true
            },
            StartTvLoginAsync = () => Task.FromResult<DeviceLoginSession?>(new DeviceLoginSession
            {
                DeviceCode = "secret-dev-code",
                UserCode = "NUVI-42",
                VerificationUriComplete = "https://nuvio.tv/link?code=NUVI-42"
            }),
            AddAddonAsync = url =>
            {
                addedAddon = url;
                return Task.FromResult<string?>(null);
            },
            SaveDebridKeysAsync = (tb, pm, rd) =>
            {
                savedDebrid = (tb, pm, rd);
                return Task.CompletedTask;
            },
            SearchRequested = q => searchedQuery = q
        };

        using var server = new LanControlServer(
            statusProvider: () => new LanStatusResponse { TizenPlatformVersion = "9.0" },
            onPlayRequested: _ => { },
            onCommandRequested: _ => { },
            port: 0,
            callbacks: callbacks);
        server.Start();

        var localBase = $"http://127.0.0.1:{server.Port}";
        using var client = new HttpClient();

        var cfgJson = await client.GetStringAsync($"{localBase}/api/config");
        Assert.Contains("\"hasPublishableKey\":true", cfgJson);
        Assert.Contains("\"hasTorboxKey\":true", cfgJson);
        Assert.Contains("\"email\":\"user@nuvio.tv\"", cfgJson);
        Assert.DoesNotContain("\"publishableKey\":", cfgJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"torboxApiKey\":", cfgJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"realDebridApiKey\":", cfgJson, StringComparison.OrdinalIgnoreCase);

        var startResp = await client.PostAsync(
            $"{localBase}/api/nuvio/login/start",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
        var startBody = await startResp.Content.ReadAsStringAsync();
        Assert.Contains("NUVI-42", startBody);

        var addResp = await client.PostAsync(
            $"{localBase}/api/addons/add",
            new StringContent("""{"url":"https://torrentio.strem.fun/manifest.json"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, addResp.StatusCode);
        Assert.Equal("https://torrentio.strem.fun/manifest.json", addedAddon);

        var debridResp = await client.PostAsync(
            $"{localBase}/api/debrid",
            new StringContent("""{"torboxApiKey":"tb-1","premiumizeApiKey":"pm-2","realDebridApiKey":"rd-3"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, debridResp.StatusCode);
        Assert.Equal(("tb-1", "pm-2", "rd-3"), savedDebrid);

        var searchResp = await client.PostAsync(
            $"{localBase}/api/search",
            new StringContent("""{"query":"Matrix"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
        Assert.Equal("Matrix", searchedQuery);
    }
}
