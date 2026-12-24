using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Streams;
using Nuvio.Tizen.Core.Subtitles;

namespace Nuvio.Tizen.Core.Addons;

/// <summary>
/// Stremio addon protocol client for Tizen: manifest, catalog (+ search), meta (+ episodes),
/// parallel stream discovery, and subtitle discovery.
/// </summary>
public sealed class StremioAddonClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private static readonly Regex TmdbIdInUrlRegex = new(@"tmdb_id(?:=|%3D)(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public StremioAddonClient(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "NuvioTV-Tizen/0.2");
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public static string CanonicalizeAddonUrl(string rawUrl)
    {
        var trimmed = (rawUrl ?? string.Empty).Trim().TrimEnd('/');
        int qIdx = trimmed.IndexOf('?');
        var path = qIdx >= 0 ? trimmed[..qIdx] : trimmed;
        var query = qIdx >= 0 ? trimmed[qIdx..] : string.Empty;

        const string suffix = "/manifest.json";
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^suffix.Length].TrimEnd('/');
        }
        else
        {
            path = path.TrimEnd('/');
        }

        return path + query;
    }

    public static string BuildAddonResourceUrl(string baseUrl, string relativeResourcePath)
    {
        var canonical = CanonicalizeAddonUrl(baseUrl);
        int qIdx = canonical.IndexOf('?');
        var path = qIdx >= 0 ? canonical[..qIdx].TrimEnd('/') : canonical.TrimEnd('/');
        var query = qIdx >= 0 ? canonical[qIdx..] : string.Empty;
        var rel = relativeResourcePath.TrimStart('/');
        return $"{path}/{rel}{query}";
    }

    public async Task<AddonManifest?> FetchManifestAsync(string addonUrl, CancellationToken ct = default)
    {
        var canonical = CanonicalizeAddonUrl(addonUrl);
        if (string.IsNullOrWhiteSpace(canonical))
        {
            return null;
        }

        var manifestUrl = BuildAddonResourceUrl(canonical, "manifest.json");
        using var resp = await _http.GetAsync(manifestUrl, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var root = JsonNode.Parse(json)?.AsObject();
        if (root is null)
        {
            return null;
        }

        var types = ReadStringList(root["types"]);
        var rootIdPrefixes = ReadStringList(root["idPrefixes"]);
        var resources = new List<string>();
        var streamTypes = new List<string>();
        var subtitleTypes = new List<string>();
        var metaTypes = new List<string>();
        var metaIdPrefixes = new List<string>();
        var streamIdPrefixes = new List<string>();

        if (root["resources"] is JsonArray resArr)
        {
            foreach (var item in resArr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var rName) && !string.IsNullOrWhiteSpace(rName))
                {
                    resources.Add(rName);
                }
                else if (item is JsonObject obj)
                {
                    var name = GetStr(obj, "name");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    resources.Add(name);
                    var rTypes = ReadStringList(obj["types"]);
                    var rPrefixes = ReadStringList(obj["idPrefixes"]);
                    if (name.Equals("stream", StringComparison.OrdinalIgnoreCase))
                    {
                        streamTypes.AddRange(rTypes);
                        streamIdPrefixes.AddRange(rPrefixes);
                    }
                    else if (name.Equals("subtitles", StringComparison.OrdinalIgnoreCase))
                    {
                        subtitleTypes.AddRange(rTypes);
                    }
                    else if (name.Equals("meta", StringComparison.OrdinalIgnoreCase))
                    {
                        metaTypes.AddRange(rTypes);
                        metaIdPrefixes.AddRange(rPrefixes);
                    }
                }
            }
        }

        var catalogs = new List<AddonCatalogDescriptor>();
        if (root["catalogs"] is JsonArray catArr)
        {
            foreach (var cat in catArr.OfType<JsonObject>())
            {
                var catId = GetStr(cat, "id");
                var catType = GetStr(cat, "type");
                var catName = GetStr(cat, "name");
                if (string.IsNullOrWhiteSpace(catId) || string.IsNullOrWhiteSpace(catType))
                {
                    continue;
                }

                bool hasSearch = false;
                bool isSearchOnly = false;
                bool requiresExtra = false;
                bool supportsSkip = false;

                var extraSupported = ReadStringList(cat["extraSupported"]);
                var extraRequired = ReadStringList(cat["extraRequired"]);
                int? pageSize = GetNullableInt(cat, "pageSize");

                if (extraSupported.Any(x => x.Equals("search", StringComparison.OrdinalIgnoreCase)))
                    hasSearch = true;
                if (extraSupported.Any(x => x.Equals("skip", StringComparison.OrdinalIgnoreCase)))
                    supportsSkip = true;

                if (extraRequired.Count > 0)
                {
                    requiresExtra = true;
                    if (extraRequired.Any(x => x.Equals("search", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasSearch = true;
                        isSearchOnly = true;
                    }
                }

                if (cat["extra"] is JsonArray extraArr)
                {
                    foreach (var rawEx in extraArr)
                    {
                        if (rawEx is JsonValue exVal && exVal.TryGetValue<string>(out var exStr))
                        {
                            if (exStr.Equals("search", StringComparison.OrdinalIgnoreCase)) hasSearch = true;
                            if (exStr.Equals("skip", StringComparison.OrdinalIgnoreCase)) supportsSkip = true;
                            continue;
                        }

                        if (rawEx is not JsonObject ex) continue;
                        var exName = GetStr(ex, "name");
                        bool isRequired = GetBool(ex, "isRequired");
                        if (exName.Equals("search", StringComparison.OrdinalIgnoreCase))
                        {
                            hasSearch = true;
                            if (isRequired) isSearchOnly = true;
                        }
                        if (exName.Equals("skip", StringComparison.OrdinalIgnoreCase))
                        {
                            supportsSkip = true;
                        }
                        if (isRequired)
                        {
                            requiresExtra = true;
                        }
                    }
                }

                catalogs.Add(new AddonCatalogDescriptor
                {
                    Id = catId,
                    Type = catType,
                    Name = string.IsNullOrWhiteSpace(catName) ? catId : catName,
                    HasSearch = hasSearch,
                    IsSearchOnly = isSearchOnly,
                    RequiresExtra = requiresExtra,
                    SupportsSkip = supportsSkip,
                    SkipStep = pageSize is > 0 ? pageSize.Value : 100
                });
            }
        }

        return new AddonManifest
        {
            BaseUrl = canonical,
            Id = GetStr(root, "id"),
            Name = string.IsNullOrWhiteSpace(GetStr(root, "name")) ? canonical : GetStr(root, "name"),
            Version = GetStr(root, "version"),
            Description = GetNullableStr(root, "description"),
            Types = types,
            Resources = resources.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            StreamTypes = streamTypes,
            SubtitleTypes = subtitleTypes,
            MetaTypes = metaTypes,
            IdPrefixes = rootIdPrefixes,
            MetaIdPrefixes = metaIdPrefixes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            StreamIdPrefixes = streamIdPrefixes.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Catalogs = catalogs
        };
    }

    public async Task<List<CatalogItem>> FetchCatalogAsync(
        string addonBaseUrl,
        string type,
        string catalogId,
        string? searchQuery = null,
        int skip = 0,
        CancellationToken ct = default)
    {
        var encodedType = Uri.EscapeDataString(type);
        var encodedCatalog = Uri.EscapeDataString(catalogId);

        var extraParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            extraParts.Add($"search={Uri.EscapeDataString(searchQuery.Trim())}");
        }
        if (skip > 0)
        {
            extraParts.Add($"skip={skip}");
        }

        var path = extraParts.Count == 0
            ? $"catalog/{encodedType}/{encodedCatalog}.json"
            : $"catalog/{encodedType}/{encodedCatalog}/{string.Join("&", extraParts)}.json";

        var url = BuildAddonResourceUrl(addonBaseUrl, path);
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new List<CatalogItem>();
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var root = JsonNode.Parse(json)?.AsObject();
        if (root?["metas"] is not JsonArray metas)
        {
            return new List<CatalogItem>();
        }

        var items = new List<CatalogItem>(metas.Count);
        foreach (var node in metas.OfType<JsonObject>())
        {
            var id = GetStr(node, "id");
            var name = GetStr(node, "name");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var rawPoster = GetNullableStr(node, "poster");
            var rawPosterFallback = GetNullableStr(node, "_rawPosterUrl");
            var providerArt = node["_providerArt"] as JsonObject;
            var providerPoster = providerArt is not null ? GetNullableStr(providerArt, "poster") : null;
            var providerBg = providerArt is not null ? GetNullableStr(providerArt, "background") : null;
            var providerLandscape = providerArt is not null ? GetNullableStr(providerArt, "landscape") : null;
            var providerLogo = providerArt is not null ? GetNullableStr(providerArt, "logo") : null;
            var landscapePoster = GetNullableStr(node, "landscapePoster");
            var posterShape = GetNullableStr(node, "posterShape");

            bool isSourceLandscape =
                string.Equals(posterShape, "landscape", StringComparison.OrdinalIgnoreCase) ||
                IsLandscapeUrl(rawPoster);
            var resolvedPoster = ResolveBestVerticalPoster(rawPoster, rawPosterFallback, providerPoster, posterShape, out var resolvedShape);
            var resolvedTmdbId = ExtractTmdbId(node, id, rawPoster, landscapePoster);
            var resolvedBg = ResolveCleanBackground(providerBg, GetNullableStr(node, "background"), providerLandscape, landscapePoster);
            var resolvedLogo = GetNullableStr(node, "logo") ?? providerLogo;
            var appExtras = node["app_extras"] as JsonObject;
            var certLocal = appExtras is not null ? GetNullableStr(appExtras, "certificationLocal") : null;
            if (string.IsNullOrWhiteSpace(certLocal) && appExtras?["certifications"] is JsonObject certsObj)
            {
                certLocal = GetNullableStr(certsObj, "BR");
            }

            items.Add(new CatalogItem
            {
                Id = id,
                Type = string.IsNullOrWhiteSpace(GetStr(node, "type")) ? type : GetStr(node, "type"),
                Name = name,
                Poster = resolvedPoster,
                PosterShape = resolvedShape,
                IsSourceLandscape = isSourceLandscape,
                TmdbId = resolvedTmdbId,
                LandscapePoster = landscapePoster ?? providerLandscape,
                Certification = certLocal,
                Background = resolvedBg,
                Logo = resolvedLogo,
                Description = GetNullableStr(node, "description"),
                ReleaseInfo = GetNullableStr(node, "releaseInfo") ?? GetNullableStr(node, "year"),
                Released = GetNullableStr(node, "released"),
                Status = GetNullableStr(node, "status"),
                ImdbRating = GetNullableStr(node, "imdbRating"),
                Genres = ReadStringList(node["genres"]),
                AddonBaseUrl = CanonicalizeAddonUrl(addonBaseUrl)
            });
        }

        return items;
    }

    private static bool IsLandscapeUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) &&
        (url.Contains("/landscape/", StringComparison.OrdinalIgnoreCase) ||
         url.Contains("shape=landscape", StringComparison.OrdinalIgnoreCase) ||
         url.Contains("shape%3Dlandscape", StringComparison.OrdinalIgnoreCase));

    private static bool IsBadgedOrPlaceholderArtUrl(string? url) =>
        string.IsNullOrWhiteSpace(url) ||
        url.Contains("poster-cache/proxy/", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("postersplus.stremio.ru", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("missing_poster", StringComparison.OrdinalIgnoreCase);

    private static string? TryExtractCleanProxyFallback(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        int idx = url.IndexOf("fallback=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        int start = idx + "fallback=".Length;
        int end = url.IndexOf('&', start);
        var raw = end >= 0 ? url[start..end] : url[start..];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var decoded = Uri.UnescapeDataString(raw).Trim();
        if (!decoded.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        return IsBadgedOrPlaceholderArtUrl(decoded) ? null : decoded;
    }

    private static string? ResolveCleanBackground(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            if (!IsBadgedOrPlaceholderArtUrl(c)) return c;
        }
        foreach (var c in candidates)
        {
            var fb = TryExtractCleanProxyFallback(c);
            if (!string.IsNullOrWhiteSpace(fb)) return fb;
        }
        return null;
    }

    private static string? ResolveBestVerticalPoster(
        string? rawPoster,
        string? rawPosterUrl,
        string? providerPoster,
        string? posterShape,
        out string? resolvedShape)
    {
        bool isLandscape = string.Equals(posterShape, "landscape", StringComparison.OrdinalIgnoreCase) || IsLandscapeUrl(rawPoster);
        if (!isLandscape)
        {
            resolvedShape = posterShape;
            return rawPoster ?? rawPosterUrl ?? providerPoster;
        }

        // AIOMetadata já envia o pôster vertical original em _rawPosterUrl e _providerArt.poster
        if (!string.IsNullOrWhiteSpace(rawPosterUrl) && !IsLandscapeUrl(rawPosterUrl))
        {
            resolvedShape = "poster";
            return rawPosterUrl;
        }
        if (!string.IsNullOrWhiteSpace(providerPoster) && !IsLandscapeUrl(providerPoster))
        {
            resolvedShape = "poster";
            return providerPoster;
        }

        var normalized = NormalizeVerticalPosterUrl(rawPoster);
        if (!string.IsNullOrWhiteSpace(normalized) && !IsLandscapeUrl(normalized))
        {
            resolvedShape = "poster";
            return normalized;
        }

        resolvedShape = "landscape";
        return normalized;
    }

    private static string? ExtractTmdbId(JsonObject node, string itemId, params string?[] urls)
    {
        var direct = GetNullableStr(node, "_tmdbId") ?? GetNullableStr(node, "tmdb_id") ?? GetNullableStr(node, "tmdbId");
        if (!string.IsNullOrWhiteSpace(direct) && int.TryParse(direct.Trim(), out var parsed) && parsed > 0)
        {
            return parsed.ToString(CultureInfo.InvariantCulture);
        }

        if (itemId.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(itemId.Substring(5).Split(':')[0], out var fromId) && fromId > 0)
        {
            return fromId.ToString(CultureInfo.InvariantCulture);
        }

        foreach (var u in urls)
        {
            if (string.IsNullOrWhiteSpace(u)) continue;
            var m = TmdbIdInUrlRegex.Match(u);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var fromUrl) && fromUrl > 0)
            {
                return fromUrl.ToString(CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static string? NormalizeVerticalPosterUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        // Não altera URLs assinadas (ex.: poster-cache com &sig=), senão a assinatura HMAC quebra
        if (url.Contains("sig=", StringComparison.OrdinalIgnoreCase)) return url;

        var updated = url;
        if (updated.Contains("/proxy/landscape/", StringComparison.OrdinalIgnoreCase))
        {
            updated = updated.Replace("/proxy/landscape/", "/proxy/poster/", StringComparison.OrdinalIgnoreCase);
        }
        if (updated.Contains("shape=landscape", StringComparison.OrdinalIgnoreCase))
        {
            updated = updated.Replace("shape=landscape", "shape=poster", StringComparison.OrdinalIgnoreCase);
        }
        if (updated.Contains("shape%3Dlandscape", StringComparison.OrdinalIgnoreCase))
        {
            updated = updated.Replace("shape%3Dlandscape", "shape%3Dposter", StringComparison.OrdinalIgnoreCase);
        }
        return updated;
    }

    public async Task<MetaDetail?> FetchMetaAsync(
        string addonBaseUrl,
        string type,
        string id,
        CancellationToken ct = default)
    {
        var url = BuildAddonResourceUrl(addonBaseUrl, $"meta/{Uri.EscapeDataString(type)}/{Uri.EscapeDataString(id)}.json");
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var meta = JsonNode.Parse(json)?["meta"] as JsonObject;
        if (meta is null)
        {
            return null;
        }

        var videos = new List<EpisodeItem>();
        if (meta["videos"] is JsonArray vidArr)
        {
            foreach (var v in vidArr.OfType<JsonObject>())
            {
                var vidId = GetStr(v, "id");
                if (string.IsNullOrWhiteSpace(vidId))
                {
                    continue;
                }

                int season = GetInt(v, "season", 1);
                int episode = GetInt(v, "episode", GetInt(v, "number", 0));
                var title = GetNullableStr(v, "title") ?? GetNullableStr(v, "name") ?? $"Episódio {episode}";

                var rawEpRating = GetNullableStr(v, "rating")
                                  ?? GetNullableStr(v, "imdbRating")
                                  ?? GetNullableStr(v, "vote_average");
                string? epRating = null;
                if (!string.IsNullOrWhiteSpace(rawEpRating) &&
                    double.TryParse(rawEpRating, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var epRatingNum) &&
                    epRatingNum > 0.05)
                {
                    epRating = epRatingNum.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                }

                bool? available = v["available"] is JsonValue avVal && avVal.TryGetValue<bool>(out var avBool)
                    ? avBool
                    : null;
                var released = GetNullableStr(v, "released") ?? GetNullableStr(v, "firstAired");

                videos.Add(new EpisodeItem
                {
                    Id = vidId,
                    Title = title,
                    Season = season,
                    Episode = episode,
                    Overview = GetNullableStr(v, "overview") ?? GetNullableStr(v, "description"),
                    Thumbnail = GetNullableStr(v, "thumbnail"),
                    Released = released,
                    Available = available,
                    Rating = epRating
                });
            }
        }

        var cast = ReadStringList(meta["cast"]);
        string? director = meta["director"] switch
        {
            JsonValue dv when dv.TryGetValue<string>(out var ds) => ds,
            JsonArray da => string.Join(", ", ReadStringList(da)),
            _ => null
        };

        var metaProviderArt = meta["_providerArt"] as JsonObject;
        var metaRawPoster = GetNullableStr(meta, "poster");
        var metaPoster = ResolveBestVerticalPoster(
            metaRawPoster,
            GetNullableStr(meta, "_rawPosterUrl"),
            metaProviderArt is not null ? GetNullableStr(metaProviderArt, "poster") : null,
            GetNullableStr(meta, "posterShape"),
            out _);
        var metaBg = ResolveCleanBackground(
            metaProviderArt is not null ? GetNullableStr(metaProviderArt, "background") : null,
            GetNullableStr(meta, "background"),
            metaProviderArt is not null ? GetNullableStr(metaProviderArt, "landscape") : null,
            GetNullableStr(meta, "landscapePoster"));
        var metaLogo = GetNullableStr(meta, "logo")
            ?? (metaProviderArt is not null ? GetNullableStr(metaProviderArt, "logo") : null);

        return new MetaDetail
        {
            Id = string.IsNullOrWhiteSpace(GetStr(meta, "id")) ? id : GetStr(meta, "id"),
            ImdbId = GetNullableStr(meta, "imdb_id"),
            Type = string.IsNullOrWhiteSpace(GetStr(meta, "type")) ? type : GetStr(meta, "type"),
            Name = GetStr(meta, "name"),
            Poster = metaPoster,
            Background = metaBg,
            Logo = metaLogo,
            Description = GetNullableStr(meta, "description"),
            ReleaseInfo = GetNullableStr(meta, "releaseInfo"),
            ImdbRating = GetNullableStr(meta, "imdbRating"),
            Runtime = GetNullableStr(meta, "runtime"),
            Genres = ReadStringList(meta["genres"]),
            Cast = cast,
            Director = director,
            Videos = videos.OrderBy(v => v.Season).ThenBy(v => v.Episode).ToList(),
            AddonBaseUrl = CanonicalizeAddonUrl(addonBaseUrl)
        };
    }

    public static List<(AddonManifest Manifest, AddonCatalogDescriptor Catalog, string CustomTitle)> SelectBalancedHomeCatalogs(
        IReadOnlyList<AddonManifest> manifests,
        IReadOnlyList<HomeCatalogOrderEntry> savedOrder,
        int maxRows = 16)
    {
        var result = new List<(AddonManifest Manifest, AddonCatalogDescriptor Catalog, string CustomTitle)>();
        var selectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string CatalogKey(AddonManifest m, AddonCatalogDescriptor c) => $"{m.BaseUrl}|{c.Type.ToLowerInvariant()}|{c.Id}";

        var disabledIds = new HashSet<string>(
            savedOrder.Where(o => !o.Enabled).Select(o => $"{o.AddonId.ToLowerInvariant()}|{o.Type.ToLowerInvariant()}|{o.CatalogId}"),
            StringComparer.OrdinalIgnoreCase);

        // 1. Honor explicit user catalog order from Nuvio sync settings
        foreach (var entry in savedOrder.Where(o => o.Enabled).OrderBy(o => o.Order))
        {
            var match = manifests
                .SelectMany(m => m.Catalogs.Select(c => (Manifest: m, Catalog: c)))
                .FirstOrDefault(p =>
                    !p.Catalog.RequiresExtra &&
                    !p.Catalog.IsSearchOnly &&
                    p.Manifest.Id.Equals(entry.AddonId, StringComparison.OrdinalIgnoreCase) &&
                    p.Catalog.Type.Equals(entry.Type, StringComparison.OrdinalIgnoreCase) &&
                    p.Catalog.Id.Equals(entry.CatalogId, StringComparison.OrdinalIgnoreCase));

            if (match.Manifest is not null && selectedKeys.Add(CatalogKey(match.Manifest, match.Catalog)))
            {
                result.Add((match.Manifest, match.Catalog, entry.CustomTitle));
                if (result.Count >= maxRows) return result;
            }
        }

        // 2. Interleave movie and series catalogs across custom addons first, then Cinemeta fallback,
        // ensuring series catalogs are never starved when an addon lists many movie catalogs first.
        var orderedManifests = manifests
            .OrderBy(m => m.BaseUrl.Contains("cinemeta", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ToList();

        var movieQueue = new Queue<(AddonManifest, AddonCatalogDescriptor)>();
        var seriesQueue = new Queue<(AddonManifest, AddonCatalogDescriptor)>();
        var otherQueue = new Queue<(AddonManifest, AddonCatalogDescriptor)>();

        foreach (var m in orderedManifests)
        {
            foreach (var c in m.Catalogs.Where(cat => !cat.RequiresExtra && !cat.IsSearchOnly))
            {
                var k = CatalogKey(m, c);
                var cfgKey = $"{m.Id.ToLowerInvariant()}|{c.Type.ToLowerInvariant()}|{c.Id}";
                if (selectedKeys.Contains(k) || disabledIds.Contains(cfgKey)) continue;

                if (c.Type.Equals("movie", StringComparison.OrdinalIgnoreCase))
                    movieQueue.Enqueue((m, c));
                else if (c.Type.Equals("series", StringComparison.OrdinalIgnoreCase))
                    seriesQueue.Enqueue((m, c));
                else
                    otherQueue.Enqueue((m, c));
            }
        }

        while (result.Count < maxRows && (movieQueue.Count > 0 || seriesQueue.Count > 0 || otherQueue.Count > 0))
        {
            if (movieQueue.Count > 0 && result.Count < maxRows)
            {
                var pair = movieQueue.Dequeue();
                if (selectedKeys.Add(CatalogKey(pair.Item1, pair.Item2)))
                    result.Add((pair.Item1, pair.Item2, string.Empty));
            }
            if (seriesQueue.Count > 0 && result.Count < maxRows)
            {
                var pair = seriesQueue.Dequeue();
                if (selectedKeys.Add(CatalogKey(pair.Item1, pair.Item2)))
                    result.Add((pair.Item1, pair.Item2, string.Empty));
            }
            if (movieQueue.Count == 0 && seriesQueue.Count == 0 && otherQueue.Count > 0 && result.Count < maxRows)
            {
                var pair = otherQueue.Dequeue();
                if (selectedKeys.Add(CatalogKey(pair.Item1, pair.Item2)))
                    result.Add((pair.Item1, pair.Item2, string.Empty));
            }
        }

        return result;
    }

    public async Task<List<AddonStreamItem>> FetchStreamsAsync(
        IEnumerable<AddonManifest> addons,
        string type,
        string videoId,
        DebridKeys debridKeys,
        CancellationToken ct = default)
    {
        return await FetchStreamsProgressiveAsync(addons, type, videoId, debridKeys, onAddonCompleted: null, ct: ct).ConfigureAwait(false);
    }

    public sealed record AddonStreamFetchStatus(string AddonName, int StreamCount, bool IsOnline, string? ErrorReason);

    public async Task<List<AddonStreamItem>> FetchStreamsProgressiveAsync(
        IEnumerable<AddonManifest> addons,
        string type,
        string videoId,
        DebridKeys debridKeys,
        Action<List<AddonStreamItem>>? onAddonCompleted,
        CancellationToken ct = default,
        Action<AddonStreamFetchStatus>? onAddonStatus = null)
    {
        var baseContentId = videoId.Split(':')[0];
        var eligible = addons
            .Where(a => a.SupportsStream(type) && a.MatchesIdPrefix(baseContentId, a.StreamIdPrefixes))
            .ToList();
        if (eligible.Count == 0)
        {
            return new List<AddonStreamItem>();
        }

        var all = new System.Collections.Concurrent.ConcurrentBag<AddonStreamItem>();
        var tasks = eligible.Select(async addon =>
        {
            var (chunk, isOnline, errReason) = await FetchAddonStreamsSafeWithStatusAsync(addon, type, videoId, debridKeys, ct).ConfigureAwait(false);
            try { onAddonStatus?.Invoke(new AddonStreamFetchStatus(addon.Name, chunk.Count, isOnline, errReason)); } catch { /* ignore */ }
            if (chunk.Count > 0)
            {
                foreach (var s in chunk) all.Add(s);
                try { onAddonCompleted?.Invoke(chunk); } catch { /* ignore callback error */ }
            }
            return chunk;
        }).ToList();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.SelectMany(r => r).ToList();
    }

    public async Task<List<ExternalSubtitleItem>> FetchSubtitlesAsync(
        IEnumerable<AddonManifest> addons,
        string type,
        string videoId,
        CancellationToken ct = default)
    {
        var eligible = addons.Where(a => a.SupportsSubtitles(type)).ToList();
        if (eligible.Count == 0)
        {
            return new List<ExternalSubtitleItem>();
        }

        var tasks = eligible.Select(async addon =>
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
                var url = BuildAddonResourceUrl(addon.BaseUrl, $"subtitles/{Uri.EscapeDataString(type)}/{Uri.EscapeDataString(videoId)}.json");
                using var resp = await _http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return new List<ExternalSubtitleItem>();
                var json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var arr = JsonNode.Parse(json)?["subtitles"] as JsonArray;
                if (arr is null) return new List<ExternalSubtitleItem>();

                var list = new List<ExternalSubtitleItem>();
                foreach (var s in arr.OfType<JsonObject>())
                {
                    var subUrl = GetStr(s, "url");
                    if (string.IsNullOrWhiteSpace(subUrl)) continue;
                    var lang = GetStr(s, "lang");
                    var label = GetNullableStr(s, "label") ?? lang;
                    list.Add(new ExternalSubtitleItem
                    {
                        Id = GetStr(s, "id"),
                        Url = subUrl,
                        Lang = lang,
                        Label = string.IsNullOrWhiteSpace(label) ? "Legenda" : label
                    });
                }
                return list;
            }
            catch
            {
                return new List<ExternalSubtitleItem>();
            }
        });

        var all = (await Task.WhenAll(tasks).ConfigureAwait(false)).SelectMany(x => x).ToList();
        return all.OrderBy(s => SubtitleLangPriority(s.Lang)).ToList();
    }

    private async Task<(List<AddonStreamItem> Streams, bool IsOnline, string? ErrorReason)> FetchAddonStreamsSafeWithStatusAsync(
        AddonManifest addon,
        string type,
        string videoId,
        DebridKeys debridKeys,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            var url = BuildAddonResourceUrl(addon.BaseUrl, $"stream/{Uri.EscapeDataString(type)}/{Uri.EscapeDataString(videoId)}.json");
            using var resp = await _http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                string reason = code switch
                {
                    429 => "429 Limite",
                    503 => "503 Offline",
                    502 or 504 => $"{code} Gateway",
                    _ => $"HTTP {code}"
                };
                return (new List<AddonStreamItem>(), false, reason);
            }

            var json = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var arr = JsonNode.Parse(json)?["streams"] as JsonArray;
            if (arr is null)
            {
                return (new List<AddonStreamItem>(), true, null);
            }

            var list = new List<AddonStreamItem>();
            foreach (var obj in arr.OfType<JsonObject>())
            {
                var streamUrl = GetNullableStr(obj, "url");
                var infoHash = GetNullableStr(obj, "infoHash");
                var fileIdx = GetNullableInt(obj, "fileIdx");
                var name = GetStr(obj, "name");
                var title = GetStr(obj, "title");
                var description = GetStr(obj, "description");

                var hints = obj["behaviorHints"] as JsonObject;
                var filename = hints is null ? null : GetNullableStr(hints, "filename");
                var videoSize = hints is null ? null : GetNullableLong(hints, "videoSize");
                var bingeGroup = hints is null ? null : GetNullableStr(hints, "bingeGroup");
                Dictionary<string, string>? reqHeaders = null;
                if (hints?["proxyHeaders"] is JsonObject ph && ph["request"] is JsonObject reqObj)
                {
                    reqHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in reqObj)
                    {
                        if (kv.Value is not null)
                        {
                            reqHeaders[kv.Key] = kv.Value.ToString();
                        }
                    }
                }

                var cr = obj["clientResolve"] as JsonObject;
                var crService = cr is null ? null : GetNullableStr(cr, "service");
                var crMagnet = cr is null ? null : GetNullableStr(cr, "magnetUri");
                var crHash = cr is null ? null : GetNullableStr(cr, "infoHash");
                var crFileIdx = cr is null ? null : GetNullableInt(cr, "fileIdx");
                var crFilename = cr is null ? null : GetNullableStr(cr, "filename");
                if (videoSize is null or <= 0 && cr?["stream"]?["raw"] is JsonObject crRaw)
                {
                    videoSize = GetNullableLong(crRaw, "size");
                    if (string.IsNullOrWhiteSpace(crFilename))
                    {
                        crFilename = GetNullableStr(crRaw, "filename") ?? GetNullableStr(crRaw, "torrentName");
                    }
                }

                var subs = new List<ExternalSubtitleItem>();
                if (obj["subtitles"] is JsonArray subArr)
                {
                    foreach (var s in subArr.OfType<JsonObject>())
                    {
                        var su = GetStr(s, "url");
                        if (string.IsNullOrWhiteSpace(su)) continue;
                        var sl = GetStr(s, "lang");
                        subs.Add(new ExternalSubtitleItem
                        {
                            Id = GetStr(s, "id"),
                            Url = su,
                            Lang = sl,
                            Label = GetNullableStr(s, "label") ?? sl
                        });
                    }
                }

                bool isDirectHttp = !string.IsNullOrWhiteSpace(streamUrl) &&
                    (streamUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     streamUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

                bool hasTorrentRef = !string.IsNullOrWhiteSpace(crService) ||
                    !string.IsNullOrWhiteSpace(crMagnet) ||
                    !string.IsNullOrWhiteSpace(crHash) ||
                    !string.IsNullOrWhiteSpace(infoHash);

                // P2P-only streams are excluded unless a Debrid API key is configured.
                if (!isDirectHttp && !(hasTorrentRef && debridKeys.HasAny))
                {
                    continue;
                }

                var analysisText = string.Join(" ", new[] { name, title, description, filename, crFilename, streamUrl }
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
                var compat = TizenStreamCompatibility.Analyze(analysisText);

                list.Add(new AddonStreamItem
                {
                    AddonName = addon.Name,
                    AddonBaseUrl = addon.BaseUrl,
                    Name = name,
                    Title = title,
                    Description = description,
                    Url = streamUrl,
                    InfoHash = infoHash,
                    FileIdx = fileIdx,
                    Filename = filename,
                    VideoSize = videoSize,
                    BingeGroup = bingeGroup,
                    ProxyRequestHeaders = reqHeaders,
                    ClientResolveService = crService,
                    ClientResolveMagnetUri = crMagnet,
                    ClientResolveInfoHash = crHash,
                    ClientResolveFileIdx = crFileIdx,
                    ClientResolveFilename = crFilename,
                    Subtitles = subs,
                    Compatibility = compat
                });
            }

            return (list, true, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (new List<AddonStreamItem>(), false, "Timeout");
        }
        catch (HttpRequestException)
        {
            return (new List<AddonStreamItem>(), false, "Offline");
        }
        catch
        {
            return (new List<AddonStreamItem>(), false, "Erro");
        }
    }

    private static int SubtitleLangPriority(string lang)
    {
        var tier = TrackLanguageHelper.ClassifyPortugueseCandidate(lang);
        return tier switch
        {
            TrackLanguageHelper.PortugueseCandidateTier.ExplicitPtBr => 0,
            TrackLanguageHelper.PortugueseCandidateTier.ExplicitPt => 1,
            TrackLanguageHelper.PortugueseCandidateTier.AmbiguousOrUntraceable =>
                string.Equals((lang ?? string.Empty).Trim(), "po", StringComparison.OrdinalIgnoreCase) ? 2 : 3,
            _ => TrackLanguageHelper.NormalizeCode(lang) switch
            {
                "en" => 4,
                "es" => 5,
                _ => 10
            }
        };
    }

    private static List<string> ReadStringList(JsonNode? node)
    {
        var list = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is null) continue;
                var s = item is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : item.ToString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    list.Add(s);
                }
            }
        }
        return list;
    }

    private static string GetStr(JsonObject obj, string key) => GetNullableStr(obj, key) ?? string.Empty;

    private static string? GetNullableStr(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var val) || val is null)
        {
            return null;
        }
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<string>(out var s)) return s;
            if (jv.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
            if (jv.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
            return jv.ToString();
        }
        return null;
    }

    private static int GetInt(JsonObject obj, string key, int fallback) => GetNullableInt(obj, key) ?? fallback;

    private static int? GetNullableInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var val) || val is null) return null;
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) return i;
            if (int.TryParse(jv.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return null;
    }

    private static long? GetNullableLong(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var val) || val is null) return null;
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<long>(out var l)) return l;
            if (long.TryParse(jv.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return null;
    }

    private static bool GetBool(JsonObject obj, string key, bool fallback = false)
    {
        if (!obj.TryGetPropertyValue(key, out var val) || val is null) return fallback;
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b)) return b;
            if (bool.TryParse(jv.ToString(), out var parsed)) return parsed;
        }
        return fallback;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
