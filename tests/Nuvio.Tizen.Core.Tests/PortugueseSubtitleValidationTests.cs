using System.Text;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Subtitles;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class PortugueseSubtitleValidationTests
{
    [Theory]
    [InlineData("pt-BR", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr)]
    [InlineData("pt_br", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr)]
    [InlineData("pob", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr)]
    [InlineData("pb", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr)]
    [InlineData("ptbr", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr)]
    [InlineData("pt", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt)]
    [InlineData("por", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt)]
    [InlineData("port", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt)]
    [InlineData("pt-PT", null, null, TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt)]
    [InlineData("po", null, null, TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable)]
    [InlineData("und", null, null, TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable)]
    [InlineData("unk", null, null, TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable)]
    [InlineData("", "Legenda Externa", null, TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable)]
    [InlineData(null, "Subtitle 1", null, TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable)]
    [InlineData("sub01", null, null, TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable)]
    [InlineData("en", null, null, TrackLanguageHelper.PortugueseCandidateTier.OtherKnownLanguage)]
    [InlineData("eng", null, null, TrackLanguageHelper.PortugueseCandidateTier.OtherKnownLanguage)]
    [InlineData("es", null, null, TrackLanguageHelper.PortugueseCandidateTier.OtherKnownLanguage)]
    [InlineData("pl", null, null, TrackLanguageHelper.PortugueseCandidateTier.OtherKnownLanguage)]
    [InlineData("pol", null, null, TrackLanguageHelper.PortugueseCandidateTier.OtherKnownLanguage)]
    [InlineData("ja", null, null, TrackLanguageHelper.PortugueseCandidateTier.OtherKnownLanguage)]
    public void ClassifyPortugueseCandidate_AssignsExpectedTier(
        string? lang,
        string? label,
        string? url,
        TrackLanguageHelper.PortugueseCandidateTier expected)
    {
        var tier = TrackLanguageHelper.ClassifyPortugueseCandidate(lang, label, url);
        Assert.Equal(expected, tier);
    }

    [Fact]
    public void FindAmbiguousEmbeddedSubtitle_PrioritizesPoOverUndAndNonForced()
    {
        var tracks = new List<PlayerTrackOption>
        {
            new() { Index = 0, Language = "eng", Label = "Inglês" },
            new() { Index = 1, Language = "und", Label = "Faixa 2 (Forced)", IsForced = true },
            new() { Index = 2, Language = "und", Label = "Faixa 3" },
            new() { Index = 3, Language = "po", Label = "PO (Faixa 4)" }
        };

        var picked = TrackLanguageHelper.FindAmbiguousEmbeddedSubtitle(tracks, preferForced: false);

        Assert.NotNull(picked);
        Assert.Equal(3, picked!.Index);
    }

    [Fact]
    public void AnalyzeCues_DetectsPortugueseBrazil_EvenWhenTaggedAsPoOrUnd()
    {
        var srt = """
                  1
                  00:00:01,000 --> 00:00:04,000
                  Você não sabe o que está acontecendo aqui agora.

                  2
                  00:00:05,000 --> 00:00:08,000
                  Eu vou fazer isso pra gente resolver tudo bem rápido.

                  3
                  00:00:09,000 --> 00:00:13,000
                  Cadê o meu celular? Também não encontrei minha mochila no ônibus.

                  4
                  00:00:14,000 --> 00:00:18,000
                  Então vamos tentar falar com eles depois, porque ninguém vai esperar.
                  """;

        var cues = SubtitleParser.ParseToList(srt);
        var result = PortugueseSubtitleValidator.AnalyzeCues(cues);

        Assert.True(result.IsPortuguese);
        Assert.Equal(PortugueseVariant.Brazil, result.Variant);
        Assert.True(result.Confidence >= 0.8);
    }

    [Fact]
    public void AnalyzeCues_DetectsPortuguesePortugal()
    {
        var srt = """
                  1
                  00:00:01,000 --> 00:00:04,000
                  Tu estás mesmo a falar a sério? Não vais acreditar nisto.

                  2
                  00:00:05,000 --> 00:00:09,000
                  Onde deixaste o teu telemóvel? Também não o vi no autocarro.

                  3
                  00:00:10,000 --> 00:00:14,000
                  De facto, isto é muito fixe, podes vir connosco agora porque tudo está pronto.

                  4
                  00:00:15,000 --> 00:00:19,000
                  Quem sabe o que eles vão fazer depois, mas eu quero falar contigo.
                  """;

        var cues = SubtitleParser.ParseToList(srt);
        var result = PortugueseSubtitleValidator.AnalyzeCues(cues);

        Assert.True(result.IsPortuguese);
        Assert.Equal(PortugueseVariant.Portugal, result.Variant);
    }

    [Fact]
    public void AnalyzeCues_DoesNotMisclassifyPeriodDramaPtBrAsPortugal()
    {
        var srt = """
                  1
                  00:00:01,000 --> 00:00:04,000
                  Não sei onde estás agora, mas quero falar contigo hoje sobre isso.

                  2
                  00:00:05,000 --> 00:00:09,000
                  Tu tens muita coragem, mas vais precisar de ajuda aqui no palácio.

                  3
                  00:00:10,000 --> 00:00:14,000
                  Tudo bem, vamos fazer como ela disse porque não temos outra escolha.
                  """;

        var cues = SubtitleParser.ParseToList(srt);
        var result = PortugueseSubtitleValidator.AnalyzeCues(cues);

        Assert.True(result.IsPortuguese);
        Assert.NotEqual(PortugueseVariant.Portugal, result.Variant);
    }

    [Fact]
    public void AnalyzeCues_RejectsPolishSubtitleTaggedAsPo()
    {
        var srt = """
                  1
                  00:00:01,000 --> 00:00:04,000
                  Nie wiem, co się tutaj dzieje, ale to jest bardzo dziwne.

                  2
                  00:00:05,000 --> 00:00:09,000
                  Czy możesz mi powiedzieć, jak do tego doszło przez całą noc?

                  3
                  00:00:10,000 --> 00:00:14,000
                  Tak, tylko nie mów nikomu, że byliśmy na tym miejscu od rana.
                  """;

        var cues = SubtitleParser.ParseToList(srt);
        var result = PortugueseSubtitleValidator.AnalyzeCues(cues);

        Assert.False(result.IsPortuguese);
        Assert.Equal("pl", result.DetectedForeignHint);
    }

    [Fact]
    public void AnalyzeCues_RejectsSpanishFalsePositiveTaggedAsPor()
    {
        var srt = """
                  1
                  00:00:01,000 --> 00:00:04,000
                  ¿Por qué no me dijiste nada antes? ¡Esto es muy peligroso!

                  2
                  00:00:05,000 --> 00:00:09,000
                  Pero nosotros también tenemos que hablar con el señor ahora mismo.

                  3
                  00:00:10,000 --> 00:00:15,000
                  Entonces, ¿dónde están las llaves y los documentos del coche? No puedo esperar aquí.
                  """;

        var cues = SubtitleParser.ParseToList(srt);
        var result = PortugueseSubtitleValidator.AnalyzeCues(cues);

        Assert.False(result.IsPortuguese);
        Assert.Equal("es", result.DetectedForeignHint);
    }

    [Fact]
    public void AnalyzeCues_RejectsEnglishSubtitleOrErrorPayload()
    {
        var srt = """
                  1
                  00:00:01,000 --> 00:00:04,000
                  What are you doing here? They said this was not supposed to happen.

                  2
                  00:00:05,000 --> 00:00:09,000
                  I just know that we have to leave from there with your bag right now.

                  3
                  00:00:10,000 --> 00:00:14,000
                  Could you tell them what they would have done without you?
                  """;

        var cues = SubtitleParser.ParseToList(srt);
        var result = PortugueseSubtitleValidator.AnalyzeCues(cues);

        Assert.False(result.IsPortuguese);
        Assert.Equal("en", result.DetectedForeignHint);
    }

    [Fact]
    public void DecodeBytes_FallsBackToWindows1252AndPreservesPortugueseAccents()
    {
        const string expected = "Não sei se você está bem — coração e ação!";
        byte[] cp1252Bytes = EncodeAsWindows1252(expected);

        var decoded = PortugueseSubtitleValidator.DecodeBytes(cp1252Bytes);

        Assert.Equal(expected, decoded);
    }

    [Fact]
    public void DecodeBytes_DecodesUtf8WithBomCleanly()
    {
        const string expected = "Atenção: não esqueça de você!";
        var payload = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(expected)).ToArray();

        var decoded = PortugueseSubtitleValidator.DecodeBytes(payload);

        Assert.Equal(expected, decoded);
    }

    [Fact]
    public void AnalyzeCues_IgnoresUploaderCreditsAndHtmlTags()
    {
        var srt = """
                  1
                  00:00:01,000 --> 00:00:03,000
                  <i>Subtitles by OpenSubtitles.org</i>

                  2
                  00:00:04,000 --> 00:00:06,000
                  Synced by uploader https://example.com

                  3
                  00:00:07,000 --> 00:00:11,000
                  <b>Você não vai acreditar</b> no que está acontecendo aqui agora.

                  4
                  00:00:12,000 --> 00:00:16,000
                  {\an8}Também precisamos falar com eles depois porque tudo mudou muito.

                  5
                  00:00:17,000 --> 00:00:21,000
                  Então vamos fazer isso logo pra gente conseguir chegar antes da noite.
                  """;

        var cues = SubtitleParser.ParseToList(srt);
        var result = PortugueseSubtitleValidator.AnalyzeCues(cues);

        Assert.True(result.IsPortuguese);
        Assert.Equal(PortugueseVariant.Brazil, result.Variant);
    }

    [Fact]
    public void SubtitleParser_ParseToListDoesNotMutateActiveParserUntilReplaceCues()
    {
        var parser = new SubtitleParser();
        parser.LoadFromString("""
                              1
                              00:00:01,000 --> 00:00:04,000
                              Legenda original ativa.
                              """);

        var probedCues = SubtitleParser.ParseToList("""
                                                    1
                                                    00:00:01,000 --> 00:00:04,000
                                                    Nova legenda verificada.
                                                    """);

        // Antes de ReplaceCues, o parser ativo permanece intacto
        Assert.Equal("Legenda original ativa.", parser.FindActiveText(2_000));

        parser.ReplaceCues(probedCues);

        Assert.Equal("Nova legenda verificada.", parser.FindActiveText(2_000));
    }

    private static byte[] EncodeAsWindows1252(string text)
    {
        var bytes = new byte[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bytes[i] = c switch
            {
                '\u2014' => 0x97, // em-dash
                '\u2013' => 0x96, // en-dash
                '\u20AC' => 0x80, // euro
                <= '\u00FF' => (byte)c,
                _ => (byte)'?'
            };
        }
        return bytes;
    }
}