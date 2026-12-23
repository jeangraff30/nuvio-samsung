using System.Net;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Metadata;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

[Collection("Localization")]
public sealed class ParentalGuideClientTests
{
    [Fact]
    public async Task GetParentalGuide_Resolves_Dominant_Severity_And_Ignores_None_Majority()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/titles/tt0903747/parentsGuide")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "parentsGuide": [
                    {
                      "category": "VIOLENCE",
                      "severityBreakdowns": [
                        { "severityLevel": "none", "voteCount": 5 },
                        { "severityLevel": "moderate", "voteCount": 40 },
                        { "severityLevel": "severe", "voteCount": 95 }
                      ]
                    },
                    {
                      "category": "PROFANITY",
                      "severityBreakdowns": [
                        { "severityLevel": "none", "voteCount": 10 },
                        { "severityLevel": "moderate", "voteCount": 60 }
                      ]
                    },
                    {
                      "category": "SEXUAL_CONTENT",
                      "severityBreakdowns": [
                        { "severityLevel": "none", "voteCount": 80 },
                        { "severityLevel": "mild", "voteCount": 20 }
                      ]
                    }
                  ]
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var client = new ParentalGuideClient(http, "https://mock.parental");

        var info = await client.GetParentalGuideAsync("tt0903747");
        Assert.NotNull(info);
        Assert.Equal("severe", info!.Violence);
        Assert.Equal("moderate", info.Profanity);
        Assert.Null(info.Nudity);

        L.SetLanguage("pt-BR");
        var descriptors = info.ToLocalizedDescriptors(3);
        Assert.Equal(2, descriptors.Count);
        Assert.Contains("Violência", descriptors[0]);
        Assert.Contains("Linguagem Imprópria", descriptors[1]);
    }
}
