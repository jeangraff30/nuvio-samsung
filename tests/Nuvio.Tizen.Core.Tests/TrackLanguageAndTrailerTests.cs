using System.Net;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class TrackLanguageAndTrailerTests
{
    [Fact]
    public void FormatLanguageName_Formats_Portuguese_English_Japanese_Cleanly()
    {
        Assert.Equal("Português", TrackLanguageHelper.FormatLanguageName("por"));
        Assert.Equal("Português (Brasil)", TrackLanguageHelper.FormatLanguageName("pt-BR"));
        Assert.Equal("Inglês", TrackLanguageHelper.FormatLanguageName("eng"));
        Assert.Equal("Japonês", TrackLanguageHelper.FormatLanguageName("jpn"));
        Assert.Equal("Alemão", TrackLanguageHelper.FormatLanguageName("deu"));
        Assert.Equal("5.1", TrackLanguageHelper.DetectAudioChannelBadge(6, "eac3"));
        Assert.Equal("Atmos", TrackLanguageHelper.DetectAudioChannelBadge(6, "DDP5.1 Atmos"));
    }

    [Fact]
    public void DecideAutomaticSubtitle_JapaneseAudio_Selects_Full_Portuguese_Subtitle()
    {
        var embedded = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "eng", Label = "Inglês" },
            new() { Index = 1, Language = "por", Label = "Português (Brasil) [Forced]", IsForced = true },
            new() { Index = 2, Language = "pt-br", Label = "Português (Brasil)" }
        };
        var external = new List<ExternalSubtitleItem>
        {
            new() { Id = "1", Lang = "pt-BR", Label = "Português (Brasil)", Url = "https://subs/pt.srt" }
        };

        var decision = TrackLanguageHelper.DecideAutomaticSubtitle("jpn", "pt", embedded, external);

        Assert.Equal(TrackLanguageHelper.AutoSubtitleActionKind.SelectEmbedded, decision.Kind);
        Assert.Equal(2, decision.TrackIndex);
    }

    [Fact]
    public void DecideAutomaticSubtitle_PortugueseAudio_Selects_Forced_Or_Disables()
    {
        var embeddedWithForced = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "por", Label = "Português (Brasil)" },
            new() { Index = 1, Language = "por", Label = "Português (Brasil) Forced", IsForced = true }
        };

        var withForced = TrackLanguageHelper.DecideAutomaticSubtitle("por", "pt", embeddedWithForced, Array.Empty<ExternalSubtitleItem>());
        Assert.Equal(TrackLanguageHelper.AutoSubtitleActionKind.SelectEmbedded, withForced.Kind);
        Assert.Equal(1, withForced.TrackIndex);

        var embeddedNoForced = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "por", Label = "Português (Brasil)" }
        };
        var externalWithForced = new List<ExternalSubtitleItem>
        {
            new() { Id = "f1", Lang = "pt-BR", Label = "Português Forçada", Url = "https://subs/pt-forced.srt" }
        };
        var extForced = TrackLanguageHelper.DecideAutomaticSubtitle("pt-BR", "pt", embeddedNoForced, externalWithForced);
        Assert.Equal(TrackLanguageHelper.AutoSubtitleActionKind.SelectExternal, extForced.Kind);
        Assert.Equal(0, extForced.TrackIndex);

        var noneForced = TrackLanguageHelper.DecideAutomaticSubtitle("por", "pt", embeddedNoForced, Array.Empty<ExternalSubtitleItem>());
        Assert.Equal(TrackLanguageHelper.AutoSubtitleActionKind.Disable, noneForced.Kind);
    }

    [Fact]
    public async Task YouTubeInnerTubeClient_Resolves_Hls_And_Synthesizes_PtBr_Captions()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/watch")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<html>"INNERTUBE_API_KEY":"TESTKEY123","VISITOR_DATA":"VISITOR99"</html>""")
                };
            }
            if (path == "/youtubei/v1/player")
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, """
                {
                  "playabilityStatus": { "status": "OK" },
                  "videoDetails": { "title": "Dark Matter — Official Trailer" },
                  "streamingData": {
                    "hlsManifestUrl": "https://manifest.googlevideo.com/api/manifest/hls_variant/trailer.m3u8"
                  },
                  "captions": {
                    "playerCaptionsTracklistRenderer": {
                      "captionTracks": [
                        { "languageCode": "en", "baseUrl": "https://www.youtube.com/api/timedtext?v=abc12345678&lang=en" }
                      ]
                    }
                  }
                }
                """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var yt = new YouTubeInnerTubeClient(http, "https://mock.youtube");

        var resolved = await yt.ResolveTrailerAsync("abc12345678", preferredLanguage: "pt");

        Assert.NotNull(resolved);
        Assert.True(resolved!.IsHls);
        Assert.Equal("https://manifest.googlevideo.com/api/manifest/hls_variant/trailer.m3u8", resolved.PlaybackUrl);
        Assert.Contains(resolved.Captions, c => c.Url.Contains("fmt=vtt") && c.Url.Contains("tlang=pt"));
    }

    [Fact]
    public void NormalizePlayerTrackLanguage_Does_Not_Mislabel_Tizen_PtPt_As_Portugal()
    {
        // Tizen mm-player maps generic ISO-639-2 "por" to "pt_PT"/"pt-PT"
        Assert.Equal("pt", TrackLanguageHelper.NormalizePlayerTrackLanguage("pt_PT"));
        Assert.Equal("Português", TrackLanguageHelper.FormatLanguageName(TrackLanguageHelper.NormalizePlayerTrackLanguage("pt-PT")));

        // Stream tagged Dublado/PT-BR promotes generic Tizen pt_PT to pt-br
        Assert.Equal("pt-br", TrackLanguageHelper.NormalizePlayerTrackLanguage("pt_PT", streamHint: "1080p Dublado PT-BR"));
        Assert.Equal("Português (Brasil)", TrackLanguageHelper.FormatLanguageName(TrackLanguageHelper.NormalizePlayerTrackLanguage("pt_PT", streamHint: "1080p Dublado")));

        // Explicit European Portuguese track name still resolves to pt-pt
        Assert.Equal("pt-pt", TrackLanguageHelper.NormalizePlayerTrackLanguage("por", trackName: "Português (Portugal)"));

        // Substring trap (" eu" inside "EUA" / "Europa") must NOT trigger pt-pt
        Assert.Equal("pt", TrackLanguageHelper.DetectTrackLanguageVariant("por", "Português - EUA"));
    }
}
