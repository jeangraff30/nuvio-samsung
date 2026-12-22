using System.Net;
using System.Text;

namespace Nuvio.Tizen.Core.Tests;

internal sealed record CapturedHttpRequest(
    HttpMethod Method,
    string Url,
    Dictionary<string, string> Headers,
    string Body);

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;
    public List<CapturedHttpRequest> Requests { get; } = new();

    public StubHttpMessageHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is not null
            ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
            : string.Empty;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers)
        {
            headers[h.Key] = string.Join(", ", h.Value);
        }

        Requests.Add(new CapturedHttpRequest(
            request.Method,
            request.RequestUri?.ToString() ?? string.Empty,
            headers,
            body));

        return _responder(request, body);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
}
