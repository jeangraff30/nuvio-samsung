using System.Net;
using Nuvio.Tizen.Core.Tracking;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class SimklClientTests
{
    [Fact]
    public async Task StartPinAuth_And_Poll_Supports_OAuth2_Device_Flow()
    {
        int tokenAttempts = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/oauth2/device")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "device_code": "dev-code-123",
                  "user_code": "ABCD-1234",
                  "verification_uri": "https://simkl.com/pin",
                  "verification_uri_complete": "https://simkl.com/pin?user_code=ABCD-1234",
                  "expires_in": 900,
                  "interval": 5
                }
                """);
            }
            if (req.Method == HttpMethod.Post && path == "/oauth2/token")
            {
                tokenAttempts++;
                if (tokenAttempts == 1)
                {
                    return StubHttpMessageHandler.Json(HttpStatusCode.BadRequest, """
                    { "error": "authorization_pending", "error_description": "Waiting for user" }
                    """);
                }
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                { "access_token": "tok-oauth2-xyz", "token_type": "bearer" }
                """);
            }
            if (req.Method == HttpMethod.Post && path == "/users/settings")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                { "user": { "name": "jean" }, "account": { "id": 42, "type": "free" } }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new SimklClient(http, "oauth2-client-id");

        var pin = await client.StartPinAuthAsync();
        Assert.NotNull(pin);
        Assert.True(pin!.IsOAuth2DeviceFlow);
        Assert.Equal("ABCD-1234", pin.UserCode);
        Assert.Equal("dev-code-123", pin.DeviceCode);
        Assert.Equal("https://simkl.com/pin?user_code=ABCD-1234", pin.VerificationUriComplete);

        var pending = await client.PollPinAsync(pin);
        Assert.Equal("pending", pending.Status);

        var approved = await client.PollPinAsync(pin);
        Assert.Equal("approved", approved.Status);
        Assert.NotNull(approved.Session);
        Assert.Equal("tok-oauth2-xyz", approved.Session!.AccessToken);
        Assert.Equal("jean", approved.Session.Username);
        Assert.Equal(42, approved.Session.AccountId);
    }

    [Fact]
    public async Task StartPinAuth_Falls_Back_To_Legacy_Pin_Flow_When_OAuth2_Rejected()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/oauth2/device")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.BadRequest, """{ "error": "unsupported_client" }""");
            }
            if (req.Method == HttpMethod.Get && path == "/oauth/pin")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "result": "OK",
                  "user_code": "LEGACY99",
                  "verification_url": "https://simkl.com/pin",
                  "expires_in": 600,
                  "interval": 5
                }
                """);
            }
            if (req.Method == HttpMethod.Get && path == "/oauth/pin/LEGACY99")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                { "result": "OK", "access_token": "legacy-token-1" }
                """);
            }
            if (req.Method == HttpMethod.Post && path == "/users/settings")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                { "user": { "name": "legacyuser" }, "account": { "id": 7, "type": "pro" } }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var client = new SimklClient(http, "legacy-pin-client");

        var pin = await client.StartPinAuthAsync();
        Assert.NotNull(pin);
        Assert.False(pin!.IsOAuth2DeviceFlow);
        Assert.Equal("LEGACY99", pin.UserCode);

        var approved = await client.PollPinAsync(pin);
        Assert.Equal("approved", approved.Status);
        Assert.Equal("legacy-token-1", approved.Session!.AccessToken);
        Assert.Equal("legacyuser", approved.Session.Username);
    }
}
