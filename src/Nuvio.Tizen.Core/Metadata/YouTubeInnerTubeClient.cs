using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Metadata;

/// <summary>
/// Native C# YouTube InnerTube extractor ported from NuvioTV Android's InAppYouTubeExtractor.kt:
/// - Resolves official TMDB/YouTube trailers directly into hardware-playable single URLs
///   (prefers 1080p/4K HLS master manifests with audio + dubs, then progressive MP4)
/// - Extracts YouTube WebVTT caption tracks (manual PT-BR -> auto PT -> translated tlang=pt from EN)
///   so trailers ALWAYS play dubbed or subtitled according to the user's language inside our player.
/// </summary>
public sealed class YouTubeInnerTubeClient : IDisposable
{
    private const string FallbackApiKey = "AIzaSyAO_FJ2SlqU8Q4STEHLGCilw_Y9_11qcW8";
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Linux; Android 12; Android TV) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36";

    private static readonly Regex VideoIdRegex = new(@"^[a-zA-Z0-9_-]{11}$", RegexOptions.Compiled);
    private static readonly Regex ApiKeyRegex = new(@"""INNERTUBE_API_KEY"":""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex VisitorDataRegex = new(@"""VISITOR_DATA"":""([^""]+)""", RegexOptions.Compiled);

    private sealed record InnerTubeProfile(
        string Key,
        string ClientId,
        string ClientVersion,
        string UserAgent,
        Func<string, string, JsonObject> BuildClientContext);

    private static readonly InnerTubeProfile[] Profiles =
    {
        new(
            Key: "visionos",
            ClientId: "101",
            ClientVersion: "1.02",
            UserAgent: "Mozilla/5.0 (Macintosh; Intel Mac OS X 15_7_3) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/26.0 Safari/605.1.15",
            BuildClientContext: (hl, gl) => new JsonObject
            {
                ["clientName"] = "VISIONOS",
                ["clientVersion"] = "1.02",
                ["deviceMake"] = "Nuvio",
                ["deviceModel"] = "RealityDevice17,1",
                ["osName"] = "visionOS",
                ["osVersion"] = "26.5.23O471",
                ["hl"] = hl,
                ["gl"] = gl
            }),
        new(
            Key: "ios",
            ClientId: "5",
            ClientVersion: "20.10.1",
            UserAgent: "com.google.ios.youtube/20.10.1 (iPhone16,2; U; CPU iOS 17_4 like Mac OS X)",
            BuildClientContext: (hl, gl) => new JsonObject
            {
                ["clientName"] = "IOS",
                ["clientVersion"] = "20.10.1",
                ["deviceModel"] = "iPhone16,2",
                ["osName"] = "iPhone",
                ["osVersion"] = "17.4.0.21E219",
                ["platform"] = "MOBILE",
                ["hl"] = hl,
                ["gl"] = gl
            }),
        new(
            Key: "android",
            ClientId: "3",
            ClientVersion: "20.10.35",
            UserAgent: "com.google.android.youtube/20.10.35 (Linux; U; Android 14; pt_BR) gzip",
            BuildClientContext: (hl, gl) => new JsonObject
            {
                ["clientName"] = "ANDROID",
                ["clientVersion"] = "20.10.35",
                ["osName"] = "Android",
                ["osVersion"] = "14",
                ["platform"] = "MOBILE",
                ["androidSdkVersion"] = 34,
                ["hl"] = hl,
                ["gl"] = gl
            })
    };

    public sealed record ResolvedTrailerStream(
        string VideoId,
        string PlaybackUrl,
        string? Title,
        bool IsHls,
        string AudioLanguageHint,
        List<ExternalSubtitleItem> Captions,
        Dictionary<string, string> Headers,
        string? FilteredHlsManifest = null,
        int? ResolvedHeight = null);

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _youtubeOrigin;
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private readonly ConcurrentDictionary<string, (ResolvedTrailerStream Stream, DateTimeOffset CachedAt)> _cache = new(StringComparer.Ordinal);

    private string? _cachedApiKey;
    private string? _cachedVisitorData;
    private DateTimeOffset _configFetchedAt = DateTimeOffset.MinValue;

    public YouTubeInnerTubeClient(HttpClient? httpClient = null, string youtubeOrigin = "https://www.youtube.com")
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        })
        {
            Timeout = TimeSpan.FromSeconds(18)
        };
        _youtubeOrigin = youtubeOrigin.TrimEnd('/');
    }

    public static string? ExtractVideoId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var trimmed = input.Trim();
        if (VideoIdRegex.IsMatch(trimmed)) return trimmed;

        var normalized = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "https://" + trimmed;

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)) return null;

        if (uri.Host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            var seg = uri.AbsolutePath.Trim('/').Split('/')[0];
            return VideoIdRegex.IsMatch(seg) ? seg : null;
        }

        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in query)
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("v", StringComparison.OrdinalIgnoreCase))
            {
                var v = Uri.UnescapeDataString(kv[1]);
                if (VideoIdRegex.IsMatch(v)) return v;
            }
        }

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 && segments[0] is "embed" or "shorts" or "live" && VideoIdRegex.IsMatch(segments[1]))
        {
            return segments[1];
        }

        return null;
    }

    public async Task<ResolvedTrailerStream?> ResolveTrailerAsync(
        string youtubeKeyOrUrl,
        string preferredLanguage = "pt",
        string? knownVideoLanguage = null,
        CancellationToken ct = default)
    {
        var videoId = ExtractVideoId(youtubeKeyOrUrl);
        if (string.IsNullOrWhiteSpace(videoId)) return null;

        var prefLang = NormalizeShortLang(preferredLanguage);
        var cacheKey = $"{videoId}|{prefLang}";
        if (_cache.TryGetValue(cacheKey, out var cached) &&
            DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromHours(2))
        {
            return cached.Stream;
        }

        var (hl, gl) = prefLang == "pt" ? ("pt", "BR") : (prefLang, "US");
        var (apiKey, visitorData) = await EnsureWatchConfigAsync(forceRefresh: false, ct).ConfigureAwait(false);

        var resolved = await TryProfilesAsync(videoId, apiKey, visitorData, hl, gl, prefLang, knownVideoLanguage, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            // Retry once with refreshed watch visitor data if all clients asked to sign in
            (apiKey, visitorData) = await EnsureWatchConfigAsync(forceRefresh: true, ct).ConfigureAwait(false);
            resolved = await TryProfilesAsync(videoId, apiKey, visitorData, hl, gl, prefLang, knownVideoLanguage, ct).ConfigureAwait(false);
        }

        if (resolved is not null)
        {
            if (_cache.Count > 32) _cache.Clear();
            _cache[cacheKey] = (resolved, DateTimeOffset.UtcNow);
        }

        return resolved;
    }

    private async Task<ResolvedTrailerStream?> TryProfilesAsync(
        string videoId,
        string apiKey,
        string? visitorData,
        string hl,
        string gl,
        string prefLang,
        string? knownVideoLanguage,
        CancellationToken ct)
    {
        string? bestHls = null;
        string? bestHlsUa = null;
        string? bestProgUrl = null;
        string? bestProgUa = null;
        int bestProgHeight = -1;
        string? resolvedTitle = null;
        var captions = new List<ExternalSubtitleItem>();
        string audioLangHint = string.IsNullOrWhiteSpace(knownVideoLanguage) ? "en" : knownVideoLanguage!;

        foreach (var profile in Profiles)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var root = await FetchPlayerResponseAsync(apiKey, videoId, profile, visitorData, hl, gl, ct).ConfigureAwait(false);
                if (root is null) continue;

                var status = root["playabilityStatus"]?["status"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(status) && !status.Equals("OK", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                resolvedTitle ??= root["videoDetails"]?["title"]?.GetValue<string>();

                if (captions.Count == 0)
                {
                    captions = ParseCaptionTracks(root, prefLang);
                }

                var streamingData = root["streamingData"] as JsonObject;
                if (streamingData is null) continue;

                // Detect if a dubbed/default audio track in preferred language exists in adaptiveFormats
                if (streamingData["adaptiveFormats"] is JsonArray adaptiveArr)
                {
                    foreach (var fmt in adaptiveArr.OfType<JsonObject>())
                    {
                        var audioTrack = fmt["audioTrack"] as JsonObject;
                        if (audioTrack is null) continue;
                        var id = audioTrack["id"]?.GetValue<string>() ?? string.Empty;
                        var isDefault = audioTrack["audioIsDefault"]?.GetValue<bool?>() ?? false;
                        if (isDefault && !string.IsNullOrWhiteSpace(id))
                        {
                            var langPart = id.Split('.')[0];
                            if (!string.IsNullOrWhiteSpace(langPart)) audioLangHint = langPart;
                        }
                        if (id.StartsWith(prefLang, StringComparison.OrdinalIgnoreCase))
                        {
                            audioLangHint = prefLang;
                        }
                    }
                }

                // 1. Prefer HLS master manifest (carries 1080p/4K video + audio + multi-audio renditions in 1 URL for Tizen AVPlay!)
                var hls = streamingData["hlsManifestUrl"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(hls) && string.IsNullOrWhiteSpace(bestHls))
                {
                    bestHls = hls;
                    bestHlsUa = profile.UserAgent;
                }

                // 2. Collect highest-resolution progressive MP4 (combined video+audio) as reliable fallback
                if (streamingData["formats"] is JsonArray formatsArr)
                {
                    foreach (var fmt in formatsArr.OfType<JsonObject>())
                    {
                        var url = fmt["url"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(url)) continue;
                        var mime = fmt["mimeType"]?.GetValue<string>() ?? string.Empty;
                        if (!string.IsNullOrEmpty(mime) && !mime.Contains("video/", StringComparison.OrdinalIgnoreCase)) continue;
                        if (mime.Contains("webm", StringComparison.OrdinalIgnoreCase) && bestProgHeight >= 360) continue;

                        int height = fmt["height"]?.GetValue<int?>() ?? 0;
                        if (height > bestProgHeight)
                        {
                            bestProgHeight = height;
                            bestProgUrl = url;
                            bestProgUa = profile.UserAgent;
                        }
                    }
                }

                // Stop early as soon as we have an HLS master playlist (best quality for Tizen TV)
                if (!string.IsNullOrWhiteSpace(bestHls))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Try next InnerTube client profile
            }
        }

        string? chosenUrl = bestHls ?? bestProgUrl;
        if (string.IsNullOrWhiteSpace(chosenUrl)) return null;

        bool isHls = !string.IsNullOrWhiteSpace(bestHls);
        var chosenUa = isHls ? (bestHlsUa ?? DefaultUserAgent) : (bestProgUa ?? DefaultUserAgent);

        string? filteredHls = null;
        int? resolvedHeight = isHls ? null : (bestProgHeight > 0 ? bestProgHeight : null);
        if (isHls && !string.IsNullOrWhiteSpace(bestHls))
        {
            var (manifest, pickedH) = await TryFetchAndFilterHlsMasterAsync(bestHls!, chosenUa, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(manifest))
            {
                filteredHls = manifest;
                resolvedHeight = pickedH;
            }
        }

        return new ResolvedTrailerStream(
            VideoId: videoId,
            PlaybackUrl: chosenUrl!,
            Title: resolvedTitle,
            IsHls: isHls,
            AudioLanguageHint: audioLangHint,
            Captions: captions,
            Headers: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = chosenUa
            },
            FilteredHlsManifest: filteredHls,
            ResolvedHeight: resolvedHeight);
    }

    private async Task<(string? Manifest, int? Height)> TryFetchAndFilterHlsMasterAsync(
        string masterUrl,
        string userAgent,
        CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, masterUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, null);

            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw) || !raw.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                return (null, null);
            }

            var filtered = FilterHlsMasterToHighestQuality(raw, out int? pickedHeight);
            return (filtered, pickedHeight);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? FilterHlsMasterToHighestQuality(string rawManifest, out int? pickedHeight)
    {
        pickedHeight = null;
        var lines = rawManifest.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var headerLines = new List<string>();
        var variants = new List<(string InfLine, string UriLine, int Width, int Height, long Bandwidth, string Codecs)>();

        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (trimmed.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                string? uriLine = null;
                while (i + 1 < lines.Length)
                {
                    var next = lines[++i].Trim();
                    if (string.IsNullOrEmpty(next)) continue;
                    uriLine = next;
                    break;
                }
                if (string.IsNullOrWhiteSpace(uriLine) || uriLine.StartsWith('#')) continue;

                int w = 0, h = 0;
                var resMatch = Regex.Match(trimmed, @"RESOLUTION=(\d+)x(\d+)", RegexOptions.IgnoreCase);
                if (resMatch.Success)
                {
                    int.TryParse(resMatch.Groups[1].Value, out w);
                    int.TryParse(resMatch.Groups[2].Value, out h);
                }
                long bw = 0;
                var bwMatch = Regex.Match(trimmed, @"BANDWIDTH=(\d+)", RegexOptions.IgnoreCase);
                if (bwMatch.Success)
                {
                    long.TryParse(bwMatch.Groups[1].Value, out bw);
                }
                var codecMatch = Regex.Match(trimmed, @"CODECS=""([^""]+)""", RegexOptions.IgnoreCase);
                var codecs = codecMatch.Success ? codecMatch.Groups[1].Value : string.Empty;

                variants.Add((trimmed, uriLine, w, h, bw, codecs));
            }
            else if (!trimmed.StartsWith("#EXT-X-I-FRAME-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                headerLines.Add(trimmed);
            }
        }

        if (variants.Count == 0) return null;

        // Rank variants so Samsung Tizen AVPlay starts immediately in crisp 1080p (or highest >=720p) H.264/HEVC
        // instead of starting on the lowest 144p/240p/360p HLS rung.
        static long ScoreVariant((string InfLine, string UriLine, int Width, int Height, long Bandwidth, string Codecs) v)
        {
            long score = 0;
            bool isH264 = v.Codecs.Contains("avc1", StringComparison.OrdinalIgnoreCase);
            bool isHevc = v.Codecs.Contains("hvc1", StringComparison.OrdinalIgnoreCase) ||
                          v.Codecs.Contains("hev1", StringComparison.OrdinalIgnoreCase);
            bool isAv1OrVp9 = v.Codecs.Contains("av01", StringComparison.OrdinalIgnoreCase) ||
                              v.Codecs.Contains("vp09", StringComparison.OrdinalIgnoreCase) ||
                              v.Codecs.Contains("vp9", StringComparison.OrdinalIgnoreCase);

            if (isH264) score += 100_000_000L;
            else if (isHevc) score += 90_000_000L;
            else if (!isAv1OrVp9) score += 50_000_000L;

            // Prefer 1080p first (instant hardware decode on Tizen 9/10), then 1440p/2160p, then 720p, never 360p if HD exists
            if (v.Height >= 1000 && v.Height <= 1150) score += 20_000_000L;
            else if (v.Height > 1150 && v.Height <= 2200) score += 18_000_000L;
            else if (v.Height >= 700) score += 12_000_000L;
            else score += v.Height * 10_000L;

            score += Math.Min(v.Bandwidth, 50_000_000L) / 10L;
            return score;
        }

        var best = variants.OrderByDescending(ScoreVariant).First();
        pickedHeight = best.Height > 0 ? best.Height : null;

        var sb = new StringBuilder(rawManifest.Length);
        if (headerLines.Count == 0 || !headerLines[0].Equals("#EXTM3U", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("#EXTM3U\n");
        }
        foreach (var h in headerLines)
        {
            sb.Append(h).Append('\n');
        }
        sb.Append(best.InfLine).Append('\n');
        sb.Append(best.UriLine).Append('\n');
        return sb.ToString();
    }

    private async Task<JsonObject?> FetchPlayerResponseAsync(
        string apiKey,
        string videoId,
        InnerTubeProfile profile,
        string? visitorData,
        string hl,
        string gl,
        CancellationToken ct)
    {
        var endpoint = $"{_youtubeOrigin}/youtubei/v1/player?key={Uri.EscapeDataString(apiKey)}";
        var payload = new JsonObject
        {
            ["videoId"] = videoId,
            ["contentCheckOk"] = true,
            ["racyCheckOk"] = true,
            ["context"] = new JsonObject
            {
                ["client"] = profile.BuildClientContext(hl, gl)
            },
            ["playbackContext"] = new JsonObject
            {
                ["contentPlaybackContext"] = new JsonObject
                {
                    ["html5Preference"] = "HTML5_PREF_WANTS"
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
        req.Headers.TryAddWithoutValidation("Accept-Language", hl == "pt" ? "pt-BR,pt;q=0.9,en;q=0.7" : "en-US,en;q=0.9");
        req.Headers.TryAddWithoutValidation("Origin", _youtubeOrigin);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Name", profile.ClientId);
        req.Headers.TryAddWithoutValidation("X-YouTube-Client-Version", profile.ClientVersion);
        if (!string.IsNullOrWhiteSpace(visitorData))
        {
            req.Headers.TryAddWithoutValidation("X-Goog-Visitor-Id", visitorData);
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonNode.Parse(body) as JsonObject;
    }

    private async Task<(string ApiKey, string? VisitorData)> EnsureWatchConfigAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && !string.IsNullOrWhiteSpace(_cachedApiKey) &&
            DateTimeOffset.UtcNow - _configFetchedAt < TimeSpan.FromHours(3))
        {
            return (_cachedApiKey!, _cachedVisitorData);
        }

        await _configGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && !string.IsNullOrWhiteSpace(_cachedApiKey) &&
                DateTimeOffset.UtcNow - _configFetchedAt < TimeSpan.FromHours(3))
            {
                return (_cachedApiKey!, _cachedVisitorData);
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{_youtubeOrigin}/watch?v=dQw4w9WgXcQ&hl=pt-BR");
                req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
                req.Headers.TryAddWithoutValidation("Accept-Language", "pt-BR,pt;q=0.9,en;q=0.7");
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var keyMatch = ApiKeyRegex.Match(html);
                    var visitorMatch = VisitorDataRegex.Match(html);
                    _cachedApiKey = keyMatch.Success ? keyMatch.Groups[1].Value : FallbackApiKey;
                    _cachedVisitorData = visitorMatch.Success ? visitorMatch.Groups[1].Value : null;
                    _configFetchedAt = DateTimeOffset.UtcNow;
                    return (_cachedApiKey, _cachedVisitorData);
                }
            }
            catch
            {
                // Fall back to embedded key below.
            }

            _cachedApiKey ??= FallbackApiKey;
            _configFetchedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(170);
            return (_cachedApiKey, _cachedVisitorData);
        }
        finally
        {
            _configGate.Release();
        }
    }

    public static List<ExternalSubtitleItem> ParseCaptionTracks(JsonObject playerResponse, string preferredLanguage = "pt")
    {
        var list = new List<ExternalSubtitleItem>();
        var tracks = playerResponse["captions"]?["playerCaptionsTracklistRenderer"]?["captionTracks"] as JsonArray;
        if (tracks is null) return list;

        var pref = NormalizeShortLang(preferredLanguage);
        bool hasPrefManualOrAuto = false;
        string? englishBaseUrl = null;
        string? firstBaseUrl = null;

        foreach (var node in tracks.OfType<JsonObject>())
        {
            var lang = node["languageCode"]?.GetValue<string>();
            var baseUrl = node["baseUrl"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(lang) || string.IsNullOrWhiteSpace(baseUrl)) continue;

            var isAsr = string.Equals(node["kind"]?.GetValue<string>(), "asr", StringComparison.OrdinalIgnoreCase);
            var vttUrl = EnsureVttUrl(baseUrl);
            var displayName = Subtitles.TrackLanguageHelper.FormatLanguageName(lang);
            if (isAsr) displayName += " (Auto)";

            list.Add(new ExternalSubtitleItem
            {
                Id = $"yt-{lang}-{(isAsr ? "asr" : "man")}",
                Url = vttUrl,
                Lang = lang,
                Label = displayName
            });

            if (lang.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
            {
                hasPrefManualOrAuto = true;
            }
            if (englishBaseUrl is null && lang.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            {
                englishBaseUrl = baseUrl;
            }
            firstBaseUrl ??= baseUrl;
        }

        // If YouTube had no native Portuguese captions, synthesize YouTube's official &tlang=pt VTT translation!
        if (!hasPrefManualOrAuto && !string.IsNullOrWhiteSpace(englishBaseUrl ?? firstBaseUrl))
        {
            var sourceBase = englishBaseUrl ?? firstBaseUrl!;
            var translatedUrl = AppendQueryParam(EnsureVttUrl(sourceBase), "tlang", pref);
            list.Insert(0, new ExternalSubtitleItem
            {
                Id = $"yt-tlang-{pref}",
                Url = translatedUrl,
                Lang = pref == "pt" ? "pt-BR" : pref,
                Label = $"{Subtitles.TrackLanguageHelper.FormatLanguageName(pref)} (Traduzida)"
            });
        }

        return list;
    }

    private static string EnsureVttUrl(string baseUrl) =>
        baseUrl.Contains("fmt=", StringComparison.OrdinalIgnoreCase)
            ? Regex.Replace(baseUrl, @"([?&])fmt=[^&]*", "$1fmt=vtt", RegexOptions.IgnoreCase)
            : AppendQueryParam(baseUrl, "fmt", "vtt");

    private static string AppendQueryParam(string url, string key, string value)
    {
        var sep = url.Contains('?') ? "&" : "?";
        return $"{url}{sep}{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
    }

    private static string NormalizeShortLang(string? lang)
    {
        var l = (lang ?? "pt").Trim().ToLowerInvariant();
        if (l.StartsWith("pt", StringComparison.Ordinal) || l is "por" or "pob") return "pt";
        if (l.StartsWith("en", StringComparison.Ordinal) || l == "eng") return "en";
        if (l.StartsWith("es", StringComparison.Ordinal) || l == "spa") return "es";
        return l.Length >= 2 ? l[..2] : "pt";
    }

    public void Dispose()
    {
        _configGate.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
