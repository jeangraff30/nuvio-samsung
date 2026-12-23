using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Metadata;

/// <summary>
/// TMDB v3 client for multi-search (movies & series) and PT-BR metadata/clearlogo/cast enrichment,
/// resolving IMDb IDs seamlessly so Stremio stream/subtitle addons work on any search result.
/// </summary>
public sealed class TmdbMetadataClient : IDisposable
{
    private const string TmdbPosterBase = "https://image.tmdb.org/t/p/w342";
    private const string TmdbBackdropBase = "https://image.tmdb.org/t/p/w1280";
    private const string TmdbLogoBase = "https://image.tmdb.org/t/p/w500";
    private const string TmdbProfileBase = "https://image.tmdb.org/t/p/w300";

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SkipIntroService _skipIntroService;
    private readonly SemaphoreSlim _apiGate = new(6, 6);
    private readonly ConcurrentDictionary<string, string> _imdbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _tmdbIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MetaDetail> _enrichCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CatalogItem> _catalogArtworkCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PersonDetail> _personCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, Dictionary<(int Season, int Episode), string>> _episodeRatingsCache = new();
    private long _rateLimitedUntilTicks;
    private int _rateLimitHits;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_apiKey);
    public int RateLimitHits => Volatile.Read(ref _rateLimitHits);

    private async Task<HttpResponseMessage> SendThrottledGetAsync(string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long waitUntil = Interlocked.Read(ref _rateLimitedUntilTicks);
            long now = Environment.TickCount64;
            if (waitUntil > now)
            {
                await Task.Delay((int)Math.Min(2500, waitUntil - now), ct).ConfigureAwait(false);
            }

            await _apiGate.WaitAsync(ct).ConfigureAwait(false);
            HttpResponseMessage resp;
            try
            {
                resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            }
            finally
            {
                _apiGate.Release();
            }

            int status = (int)resp.StatusCode;
            if (status == 429 || status is 502 or 503 or 504)
            {
                if (status == 429) Interlocked.Increment(ref _rateLimitHits);
                int retryMs = 350 * (attempt + 1);
                if (resp.Headers.RetryAfter?.Delta is { } delta)
                {
                    retryMs = Math.Clamp((int)delta.TotalMilliseconds, 250, 2500);
                }
                Interlocked.Exchange(ref _rateLimitedUntilTicks, Environment.TickCount64 + retryMs);
                if (attempt < 2)
                {
                    resp.Dispose();
                    await Task.Delay(retryMs, ct).ConfigureAwait(false);
                    continue;
                }
            }

            return resp;
        }

        return await _http.GetAsync(url, ct).ConfigureAwait(false);
    }

    public TmdbMetadataClient(
        string apiKey,
        HttpClient? httpClient = null,
        string baseUrl = "https://api.themoviedb.org/3")
    {
        _apiKey = (apiKey ?? string.Empty).Trim();
        _baseUrl = baseUrl.TrimEnd('/');
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "NuvioTV-Tizen/0.6");
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        _skipIntroService = new SkipIntroService(_http);
    }

    public async Task<List<CatalogItem>> SearchMultiAsync(
        string query,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(query))
        {
            return new List<CatalogItem>();
        }

        try
        {
            var url = $"{_baseUrl}/search/multi?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}&query={Uri.EscapeDataString(query.Trim())}&include_adult=false";
            using var resp = await SendThrottledGetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new List<CatalogItem>();
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var arr = JsonNode.Parse(json)?["results"] as JsonArray;
            if (arr is null)
            {
                return new List<CatalogItem>();
            }

            var list = new List<CatalogItem>();
            foreach (var obj in arr.OfType<JsonObject>())
            {
                var mediaType = GetStr(obj, "media_type").ToLowerInvariant();
                if (mediaType is not ("movie" or "tv")) continue;

                int? id = obj["id"]?.GetValue<int?>();
                if (id is null or <= 0) continue;

                var type = mediaType == "tv" ? "series" : "movie";
                var title = mediaType == "tv"
                    ? FirstNonEmpty(GetStr(obj, "name"), GetStr(obj, "original_name"))
                    : FirstNonEmpty(GetStr(obj, "title"), GetStr(obj, "original_title"));

                if (string.IsNullOrWhiteSpace(title)) continue;

                var posterPath = GetNullableStr(obj, "poster_path");
                var backdropPath = GetNullableStr(obj, "backdrop_path");
                var releaseDate = mediaType == "tv" ? GetNullableStr(obj, "first_air_date") : GetNullableStr(obj, "release_date");
                var year = !string.IsNullOrWhiteSpace(releaseDate) && releaseDate!.Length >= 4
                    ? releaseDate[..4]
                    : releaseDate;

                var vote = obj["vote_average"]?.GetValue<double?>();
                var rating = vote is > 0 ? vote.Value.ToString("0.0", CultureInfo.InvariantCulture) : null;

                list.Add(new CatalogItem
                {
                    Id = $"tmdb:{id.Value}",
                    Type = type,
                    Name = title,
                    Poster = string.IsNullOrWhiteSpace(posterPath) ? null : $"{TmdbPosterBase}{posterPath}",
                    Background = string.IsNullOrWhiteSpace(backdropPath) ? null : $"{TmdbBackdropBase}{backdropPath}",
                    Description = GetNullableStr(obj, "overview"),
                    ReleaseInfo = year,
                    Released = releaseDate,
                    ImdbRating = rating,
                    AddonBaseUrl = "tmdb"
                });
            }

            return list;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new List<CatalogItem>();
        }
    }

    public async Task<string?> ResolveImdbIdAsync(
        string contentType,
        int tmdbId,
        CancellationToken ct = default)
    {
        if (!IsConfigured || tmdbId <= 0) return null;

        var isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                       contentType.Equals("tv", StringComparison.OrdinalIgnoreCase);
        var endpointType = isSeries ? "tv" : "movie";
        var cacheKey = $"{endpointType}:{tmdbId}";
        if (_imdbCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            var url = $"{_baseUrl}/{endpointType}/{tmdbId}/external_ids?api_key={Uri.EscapeDataString(_apiKey)}";
            using var resp = await SendThrottledGetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var imdbId = GetNullableStr(JsonNode.Parse(json)?.AsObject(), "imdb_id");
            if (!string.IsNullOrWhiteSpace(imdbId))
            {
                _imdbCache[cacheKey] = imdbId!;
                return imdbId;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Ignore TMDB failure.
        }

        return null;
    }

    public async Task<MetaDetail> EnrichMetaAsync(
        MetaDetail meta,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured) return meta;

        var cacheKey = $"{meta.Type}:{meta.Id}:{language}";
        if (_enrichCache.TryGetValue(cacheKey, out var cached))
        {
            return cached with
            {
                Videos = meta.Videos.Count > 0 ? meta.Videos : cached.Videos,
                AddonBaseUrl = string.IsNullOrWhiteSpace(meta.AddonBaseUrl) ? cached.AddonBaseUrl : meta.AddonBaseUrl
            };
        }

        try
        {
            var isSeries = meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase);
            var endpointType = isSeries ? "tv" : "movie";
            int? tmdbId = await ResolveTmdbNumericIdAsync(meta, endpointType, ct).ConfigureAwait(false);
            if (tmdbId is null or <= 0)
            {
                return meta;
            }

            var ratingAppend = isSeries ? "content_ratings" : "release_dates";
            var url =
                $"{_baseUrl}/{endpointType}/{tmdbId.Value}?api_key={Uri.EscapeDataString(_apiKey)}" +
                $"&language={Uri.EscapeDataString(language)}" +
                $"&append_to_response=images,credits,external_ids,videos,{ratingAppend}" +
                $"&include_image_language=pt,en,null" +
                $"&include_video_language=pt-BR,pt,en,null";

            using var resp = await SendThrottledGetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return meta;
            }

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            if (root is null) return meta;

            var ptTitle = isSeries
                ? FirstNonEmpty(GetNullableStr(root, "name"), meta.Name)
                : FirstNonEmpty(GetNullableStr(root, "title"), meta.Name);
            var ptDesc = FirstNonEmpty(GetNullableStr(root, "overview"), meta.Description);
            var backdropPath = GetNullableStr(root, "backdrop_path");
            var posterPath = GetNullableStr(root, "poster_path");
            var imdbId = FirstNonEmpty(GetNullableStr(root["external_ids"] as JsonObject, "imdb_id"), meta.ImdbId);

            if (string.IsNullOrWhiteSpace(imdbId) && meta.Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
            {
                imdbId = meta.Id;
            }

            string? logoUrl = PickBestLogo(root["images"]?["logos"] as JsonArray) ?? meta.Logo;
            string? cleanBgUrl = PickCleanBackdrop(root["images"]?["backdrops"] as JsonArray)
                ?? (!string.IsNullOrWhiteSpace(backdropPath) ? $"{TmdbBackdropBase}{backdropPath}" : meta.Background);

            var genres = new List<string>();
            if (root["genres"] is JsonArray genreArr)
            {
                foreach (var g in genreArr.OfType<JsonObject>())
                {
                    var gName = GetStr(g, "name");
                    if (!string.IsNullOrWhiteSpace(gName)) genres.Add(gName);
                }
            }
            if (genres.Count == 0) genres = meta.Genres;

            var cast = new List<string>();
            var castMembers = new List<CastMemberItem>();
            if (root["credits"]?["cast"] is JsonArray castArr)
            {
                foreach (var c in castArr.OfType<JsonObject>().Take(14))
                {
                    var cName = GetStr(c, "name");
                    if (string.IsNullOrWhiteSpace(cName)) continue;
                    if (cast.Count < 6) cast.Add(cName);
                    var profilePath = GetNullableStr(c, "profile_path");
                    castMembers.Add(new CastMemberItem
                    {
                        TmdbId = c["id"]?.GetValue<int?>(),
                        Name = cName,
                        Character = GetStr(c, "character"),
                        ProfileUrl = string.IsNullOrWhiteSpace(profilePath) ? null : $"{TmdbProfileBase}{profilePath}"
                    });
                }
            }
            if (cast.Count == 0) cast = meta.Cast;
            if (castMembers.Count == 0) castMembers = meta.CastMembers;

            string? director = meta.Director;
            if (string.IsNullOrWhiteSpace(director) && root["credits"]?["crew"] is JsonArray crewArr)
            {
                director = crewArr.OfType<JsonObject>()
                    .FirstOrDefault(c => GetStr(c, "job").Equals("Director", StringComparison.OrdinalIgnoreCase))
                    is { } dirObj
                    ? GetNullableStr(dirObj, "name")
                    : null;
            }

            int? runtimeMin = root["runtime"]?.GetValue<int?>();
            if (runtimeMin is null && root["episode_run_time"] is JsonArray rtArr && rtArr.Count > 0)
            {
                runtimeMin = rtArr[0]?.GetValue<int?>();
            }

            var vote = root["vote_average"]?.GetValue<double?>();
            var rating = !string.IsNullOrWhiteSpace(meta.ImdbRating)
                ? meta.ImdbRating
                : (vote is > 0 ? vote.Value.ToString("0.0", CultureInfo.InvariantCulture) : null);

            var colObj = root["belongs_to_collection"] as JsonObject;
            int? collectionId = colObj?["id"]?.GetValue<int?>() ?? meta.CollectionId;
            string? collectionName = GetNullableStr(colObj, "name") ?? meta.CollectionName;

            string? trailerKey = meta.TrailerKey;
            string? trailerName = meta.TrailerName;
            var trailers = new List<TrailerVideoItem>();
            if (root["videos"]?["results"] is JsonArray vidArr)
            {
                var langParts = language.Split('-');
                var prefShort = langParts[0].ToLowerInvariant();
                var prefRegion = langParts.Length > 1 ? langParts[1].ToUpperInvariant() : (prefShort == "pt" ? "BR" : string.Empty);

                static bool IsPortugalTrailer(JsonObject v)
                {
                    var isoLang = GetStr(v, "iso_639_1").ToLowerInvariant();
                    var isoCountry = GetStr(v, "iso_3166_1").ToUpperInvariant();
                    var name = GetStr(v, "name").ToLowerInvariant();
                    if (isoLang == "pt" && isoCountry == "PT") return true;
                    return name.Contains("portugal", StringComparison.Ordinal) ||
                           name.Contains("pt-pt", StringComparison.Ordinal) ||
                           name.Contains("dobrado", StringComparison.Ordinal);
                }

                static int ScoreTrailer(JsonObject v, string prefLang, string prefReg)
                {
                    var type = GetStr(v, "type");
                    var isoLang = GetStr(v, "iso_639_1").ToLowerInvariant();
                    var isoCountry = GetStr(v, "iso_3166_1").ToUpperInvariant();
                    var name = GetStr(v, "name").ToLowerInvariant();
                    bool official = v["official"]?.GetValue<bool?>() == true;

                    int score = 0;
                    if (isoLang == prefLang)
                    {
                        if (!string.IsNullOrEmpty(prefReg) && isoCountry == prefReg)
                        {
                            score += 280; // Exact regional match (e.g. pt-BR)
                        }
                        else if (prefReg == "BR" && isoCountry == "PT")
                        {
                            score += 20; // Demote European Portuguese below English when user wants PT-BR
                        }
                        else
                        {
                            score += 180;
                        }
                    }
                    else if (isoLang == "en")
                    {
                        score += 130;
                    }

                    if (type.Equals("Trailer", StringComparison.OrdinalIgnoreCase)) score += 120;
                    else if (type.Equals("Teaser", StringComparison.OrdinalIgnoreCase)) score += 60;
                    if (official) score += 40;
                    if (name.Contains("dublado", StringComparison.Ordinal) ||
                        name.Contains("legendado", StringComparison.Ordinal) ||
                        name.Contains("brasil", StringComparison.Ordinal) ||
                        name.Contains("pt-br", StringComparison.Ordinal))
                    {
                        score += 50;
                    }
                    if (prefReg == "BR" && IsPortugalTrailer(v))
                    {
                        score -= 140;
                    }
                    if (name.Contains("oficial", StringComparison.Ordinal) || name.Contains("official", StringComparison.Ordinal)) score += 20;
                    return score;
                }

                var allYt = vidArr.OfType<JsonObject>()
                    .Where(v => GetStr(v, "site").Equals("YouTube", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(GetNullableStr(v, "key")))
                    .ToList();

                // When preferring PT-BR, exclude PT-PT trailers if any PT-BR or EN trailer exists
                var filteredYt = prefRegion == "BR" && allYt.Any(v => !IsPortugalTrailer(v))
                    ? allYt.Where(v => !IsPortugalTrailer(v)).ToList()
                    : allYt;

                var ytVideos = filteredYt
                    .OrderByDescending(v => ScoreTrailer(v, prefShort, prefRegion))
                    .Take(8)
                    .ToList();

                foreach (var v in ytVideos)
                {
                    var key = GetStr(v, "key");
                    var name = FirstNonEmpty(GetNullableStr(v, "name"), "Trailer")!;
                    var vType = FirstNonEmpty(GetNullableStr(v, "type"), "Trailer")!;
                    var vLang = FirstNonEmpty(GetNullableStr(v, "iso_639_1"), "en")!;
                    bool isOff = v["official"]?.GetValue<bool?>() == true;
                    trailers.Add(new TrailerVideoItem
                    {
                        Key = key,
                        Name = name,
                        Type = vType,
                        Language = vLang,
                        Official = isOff
                    });
                }

                if (string.IsNullOrWhiteSpace(trailerKey) && trailers.Count > 0)
                {
                    trailerKey = trailers[0].Key;
                    trailerName = trailers[0].Name;
                }
            }
            if (trailers.Count == 0) trailers = meta.Trailers;

            var certification = ExtractCertification(root, isSeries) ?? meta.Certification;
            var videos = meta.Videos;

            var enriched = meta with
            {
                ImdbId = imdbId,
                Name = string.IsNullOrWhiteSpace(ptTitle) ? meta.Name : ptTitle!,
                Description = ptDesc,
                Logo = logoUrl,
                Background = cleanBgUrl,
                Poster = !string.IsNullOrWhiteSpace(meta.Poster)
                    ? meta.Poster
                    : (!string.IsNullOrWhiteSpace(posterPath) ? $"{TmdbPosterBase}{posterPath}" : null),
                Runtime = !string.IsNullOrWhiteSpace(meta.Runtime)
                    ? meta.Runtime
                    : (runtimeMin is > 0 ? $"{runtimeMin.Value} min" : null),
                ImdbRating = rating,
                Certification = certification,
                Genres = genres,
                Cast = cast,
                CastMembers = castMembers,
                Director = director,
                CollectionId = collectionId,
                CollectionName = collectionName,
                TrailerKey = trailerKey,
                TrailerName = trailerName,
                Trailers = trailers,
                Videos = videos
            };

            _enrichCache[cacheKey] = enriched;
            return enriched;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return meta;
        }
    }

    public async Task<MetaDetail> EnrichEpisodeRatingsAsync(
        MetaDetail meta,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured || !meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase) || meta.Videos.Count == 0)
        {
            return meta;
        }
        if (meta.Videos.All(v => !string.IsNullOrWhiteSpace(v.Rating)))
        {
            return meta;
        }

        try
        {
            int? tmdbId = await ResolveTmdbNumericIdAsync(meta, "tv", ct).ConfigureAwait(false);
            if (tmdbId is null or <= 0) return meta;

            var epRatings = await FetchEpisodeRatingsAsync(tmdbId.Value, meta.Videos, language, ct).ConfigureAwait(false);
            if (epRatings.Count == 0) return meta;

            var updated = meta.Videos.Select(ep =>
            {
                if (!string.IsNullOrWhiteSpace(ep.Rating)) return ep;
                return epRatings.TryGetValue((ep.Season, ep.Episode), out var r) ? ep with { Rating = r } : ep;
            }).ToList();
            return meta with { Videos = updated };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return meta;
        }
    }

    /// <summary>
    /// Popula a lista de episódios reais via TMDB (`/tv/{id}` + `/tv/{id}/season/{n}`) quando o addon
    /// de metadados (Cinemeta/Kitsu/TMDB) não retornou `Videos`. Essencial para validar o próximo episódio
    /// lançado no Continue Assistindo (paridade com Nuvio Android).
    /// </summary>
    public async Task<MetaDetail> PopulateEpisodesFromTmdbAsync(
        MetaDetail meta,
        int seedSeason = 1,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured || meta.Videos.Count > 0)
        {
            return meta;
        }
        if (meta.Type.Equals("movie", StringComparison.OrdinalIgnoreCase))
        {
            return meta;
        }

        try
        {
            int? tmdbId = await ResolveTmdbNumericIdAsync(meta, "tv", ct).ConfigureAwait(false);
            if (tmdbId is null or <= 0) return meta;

            using var tmdbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tmdbCts.CancelAfter(TimeSpan.FromSeconds(5.0));

            var detailUrl = $"{_baseUrl}/tv/{tmdbId.Value}?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}";
            using var detailResp = await SendThrottledGetAsync(detailUrl, tmdbCts.Token).ConfigureAwait(false);
            if (!detailResp.IsSuccessStatusCode) return meta;

            var detailRoot = JsonNode.Parse(await detailResp.Content.ReadAsStringAsync(tmdbCts.Token).ConfigureAwait(false))?.AsObject();
            if (detailRoot is null) return meta;

            var regularSeasons = new List<int>();
            if (detailRoot["seasons"] is JsonArray seasonsArr)
            {
                foreach (var sNode in seasonsArr.OfType<JsonObject>())
                {
                    int sNum = sNode["season_number"]?.GetValue<int?>() ?? 0;
                    int epCnt = sNode["episode_count"]?.GetValue<int?>() ?? 0;
                    if (sNum > 0 && epCnt > 0)
                    {
                        regularSeasons.Add(sNum);
                    }
                }
            }
            if (regularSeasons.Count == 0) return meta;
            regularSeasons.Sort();

            // Se seedSeason==1 e há várias temporadas, carrega até 6 temporadas para cobrir numeração absoluta de animes;
            // caso contrário, carrega apenas seedSeason e a próxima temporada imediata.
            List<int> seasonsToFetch;
            if (seedSeason <= 1 && regularSeasons.Count > 1)
            {
                seasonsToFetch = regularSeasons.Take(6).ToList();
            }
            else
            {
                seasonsToFetch = new List<int>();
                int targetS = Math.Max(1, seedSeason);
                if (regularSeasons.Contains(targetS)) seasonsToFetch.Add(targetS);
                int nextS = regularSeasons.FirstOrDefault(s => s > targetS);
                if (nextS > 0) seasonsToFetch.Add(nextS);
                if (seasonsToFetch.Count == 0) seasonsToFetch.Add(regularSeasons[^1]);
            }

            var baseVideoId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
            var collected = new List<EpisodeItem>();
            var tasks = seasonsToFetch.Select(async sNum =>
            {
                var sUrl = $"{_baseUrl}/tv/{tmdbId.Value}/season/{sNum}?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}";
                try
                {
                    using var sResp = await SendThrottledGetAsync(sUrl, tmdbCts.Token).ConfigureAwait(false);
                    if (!sResp.IsSuccessStatusCode) return;
                    var sJson = await sResp.Content.ReadAsStringAsync(tmdbCts.Token).ConfigureAwait(false);
                    if (JsonNode.Parse(sJson)?["episodes"] is not JsonArray eps) return;
                    foreach (var epNode in eps.OfType<JsonObject>())
                    {
                        int epNum = epNode["episode_number"]?.GetValue<int?>() ?? 0;
                        if (epNum <= 0) continue;
                        var epTitle = GetNullableStr(epNode, "name") ?? $"Episódio {epNum}";
                        var airDate = GetNullableStr(epNode, "air_date");
                        var stillPath = GetNullableStr(epNode, "still_path");
                        var overview = GetNullableStr(epNode, "overview");
                        var runtime = epNode["runtime"]?.GetValue<int?>();

                        lock (collected)
                        {
                            collected.Add(new EpisodeItem
                            {
                                Id = $"{baseVideoId}:{sNum}:{epNum}",
                                Title = epTitle,
                                Season = sNum,
                                Episode = epNum,
                                Overview = overview,
                                Thumbnail = !string.IsNullOrWhiteSpace(stillPath) ? $"{TmdbBackdropBase}{stillPath}" : null,
                                Released = airDate,
                                RuntimeMinutes = runtime
                            });
                        }
                    }
                }
                catch
                {
                    // Best-effort per season
                }
            }).ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (collected.Count == 0) return meta;

            return meta with
            {
                Videos = collected.OrderBy(v => v.Season).ThenBy(v => v.Episode).ToList()
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return meta;
        }
    }

    private async Task<Dictionary<(int Season, int Episode), string>> FetchEpisodeRatingsAsync(
        int tmdbId,
        IReadOnlyList<EpisodeItem> videos,
        string language,
        CancellationToken ct)
    {
        if (_episodeRatingsCache.TryGetValue(tmdbId, out var cached) && cached.Count > 0)
        {
            return cached;
        }

        var result = new Dictionary<(int Season, int Episode), string>();
        var seasons = videos
            .Select(v => v.Season)
            .Where(s => s > 0)
            .Distinct()
            .OrderBy(s => s)
            .Take(8)
            .ToList();
        if (seasons.Count == 0)
        {
            return result;
        }

        try
        {
            using var tmdbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tmdbCts.CancelAfter(TimeSpan.FromSeconds(3.0));
            var tasks = seasons.Select(async seasonNum =>
            {
                var url = $"{_baseUrl}/tv/{tmdbId}/season/{seasonNum}?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}";
                try
                {
                    using var resp = await SendThrottledGetAsync(url, tmdbCts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return;
                    var json = await resp.Content.ReadAsStringAsync(tmdbCts.Token).ConfigureAwait(false);
                    if (JsonNode.Parse(json)?["episodes"] is not JsonArray eps) return;
                    foreach (var epNode in eps)
                    {
                        var e = epNode?["episode_number"]?.GetValue<int>() ?? -1;
                        var vote = epNode?["vote_average"]?.GetValue<double>() ?? 0d;
                        if (e > 0 && vote > 0d)
                        {
                            lock (result)
                            {
                                result[(seasonNum, e)] = vote.ToString("0.0", CultureInfo.InvariantCulture);
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort per season
                }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Best-effort episode ratings
        }

        if (result.Count > 0)
        {
            _episodeRatingsCache[tmdbId] = result;
        }
        return result;
    }

    public static readonly (int Id, string Name)[] CuratedCollectionPresets =
    {
        (86311, "Vingadores (Marvel)"),
        (10, "Star Wars"),
        (119, "O Senhor dos Anéis"),
        (1241, "Harry Potter"),
        (726871, "Duna"),
        (2344, "Matrix"),
        (404609, "John Wick"),
        (9485, "Velozes e Furiosos"),
        (87359, "Missão Impossível"),
        (328, "Jurassic Park"),
        (263, "Batman: O Cavaleiro das Trevas"),
        (10194, "Toy Story")
    };

    public async Task<List<CatalogItem>> DiscoverAsync(
        string contentType,
        int? genreId = null,
        int? year = null,
        string sortBy = "popularity.desc",
        int page = 1,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured) return new List<CatalogItem>();

        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Equals("tv", StringComparison.OrdinalIgnoreCase);
        var endpointType = isSeries ? "tv" : "movie";
        var itemType = isSeries ? "series" : "movie";

        try
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"{_baseUrl}/discover/{endpointType}?api_key={Uri.EscapeDataString(_apiKey)}");
            sb.Append($"&language={Uri.EscapeDataString(language)}&sort_by={Uri.EscapeDataString(sortBy)}&page={page}&include_adult=false");
            if (sortBy.StartsWith("vote_average", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("&vote_count.gte=250");
            }
            if (genreId is > 0)
            {
                sb.Append($"&with_genres={genreId.Value}");
            }
            if (year is >= 1900)
            {
                sb.Append(isSeries ? $"&first_air_date_year={year.Value}" : $"&primary_release_year={year.Value}");
            }

            using var resp = await SendThrottledGetAsync(sb.ToString(), ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new List<CatalogItem>();

            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?["results"] as JsonArray;
            return ParseTmdbResultsArray(arr, itemType);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new List<CatalogItem>();
        }
    }

    public async Task<List<CatalogItem>> GetRecommendationsAsync(
        string contentType,
        string contentId,
        string? imdbId = null,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured) return new List<CatalogItem>();

        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                        contentType.Equals("tv", StringComparison.OrdinalIgnoreCase);
        var endpointType = isSeries ? "tv" : "movie";
        var itemType = isSeries ? "series" : "movie";

        try
        {
            int? tmdbId = await ResolveTmdbNumericIdAsync(
                new MetaDetail { Id = contentId, ImdbId = imdbId, Type = itemType },
                endpointType,
                ct).ConfigureAwait(false);
            if (tmdbId is null or <= 0) return new List<CatalogItem>();

            var url = $"{_baseUrl}/{endpointType}/{tmdbId.Value}/recommendations?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}&page=1";
            using var resp = await SendThrottledGetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new List<CatalogItem>();

            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?["results"] as JsonArray;
            return ParseTmdbResultsArray(arr, itemType).Take(16).ToList();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return new List<CatalogItem>();
        }
    }

    public async Task<TmdbCollectionInfo?> GetCollectionAsync(
        int collectionId,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured || collectionId <= 0) return null;
        try
        {
            var url = $"{_baseUrl}/collection/{collectionId}?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}";
            using var resp = await SendThrottledGetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            if (root is null) return null;

            var partsArr = root["parts"] as JsonArray;
            var parts = ParseTmdbResultsArray(partsArr, "movie")
                .OrderBy(p => p.ReleaseInfo ?? "9999")
                .ToList();

            var posterPath = GetNullableStr(root, "poster_path");
            var backdropPath = GetNullableStr(root, "backdrop_path");

            return new TmdbCollectionInfo
            {
                Id = root["id"]?.GetValue<int?>() ?? collectionId,
                Name = FirstNonEmpty(GetNullableStr(root, "name"), $"Coleção #{collectionId}")!,
                Overview = GetNullableStr(root, "overview"),
                Poster = string.IsNullOrWhiteSpace(posterPath) ? null : $"{TmdbPosterBase}{posterPath}",
                Backdrop = string.IsNullOrWhiteSpace(backdropPath) ? null : $"{TmdbBackdropBase}{backdropPath}",
                Parts = parts
            };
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

    public async Task<IntroSkipSegment?> FetchIntroSegmentAsync(
        string? imdbId,
        int? season,
        int? episode,
        CancellationToken ct = default)
    {
        var all = await FetchSkipSegmentsAsync(imdbId, season, episode, ct).ConfigureAwait(false);
        return all.FirstOrDefault(s => s.Type == "intro") ?? all.FirstOrDefault();
    }

    public Task<List<IntroSkipSegment>> FetchSkipSegmentsAsync(
        string? imdbId,
        int? season,
        int? episode,
        CancellationToken ct = default) =>
        _skipIntroService.FetchSkipSegmentsAsync(
            contentId: null,
            imdbId: imdbId,
            season: season,
            episode: episode,
            animeSkipEnabled: true,
            animeSkipClientId: null,
            ct: ct);

    public Task<List<IntroSkipSegment>> FetchSkipSegmentsAsync(
        string? contentId,
        string? imdbId,
        int? season,
        int? episode,
        bool animeSkipEnabled = true,
        string? animeSkipClientId = null,
        CancellationToken ct = default) =>
        _skipIntroService.FetchSkipSegmentsAsync(
            contentId: contentId,
            imdbId: imdbId,
            season: season,
            episode: episode,
            animeSkipEnabled: animeSkipEnabled,
            animeSkipClientId: animeSkipClientId,
            ct: ct);

    private static List<CatalogItem> ParseTmdbResultsArray(JsonArray? arr, string itemType)
    {
        var list = new List<CatalogItem>();
        if (arr is null) return list;

        bool isSeries = itemType.Equals("series", StringComparison.OrdinalIgnoreCase);
        foreach (var obj in arr.OfType<JsonObject>())
        {
            int? id = obj["id"]?.GetValue<int?>();
            if (id is null or <= 0) continue;

            var title = isSeries
                ? FirstNonEmpty(GetStr(obj, "name"), GetStr(obj, "original_name"))
                : FirstNonEmpty(GetStr(obj, "title"), GetStr(obj, "original_title"));
            if (string.IsNullOrWhiteSpace(title)) continue;

            var posterPath = GetNullableStr(obj, "poster_path");
            var backdropPath = GetNullableStr(obj, "backdrop_path");
            var releaseDate = isSeries ? GetNullableStr(obj, "first_air_date") : GetNullableStr(obj, "release_date");
            var year = !string.IsNullOrWhiteSpace(releaseDate) && releaseDate!.Length >= 4
                ? releaseDate[..4]
                : releaseDate;
            var vote = obj["vote_average"]?.GetValue<double?>();
            var rating = vote is > 0 ? vote.Value.ToString("0.0", CultureInfo.InvariantCulture) : null;

            list.Add(new CatalogItem
            {
                Id = $"tmdb:{id.Value}",
                Type = itemType,
                Name = title!,
                Poster = string.IsNullOrWhiteSpace(posterPath) ? null : $"{TmdbPosterBase}{posterPath}",
                Background = string.IsNullOrWhiteSpace(backdropPath) ? null : $"{TmdbBackdropBase}{backdropPath}",
                Description = GetNullableStr(obj, "overview"),
                ReleaseInfo = year,
                Released = releaseDate,
                ImdbRating = rating,
                AddonBaseUrl = "tmdb"
            });
        }
        return list;
    }

    private async Task<int?> ResolveTmdbNumericIdAsync(MetaDetail meta, string endpointType, CancellationToken ct)
    {
        if (TryParseTmdbNumericId(meta.Id, out var direct))
        {
            return direct;
        }

        var externalId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        if (!externalId.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var idCacheKey = $"{endpointType}:{externalId}";
        if (_tmdbIdCache.TryGetValue(idCacheKey, out var cachedTmdbId) && cachedTmdbId > 0)
        {
            return cachedTmdbId;
        }

        var findUrl = $"{_baseUrl}/find/{Uri.EscapeDataString(externalId)}?api_key={Uri.EscapeDataString(_apiKey)}&external_source=imdb_id";
        using var resp = await SendThrottledGetAsync(findUrl, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
        if (node is null) return null;

        var primaryKey = endpointType == "tv" ? "tv_results" : "movie_results";
        var arr = node[primaryKey] as JsonArray;
        if (arr is null || arr.Count == 0)
        {
            var altKey = endpointType == "tv" ? "movie_results" : "tv_results";
            arr = node[altKey] as JsonArray;
        }

        var resolved = arr?.OfType<JsonObject>().FirstOrDefault()?["id"]?.GetValue<int?>();
        if (resolved is > 0)
        {
            _tmdbIdCache[idCacheKey] = resolved.Value;
        }
        return resolved;
    }

    public static bool TryParseTmdbNumericId(string? rawId, out int tmdbId)
    {
        tmdbId = 0;
        if (string.IsNullOrWhiteSpace(rawId)) return false;
        var clean = rawId.Trim();
        if (!clean.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase)) return false;

        var rest = clean[5..];
        var parts = rest.Split(':', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out tmdbId) && tmdbId > 0)
            {
                return true;
            }
        }
        tmdbId = 0;
        return false;
    }

    private static string? ExtractCertification(JsonObject root, bool isSeries)
    {
        if (isSeries)
        {
            if (root["content_ratings"]?["results"] is JsonArray arr)
            {
                var br = arr.OfType<JsonObject>().FirstOrDefault(x => GetStr(x, "iso_3166_1").Equals("BR", StringComparison.OrdinalIgnoreCase));
                var us = arr.OfType<JsonObject>().FirstOrDefault(x => GetStr(x, "iso_3166_1").Equals("US", StringComparison.OrdinalIgnoreCase));
                var raw = FirstNonEmpty(GetNullableStr(br, "rating"), GetNullableStr(us, "rating"));
                return NormalizeBrazilRating(raw);
            }
            return null;
        }

        if (root["release_dates"]?["results"] is JsonArray relArr)
        {
            static string? PickFromCountry(JsonArray a, string country)
            {
                var entry = a.OfType<JsonObject>().FirstOrDefault(x => GetStr(x, "iso_3166_1").Equals(country, StringComparison.OrdinalIgnoreCase));
                if (entry?["release_dates"] is not JsonArray dates) return null;
                return dates.OfType<JsonObject>()
                    .Select(d => GetNullableStr(d, "certification"))
                    .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
            }

            var raw = FirstNonEmpty(PickFromCountry(relArr, "BR"), PickFromCountry(relArr, "US"));
            return NormalizeBrazilRating(raw);
        }

        return null;
    }

    private static string? NormalizeBrazilRating(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim().ToUpperInvariant();
        return t is "10" or "12" or "14" or "16" or "18" ? $"A{t}" : t;
    }

    /// <summary>
    /// Enriches a Home Hero or Catalog card with clean textless TMDB artwork (backdrop + poster with iso_639_1 == null),
    /// official Clearlogo (pt > en > null), and PT-BR title, synopsis, and genres.
    /// </summary>
    public async Task<CatalogItem> EnrichCatalogArtworkAsync(
        CatalogItem item,
        string language = "pt-BR",
        bool wantCleanPoster = true,
        CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(item.Id)) return item;

        var cacheKey = $"{item.Type}:{item.Id}:{language}:{wantCleanPoster}:{item.IsLandscapePoster}";
        if (_catalogArtworkCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            var isSeries = item.Type.Equals("series", StringComparison.OrdinalIgnoreCase);
            var endpointType = isSeries ? "tv" : "movie";
            int? tmdbId = null;
            if (!string.IsNullOrWhiteSpace(item.TmdbId) && int.TryParse(item.TmdbId, out var directId) && directId > 0)
            {
                tmdbId = directId;
            }
            else
            {
                var probeMeta = new MetaDetail
                {
                    Id = item.Id,
                    ImdbId = item.Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? item.Id : null,
                    Type = item.Type,
                    Name = item.Name
                };
                tmdbId = await ResolveTmdbNumericIdAsync(probeMeta, endpointType, ct).ConfigureAwait(false);
            }
            if (tmdbId is null or <= 0)
            {
                return item;
            }

            var url =
                $"{_baseUrl}/{endpointType}/{tmdbId.Value}?api_key={Uri.EscapeDataString(_apiKey)}" +
                $"&language={Uri.EscapeDataString(language)}" +
                $"&append_to_response=images" +
                $"&include_image_language=null,pt,en";

            using var resp = await SendThrottledGetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return item;

            var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?.AsObject();
            if (root is null) return item;

            var ptTitle = isSeries
                ? FirstNonEmpty(GetNullableStr(root, "name"), item.Name)
                : FirstNonEmpty(GetNullableStr(root, "title"), item.Name);
            var ptDesc = FirstNonEmpty(GetNullableStr(root, "overview"), item.Description);
            var defaultBackdropPath = GetNullableStr(root, "backdrop_path");
            var defaultPosterPath = GetNullableStr(root, "poster_path");

            var (pickedBackdrop, backdropIsTextless) = PickCleanBackdropWithFlag(root["images"]?["backdrops"] as JsonArray);
            var cleanBackdrop = pickedBackdrop
                ?? (!string.IsNullOrWhiteSpace(defaultBackdropPath) ? $"{TmdbBackdropBase}{defaultBackdropPath}" : item.Background);

            var logoUrl = PickBestLogo(root["images"]?["logos"] as JsonArray) ?? item.Logo;

            string? bestPoster = item.Poster;
            bool hasCleanTextlessPoster = item.HasCleanTextlessPoster;
            bool isLandscapePoster = item.IsLandscapePoster;
            if (wantCleanPoster)
            {
                // 1) Sempre prioriza pôster VERTICAL (2:3) genuinamente sem texto (iso_639_1 == null)
                var cleanPoster = PickCleanPoster(root["images"]?["posters"] as JsonArray);
                if (!string.IsNullOrWhiteSpace(cleanPoster))
                {
                    bestPoster = cleanPoster;
                    hasCleanTextlessPoster = true;
                    isLandscapePoster = false;
                }
                else if (backdropIsTextless && !string.IsNullOrWhiteSpace(pickedBackdrop))
                {
                    // 2) Fallback limpo sem texto (PosterImageCache aplica center-crop 2:3 + Home sobrepõe Clearlogo ou título limpo)
                    bestPoster = pickedBackdrop;
                    hasCleanTextlessPoster = true;
                    isLandscapePoster = false;
                }
                else if (item.IsLandscapePoster && !string.IsNullOrWhiteSpace(defaultPosterPath))
                {
                    // 3) Se não existe nenhuma arte sem texto e o addon mandou imagem horizontal, usa pôster vertical oficial do TMDB
                    bestPoster = $"{TmdbPosterBase}{defaultPosterPath}";
                    hasCleanTextlessPoster = false;
                    isLandscapePoster = false;
                }
                else if (string.IsNullOrWhiteSpace(bestPoster) && !string.IsNullOrWhiteSpace(defaultPosterPath))
                {
                    bestPoster = $"{TmdbPosterBase}{defaultPosterPath}";
                    isLandscapePoster = false;
                }
            }

            var genres = new List<string>();
            if (root["genres"] is JsonArray genreArr)
            {
                foreach (var g in genreArr.OfType<JsonObject>())
                {
                    var gName = GetStr(g, "name");
                    if (!string.IsNullOrWhiteSpace(gName)) genres.Add(gName);
                }
            }
            if (genres.Count == 0) genres = item.Genres;

            var vote = root["vote_average"]?.GetValue<double?>();
            var rating = !string.IsNullOrWhiteSpace(item.ImdbRating)
                ? item.ImdbRating
                : (vote is > 0 ? vote.Value.ToString("0.0", CultureInfo.InvariantCulture) : null);

            var releaseDate = isSeries
                ? GetNullableStr(root, "first_air_date")
                : GetNullableStr(root, "release_date");
            var releaseYear = !string.IsNullOrWhiteSpace(releaseDate) && releaseDate!.Length >= 4
                ? releaseDate[..4]
                : item.ReleaseInfo;
            var tmdbStatus = GetNullableStr(root, "status") ?? item.Status;

            var enriched = item with
            {
                Name = string.IsNullOrWhiteSpace(ptTitle) ? item.Name : ptTitle!,
                Description = ptDesc,
                ReleaseInfo = FirstNonEmpty(releaseYear, item.ReleaseInfo),
                Released = FirstNonEmpty(releaseDate, item.Released),
                Status = tmdbStatus,
                Background = cleanBackdrop,
                Poster = bestPoster,
                PosterShape = isLandscapePoster ? item.PosterShape : "poster",
                HasCleanTextlessPoster = hasCleanTextlessPoster,
                HasCleanTextlessBackground = backdropIsTextless,
                Logo = logoUrl,
                Genres = genres,
                ImdbRating = rating
            };

            _catalogArtworkCache[cacheKey] = enriched;
            return enriched;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return item;
        }
    }

    /// <summary>
    /// Fetches full actor/director profile (portrait, PT-BR biography with EN fallback, and Movies & Series filmography).
    /// </summary>
    public async Task<PersonDetail?> GetPersonDetailAsync(
        int? tmdbPersonId,
        string personName,
        string language = "pt-BR",
        CancellationToken ct = default)
    {
        if (!IsConfigured) return null;

        var cacheKey = tmdbPersonId is > 0
            ? $"id:{tmdbPersonId.Value}:{language}"
            : $"name:{personName.Trim().ToLowerInvariant()}:{language}";
        if (_personCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            int? resolvedId = tmdbPersonId is > 0 ? tmdbPersonId : null;
            if (resolvedId is null && !string.IsNullOrWhiteSpace(personName))
            {
                var searchUrl = $"{_baseUrl}/search/person?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}&query={Uri.EscapeDataString(personName.Trim())}&include_adult=false";
                using var sResp = await SendThrottledGetAsync(searchUrl, ct).ConfigureAwait(false);
                if (sResp.IsSuccessStatusCode)
                {
                    var sJson = await sResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var results = JsonNode.Parse(sJson)?["results"] as JsonArray;
                    var first = results?.OfType<JsonObject>().FirstOrDefault();
                    resolvedId = first?["id"]?.GetValue<int?>();
                }
            }

            if (resolvedId is null or <= 0) return null;

            var url = $"{_baseUrl}/person/{resolvedId.Value}?api_key={Uri.EscapeDataString(_apiKey)}&language={Uri.EscapeDataString(language)}&append_to_response=combined_credits";
            using var resp = await SendThrottledGetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var root = JsonNode.Parse(json) as JsonObject;
            if (root is null) return null;

            var name = FirstNonEmpty(GetNullableStr(root, "name"), personName) ?? personName;
            var bio = GetNullableStr(root, "biography");
            var profilePath = GetNullableStr(root, "profile_path");
            var dept = GetNullableStr(root, "known_for_department");

            // If PT-BR biography is empty, fetch English fallback biography
            if (string.IsNullOrWhiteSpace(bio) && !language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var enUrl = $"{_baseUrl}/person/{resolvedId.Value}?api_key={Uri.EscapeDataString(_apiKey)}&language=en-US";
                    using var enResp = await SendThrottledGetAsync(enUrl, ct).ConfigureAwait(false);
                    if (enResp.IsSuccessStatusCode)
                    {
                        var enJson = await enResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        bio = GetNullableStr(JsonNode.Parse(enJson) as JsonObject, "biography");
                    }
                }
                catch
                {
                    // Keep empty bio if fallback fails.
                }
            }

            var movieMap = new Dictionary<int, (CatalogItem Item, double Score)>();
            var seriesMap = new Dictionary<int, (CatalogItem Item, double Score)>();

            void ProcessCreditsArray(JsonArray? arr)
            {
                if (arr is null) return;
                foreach (var obj in arr.OfType<JsonObject>())
                {
                    var mediaType = GetStr(obj, "media_type").ToLowerInvariant();
                    if (mediaType is not ("movie" or "tv")) continue;

                    int? cid = obj["id"]?.GetValue<int?>();
                    if (cid is null or <= 0) continue;

                    var posterPath = GetNullableStr(obj, "poster_path");
                    if (string.IsNullOrWhiteSpace(posterPath)) continue;

                    var title = mediaType == "tv"
                        ? FirstNonEmpty(GetStr(obj, "name"), GetStr(obj, "original_name"))
                        : FirstNonEmpty(GetStr(obj, "title"), GetStr(obj, "original_title"));
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    var releaseDate = mediaType == "tv" ? GetNullableStr(obj, "first_air_date") : GetNullableStr(obj, "release_date");
                    var year = !string.IsNullOrWhiteSpace(releaseDate) && releaseDate!.Length >= 4
                        ? releaseDate[..4]
                        : releaseDate;
                    var backdropPath = GetNullableStr(obj, "backdrop_path");
                    var vote = obj["vote_average"]?.GetValue<double?>();
                    var rating = vote is > 0 ? vote.Value.ToString("0.0", CultureInfo.InvariantCulture) : null;
                    var popularity = obj["popularity"]?.GetValue<double?>() ?? 0.0;
                    var voteCount = obj["vote_count"]?.GetValue<int?>() ?? 0;
                    var score = popularity + Math.Min(voteCount, 2000) * 0.04;

                    var item = new CatalogItem
                    {
                        Id = mediaType == "tv" ? $"tmdb:series:{cid.Value}" : $"tmdb:movie:{cid.Value}",
                        Type = mediaType == "tv" ? "series" : "movie",
                        Name = title!,
                        Poster = $"{TmdbPosterBase}{posterPath}",
                        Background = string.IsNullOrWhiteSpace(backdropPath) ? null : $"{TmdbBackdropBase}{backdropPath}",
                        Description = GetNullableStr(obj, "overview"),
                        ReleaseInfo = year,
                        ImdbRating = rating,
                        AddonBaseUrl = "tmdb"
                    };

                    var target = mediaType == "tv" ? seriesMap : movieMap;
                    if (!target.TryGetValue(cid.Value, out var existing) || score > existing.Score)
                    {
                        target[cid.Value] = (item, score);
                    }
                }
            }

            var credits = root["combined_credits"] as JsonObject;
            ProcessCreditsArray(credits?["cast"] as JsonArray);
            ProcessCreditsArray(credits?["crew"] as JsonArray);

            var detail = new PersonDetail
            {
                Id = resolvedId.Value,
                Name = name,
                Biography = bio,
                ProfileUrl = string.IsNullOrWhiteSpace(profilePath) ? null : $"{TmdbProfileBase}{profilePath}",
                KnownForDepartment = dept,
                Movies = movieMap.Values.OrderByDescending(x => x.Score).Select(x => x.Item).Take(30).ToList(),
                Series = seriesMap.Values.OrderByDescending(x => x.Score).Select(x => x.Item).Take(30).ToList()
            };

            _personCache[cacheKey] = detail;
            _personCache[$"id:{resolvedId.Value}:{language}"] = detail;
            return detail;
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

    private static string? PickCleanBackdrop(JsonArray? backdrops) =>
        PickCleanBackdropWithFlag(backdrops).Url;

    private static (string? Url, bool IsTextless) PickCleanBackdropWithFlag(JsonArray? backdrops)
    {
        if (backdrops is null || backdrops.Count == 0) return (null, false);

        // Strongly prefer textless backdrops (iso_639_1 == null) so Hero & Cards have ZERO baked-in text!
        var best = backdrops.OfType<JsonObject>()
            .Where(b => !string.IsNullOrWhiteSpace(GetNullableStr(b, "file_path")))
            .OrderByDescending(b => string.IsNullOrWhiteSpace(GetNullableStr(b, "iso_639_1")) ? 2 : 0)
            .ThenByDescending(b => b["vote_average"]?.GetValue<double?>() ?? 0.0)
            .ThenByDescending(b => b["width"]?.GetValue<int?>() ?? 0)
            .FirstOrDefault();

        var path = GetNullableStr(best, "file_path");
        bool isTextless = best is not null && string.IsNullOrWhiteSpace(GetNullableStr(best, "iso_639_1"));
        return string.IsNullOrWhiteSpace(path) ? (null, false) : ($"{TmdbBackdropBase}{path}", isTextless);
    }

    private static string? PickCleanPoster(JsonArray? posters)
    {
        if (posters is null || posters.Count == 0) return null;

        // Only replace poster when a genuine textless (iso_639_1 == null) clean artwork poster exists.
        // Prefer standard vertical 2:3 posters (aspect_ratio <= 0.80) with highest community rating/resolution.
        var best = posters.OfType<JsonObject>()
            .Where(p => !string.IsNullOrWhiteSpace(GetNullableStr(p, "file_path")) &&
                        string.IsNullOrWhiteSpace(GetNullableStr(p, "iso_639_1")))
            .OrderByDescending(p =>
            {
                var ar = p["aspect_ratio"]?.GetValue<double?>() ?? 0.667;
                return ar is >= 0.55 and <= 0.80 ? 1 : 0;
            })
            .ThenByDescending(p => p["vote_average"]?.GetValue<double?>() ?? 0.0)
            .ThenByDescending(p => p["vote_count"]?.GetValue<int?>() ?? 0)
            .ThenByDescending(p => p["width"]?.GetValue<int?>() ?? 0)
            .FirstOrDefault();

        var path = GetNullableStr(best, "file_path");
        return string.IsNullOrWhiteSpace(path) ? null : $"{TmdbPosterBase}{path}";
    }

    private static string? PickBestLogo(JsonArray? logos)
    {
        if (logos is null || logos.Count == 0) return null;

        static int LangScore(string? iso) => (iso ?? string.Empty).ToLowerInvariant() switch
        {
            "pt" => 3,
            "en" => 2,
            "" => 1,
            _ => 0
        };

        var best = logos.OfType<JsonObject>()
            .Where(l => !string.IsNullOrWhiteSpace(GetNullableStr(l, "file_path")))
            .OrderByDescending(l => LangScore(GetNullableStr(l, "iso_639_1")))
            .ThenByDescending(l => !(GetNullableStr(l, "file_path") ?? string.Empty).EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(l => l["vote_average"]?.GetValue<double?>() ?? 0.0)
            .FirstOrDefault();

        var path = GetNullableStr(best, "file_path");
        if (string.IsNullOrWhiteSpace(path)) return null;
        // TMDB CDN rasteriza nativamente qualquer logo .svg em .png (Tizen DALi falha em SVGs complexos remotos)
        if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4] + ".png";
        }
        return $"{TmdbLogoBase}{path}";
    }

    private static string? FirstNonEmpty(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) ? a : b;

    private static string GetStr(JsonObject? obj, string key) => GetNullableStr(obj, key) ?? string.Empty;

    private static string? GetNullableStr(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var val) || val is null) return null;
        return val is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : val.ToString();
    }

    public void Dispose()
    {
        _apiGate.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
