using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Localization;

namespace Nuvio.Tizen.Core.Metadata;

public sealed record ParentalGuideInfo(
    string? Nudity,
    string? Violence,
    string? Profanity,
    string? Alcohol,
    string? Frightening)
{
    public bool HasAny =>
        !string.IsNullOrWhiteSpace(Nudity) ||
        !string.IsNullOrWhiteSpace(Violence) ||
        !string.IsNullOrWhiteSpace(Profanity) ||
        !string.IsNullOrWhiteSpace(Alcohol) ||
        !string.IsNullOrWhiteSpace(Frightening);

    public List<string> ToLocalizedDescriptors(int maxCount = 3)
    {
        var raw = new (string Key, string? Severity)[]
        {
            ("parental.violence", Violence),
            ("parental.sexual", Nudity),
            ("parental.profanity", Profanity),
            ("parental.drugs", Alcohol),
            ("parental.frightening", Frightening)
        };

        static int Rank(string? sev) => (sev ?? string.Empty).ToLowerInvariant() switch
        {
            "severe" => 3,
            "moderate" => 2,
            "mild" => 1,
            _ => 0
        };

        static string FormatSeverity(string sev) => sev.ToLowerInvariant() switch
        {
            "severe" => L.T("parental.severity_severe"),
            "moderate" => L.T("parental.severity_moderate"),
            "mild" => L.T("parental.severity_mild"),
            _ => sev
        };

        return raw
            .Where(x => Rank(x.Severity) > 0)
            .OrderByDescending(x => Rank(x.Severity))
            .Take(maxCount)
            .Select(x => $"{L.T(x.Key)} ({FormatSeverity(x.Severity!)})")
            .ToList();
    }
}

/// <summary>
/// Portado de ParentalGuideRepository.kt / ParentalGuideApi.kt (NuvioTV Android).
/// Consulta descritores reais de classificação parental por IMDb ID com cache em RAM e timeout curto.
/// </summary>
public sealed class ParentalGuideClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _baseUrl;
    private readonly ConcurrentDictionary<string, ParentalGuideInfo> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ParentalGuideClient(HttpClient? httpClient = null, string baseUrl = "https://api.tiffara.com")
    {
        _baseUrl = baseUrl.TrimEnd('/');
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "NuvioTV-Tizen/0.1.1");
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public async Task<ParentalGuideInfo?> GetParentalGuideAsync(string? imdbId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imdbId)) return null;
        var clean = imdbId.Trim().Split(':')[0];
        if (!clean.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return null;

        if (_cache.TryGetValue(clean, out var cached))
        {
            return cached.HasAny ? cached : null;
        }

        try
        {
            using var resp = await _http.GetAsync($"{_baseUrl}/titles/{Uri.EscapeDataString(clean)}/parentsGuide", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            if (root?["parentsGuide"] is not JsonArray categories || categories.Count == 0) return null;

            var byCat = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in categories.OfType<JsonObject>())
            {
                var name = c["category"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(name)) byCat[name] = c;
            }

            var info = new ParentalGuideInfo(
                Nudity: ResolveSeverity(byCat.GetValueOrDefault("SEXUAL_CONTENT")),
                Violence: ResolveSeverity(byCat.GetValueOrDefault("VIOLENCE")),
                Profanity: ResolveSeverity(byCat.GetValueOrDefault("PROFANITY")),
                Alcohol: ResolveSeverity(byCat.GetValueOrDefault("ALCOHOL_DRUGS")),
                Frightening: ResolveSeverity(byCat.GetValueOrDefault("FRIGHTENING_INTENSE_SCENES")));

            _cache[clean] = info;
            return info.HasAny ? info : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveSeverity(JsonObject? category)
    {
        if (category?["severityBreakdowns"] is not JsonArray breakdowns || breakdowns.Count == 0)
            return null;

        int noneVotes = 0;
        string? bestLevel = null;
        int bestVotes = 0;

        foreach (var b in breakdowns.OfType<JsonObject>())
        {
            var level = b["severityLevel"]?.GetValue<string>()?.Trim().ToLowerInvariant();
            int votes = b["voteCount"]?.GetValue<int?>() ?? 0;
            if (string.IsNullOrWhiteSpace(level)) continue;

            if (level == "none")
            {
                noneVotes = votes;
            }
            else if (votes > bestVotes)
            {
                bestVotes = votes;
                bestLevel = level;
            }
        }

        return bestLevel is not null && bestVotes > noneVotes ? bestLevel : null;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
