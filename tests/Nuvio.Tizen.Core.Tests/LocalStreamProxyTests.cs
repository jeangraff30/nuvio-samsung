using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Nuvio.Tizen.Core.Proxy;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class LocalStreamProxyTests
{
    [Fact]
    public async Task Proxies_Redirects_CustomHeaders_Range206_Head_And_Metrics()
    {
        var payload = Encoding.ASCII.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        string? observedUserAgent = null;
        string? observedReferer = null;
        string? observedAuthOnRedirectedHost = "not-called";

        using var targetServer = StartMockHttpServer((method, path, headers) =>
        {
            if (path == "/redirect")
            {
                return new MockHttpResponse(302, "Found", Array.Empty<byte>(), new Dictionary<string, string>
                {
                    ["Location"] = "/final/video.mp4"
                });
            }

            if (path == "/final/video.mp4")
            {
                headers.TryGetValue("User-Agent", out observedUserAgent);
                headers.TryGetValue("Referer", out observedReferer);
                headers.TryGetValue("Authorization", out observedAuthOnRedirectedHost);

                if (method == "HEAD")
                {
                    return new MockHttpResponse(200, "OK", Array.Empty<byte>(), new Dictionary<string, string>
                    {
                        ["Content-Type"] = "video/mp4",
                        ["Content-Length"] = payload.Length.ToString()
                    });
                }

                if (headers.TryGetValue("Range", out var range) && range == "bytes=0-9")
                {
                    return new MockHttpResponse(206, "Partial Content", payload[..10], new Dictionary<string, string>
                    {
                        ["Content-Type"] = "video/mp4",
                        ["Content-Range"] = $"bytes 0-9/{payload.Length}",
                        ["Content-Length"] = "10"
                    });
                }

                return new MockHttpResponse(200, "OK", payload, new Dictionary<string, string>
                {
                    ["Content-Type"] = "video/mp4",
                    ["Content-Length"] = payload.Length.ToString()
                });
            }

            return new MockHttpResponse(404, "Not Found", Array.Empty<byte>(), new());
        });

        using var proxy = new LocalStreamProxy(port: 0);
        proxy.Start();

        var customHeaders = new Dictionary<string, string>
        {
            ["User-Agent"] = "NuvioTestAgent/9.0",
            ["Referer"] = "https://debrid.example/",
            ["Authorization"] = "Bearer secret-token"
        };

        var proxiedUrl = proxy.RegisterStream($"{targetServer.BaseUrl}/redirect", customHeaders);
        using var client = new HttpClient();

        // 1. HEAD request
        using var headReq = new HttpRequestMessage(HttpMethod.Head, proxiedUrl);
        using var headResp = await client.SendAsync(headReq);
        Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
        Assert.Equal(payload.Length, headResp.Content.Headers.ContentLength);

        // 2. Range 206 GET request
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, proxiedUrl);
        rangeReq.Headers.Range = new RangeHeaderValue(0, 9);
        using var rangeResp = await client.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal("bytes 0-9/36", rangeResp.Content.Headers.GetValues("Content-Range").Single());
        var slice = await rangeResp.Content.ReadAsStringAsync();
        Assert.Equal("0123456789", slice);

        // 3. Full GET request
        var full = await client.GetStringAsync(proxiedUrl);
        Assert.Equal("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ", full);

        Assert.Equal("NuvioTestAgent/9.0", observedUserAgent);
        Assert.Equal("https://debrid.example/", observedReferer);
        Assert.Equal("Bearer secret-token", observedAuthOnRedirectedHost);

        var metrics = proxy.GetMetrics();
        Assert.EndsWith("/final/video.mp4", metrics.LastResolvedUrl);
        Assert.Equal(200, metrics.LastStatusCode);
        Assert.Equal(10 + payload.Length, metrics.BytesTransferred);
    }

    [Fact]
    public async Task Rewrites_Hls_Playlist_And_Proxies_Segments_With_Headers()
    {
        string? segmentCustomHeader = null;
        using var server = StartMockHttpServer((method, path, headers) =>
        {
            if (path == "/hls/master.m3u8")
            {
                var body = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n#EXTINF:4.0,\nseg0.ts\n");
                return new MockHttpResponse(200, "OK", body, new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/vnd.apple.mpegurl",
                    ["Content-Length"] = body.Length.ToString()
                });
            }

            if (path == "/hls/seg0.ts")
            {
                headers.TryGetValue("X-Nuvio-Token", out segmentCustomHeader);
                var tsBytes = new byte[] { 0x47, 0x40, 0x00, 0x10 };
                return new MockHttpResponse(200, "OK", tsBytes, new Dictionary<string, string>
                {
                    ["Content-Type"] = "video/mp2t",
                    ["Content-Length"] = tsBytes.Length.ToString()
                });
            }

            return new MockHttpResponse(404, "Not Found", Array.Empty<byte>(), new());
        });

        using var proxy = new LocalStreamProxy(port: 0);
        proxy.Start();

        var proxiedPlaylistUrl = proxy.RegisterStream(
            $"{server.BaseUrl}/hls/master.m3u8",
            new Dictionary<string, string> { ["X-Nuvio-Token"] = "abc-123" });

        Assert.EndsWith("/master.m3u8", proxiedPlaylistUrl);

        using var client = new HttpClient();
        var rewrittenPlaylist = await client.GetStringAsync(proxiedPlaylistUrl);
        Assert.Contains($"{proxy.BaseUrl}/stream/", rewrittenPlaylist);
        Assert.Contains("sub?u=", rewrittenPlaylist);

        // Fetch rewritten segment line directly as AVPlay/Player would
        var segmentUrl = rewrittenPlaylist
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Last(l => !l.StartsWith('#'));

        var segBytes = await client.GetByteArrayAsync(segmentUrl);
        Assert.Equal(new byte[] { 0x47, 0x40, 0x00, 0x10 }, segBytes);
        Assert.Equal("abc-123", segmentCustomHeader);
    }

    private sealed record MockHttpResponse(
        int StatusCode,
        string Reason,
        byte[] Body,
        Dictionary<string, string> Headers);

    private sealed class MockServerHandle : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public string BaseUrl { get; }

        public MockServerHandle(
            Func<string, string, Dictionary<string, string>, MockHttpResponse> handler)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";

            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                    catch { break; }

                    _ = Task.Run(async () =>
                    {
                        using var _ = client;
                        await using var stream = client.GetStream();
                        var buf = new byte[8192];
                        int n = await stream.ReadAsync(buf, _cts.Token);
                        if (n <= 0) return;

                        var raw = Encoding.ASCII.GetString(buf, 0, n);
                        var lines = raw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                        var first = lines[0].Split(' ');
                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        for (int i = 1; i < lines.Length; i++)
                        {
                            int idx = lines[i].IndexOf(':');
                            if (idx > 0) headers[lines[i][..idx].Trim()] = lines[i][(idx + 1)..].Trim();
                        }

                        var resp = handler(first[0], first[1], headers);
                        var sb = new StringBuilder();
                        sb.Append($"HTTP/1.1 {resp.StatusCode} {resp.Reason}\r\n");
                        foreach (var kv in resp.Headers)
                        {
                            sb.Append($"{kv.Key}: {kv.Value}\r\n");
                        }
                        sb.Append("Connection: close\r\n\r\n");
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), _cts.Token);
                        if (first[0] != "HEAD" && resp.Body.Length > 0)
                        {
                            await stream.WriteAsync(resp.Body, _cts.Token);
                        }
                        await stream.FlushAsync(_cts.Token);
                    });
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }

    private static MockServerHandle StartMockHttpServer(
        Func<string, string, Dictionary<string, string>, MockHttpResponse> handler) => new(handler);
}
