using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Localization;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

[Collection("Localization")]
public sealed class LocalizationTests
{
    private static readonly Regex PlaceholderRegex = new(@"\{\d+\}", RegexOptions.Compiled);

    [Fact]
    public void AllSupportedLanguages_LoadNonEmptyAndShareExactKeys()
    {
        var baseline = L.GetDictionary("pt-BR");
        Assert.NotEmpty(baseline);

        foreach (var lang in L.SupportedLanguages)
        {
            var dict = L.GetDictionary(lang.Code);
            Assert.NotEmpty(dict);

            var missing = baseline.Keys.Except(dict.Keys, StringComparer.Ordinal).ToList();
            var extra = dict.Keys.Except(baseline.Keys, StringComparer.Ordinal).ToList();

            Assert.True(missing.Count == 0, $"Language '{lang.Code}' is missing keys: {string.Join(", ", missing)}");
            Assert.True(extra.Count == 0, $"Language '{lang.Code}' has unexpected extra keys: {string.Join(", ", extra)}");

            foreach (var (key, value) in dict)
            {
                Assert.False(string.IsNullOrWhiteSpace(value), $"Language '{lang.Code}' has empty value for key '{key}'");

                var expectedPlaceholders = PlaceholderRegex.Matches(baseline[key]).Select(m => m.Value).OrderBy(v => v).ToList();
                var actualPlaceholders = PlaceholderRegex.Matches(value).Select(m => m.Value).OrderBy(v => v).ToList();
                Assert.Equal(expectedPlaceholders, actualPlaceholders);
            }
        }
    }

    [Fact]
    public void SetLanguage_SwitchesTranslationsAndFormatsSafely()
    {
        try
        {
            L.SetLanguage("en-US");
            Assert.Equal("en", L.CurrentLanguage);
            Assert.Equal("Home", L.T("nav.home"));
            Assert.Equal("Season 2", L.F("detail.season_n", 2));

            L.SetLanguage("es-419");
            Assert.Equal("es", L.CurrentLanguage);
            Assert.Equal("Inicio", L.T("nav.home"));
            Assert.Equal("Temporada 3", L.F("detail.season_n", 3));

            L.SetLanguage("pt");
            Assert.Equal("pt-BR", L.CurrentLanguage);
            Assert.Equal("Início", L.T("nav.home"));
            Assert.Equal("missing.unknown.key", L.T("missing.unknown.key"));
        }
        finally
        {
            L.SetLanguage(L.DefaultLanguage);
        }
    }
}
