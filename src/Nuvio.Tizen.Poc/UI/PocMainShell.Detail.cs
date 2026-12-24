using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Localization;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Core.Storage;
using Nuvio.Tizen.Poc.Player;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI.Player;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Nuvio.Tizen.Core.Subtitles;
using Nuvio.Tizen.Core.Tracking;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) inspired DALi coordinator for Nuvio TV (v1.2.0) on Samsung Tizen 9 & 10:
/// - Startup flow: "Quem está assistindo?" profile picker when signed in, or Login-by-Choice onboarding when signed out
/// - Floating frosted-glass left sidebar drawer + floating top-left navigation pill over full-bleed Hero
/// - Hardware-accelerated 4K playback + Chapters + Next Episode Preloading + Post-Play Movie Recommendations
/// </summary>
public sealed partial class PocMainShell
{

    private void CancelDetailStreamPrefetch(string? keepCacheKey = null)
    {
        lock (_inFlightPrefetchSync)
        {
            if (!string.IsNullOrWhiteSpace(keepCacheKey) &&
                string.Equals(_inFlightPrefetchKey, keepCacheKey, StringComparison.Ordinal))
            {
                return;
            }
            _inFlightPrefetchKey = null;
            _inFlightPrefetchTask = null;
        }
        var prevPf = Interlocked.Exchange(ref _detailPrefetchCts, null);
        try { prevPf?.Cancel(); } catch { }
        try { prevPf?.Dispose(); } catch { }
    }

    private Task<List<AddonStreamItem>>? TryGetInFlightPrefetchTask(string cacheKey)
    {
        lock (_inFlightPrefetchSync)
        {
            if (string.Equals(_inFlightPrefetchKey, cacheKey, StringComparison.Ordinal) &&
                _inFlightPrefetchTask is { IsCanceled: false, IsFaulted: false } task)
            {
                return task;
            }
        }
        return null;
    }

    private async Task OpenDetailAsync(CatalogItem item, int? autoPlaySeason = null, int? autoPlayEpisode = null)
    {
        StopInlineHeroTrailer();
        long detailGen = Interlocked.Increment(ref _detailGeneration);
        var prev = Interlocked.Exchange(ref _detailCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var ct = _detailCts!.Token;

        if (_activeScreen is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies
            or ActiveScreen.Discover or ActiveScreen.Collections or ActiveScreen.Search
            or ActiveScreen.Library or ActiveScreen.SeeAll or ActiveScreen.PersonDetail)
        {
            _originBeforeDetail = _activeScreen;
        }

        UiThreadDispatcher.Post(() =>
        {
            if (_activeScreen != ActiveScreen.Detail)
            {
                _focusBeforeDetail = FocusManager.Instance.GetCurrentFocusView();
            }
            _currentEpisode = null;
            _activeScreen = ActiveScreen.Detail;
            UpdateTopBarVisibilityForScreen();
            // Keep underlying Catalog visible behind _detailView during Stage 1 crossfade (0 -> 350ms) so there is zero hard cut!
            _detailView.Show();
            _detailView.RaiseToTop();
            _detailView.ShowLoading(item, onBackgroundCovered: () =>
            {
                if (_activeScreen == ActiveScreen.Detail && _detailView.Visibility)
                {
                    SetOnlyVisible(_detailView);
                }
            });
        });

        try
        {
            bool enrichTmdb = _store.Current.Settings.EnrichMetadataWithTmdbPtBr && _tmdb.IsConfigured;
            string detailCacheKey = $"{item.Type}:{item.Id}:{item.AddonBaseUrl}:{(enrichTmdb ? 1 : 0)}";
            MetaDetail? meta = null;
            bool fromDetailCache = false;

            if (_detailMetaCache.TryGetValue(detailCacheKey, out var cachedEntry) &&
                (DateTimeOffset.UtcNow - cachedEntry.CachedAt).TotalMinutes < 15)
            {
                meta = cachedEntry.Meta;
                fromDetailCache = true;
            }
            else
            {
                string lookupId = item.Id;
                string? resolvedImdb = lookupId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) ? lookupId : null;
                bool isTmdbId = TmdbMetadataClient.TryParseTmdbNumericId(item.Id, out int tmdbId);

                // Se já temos tt... ou tmdb:..., dispara EnrichMetaAsync no TMDB em paralelo com a busca de episódios!
                Task<MetaDetail>? parallelTmdbTask = null;
                if (enrichTmdb && (isTmdbId || !string.IsNullOrWhiteSpace(resolvedImdb)))
                {
                    var stubForTmdb = new MetaDetail
                    {
                        Id = item.Id,
                        ImdbId = resolvedImdb,
                        Type = item.Type,
                        Name = item.Name,
                        Poster = item.Poster,
                        Background = !string.IsNullOrWhiteSpace(item.Background) ? item.Background : item.LandscapePoster,
                        Logo = item.Logo,
                        Description = item.Description,
                        ReleaseInfo = item.ReleaseInfo,
                        ImdbRating = item.ImdbRating,
                        Genres = item.Genres,
                        AddonBaseUrl = item.AddonBaseUrl
                    };
                    parallelTmdbTask = _tmdb.EnrichMetaAsync(stubForTmdb, "pt-BR", ct);
                }

                if (isTmdbId && _tmdb.IsConfigured)
                {
                    resolvedImdb = await _tmdb.ResolveImdbIdAsync(item.Type, tmdbId, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(resolvedImdb))
                    {
                        lookupId = resolvedImdb!;
                    }
                }

                bool hasPrimaryAddon = !string.IsNullOrWhiteSpace(item.AddonBaseUrl) &&
                                       !item.AddonBaseUrl.Equals("tmdb", StringComparison.OrdinalIgnoreCase);
                bool isSeriesLookup = item.Type.Equals("series", StringComparison.OrdinalIgnoreCase);
                bool canRaceCinemeta = isSeriesLookup &&
                                       lookupId.StartsWith("tt", StringComparison.OrdinalIgnoreCase) &&
                                       (!hasPrimaryAddon || !string.Equals(item.AddonBaseUrl, CinemetaBaseUrl, StringComparison.OrdinalIgnoreCase));

                if (hasPrimaryAddon && canRaceCinemeta)
                {
                    // Padrão epsrapido: dispara addon primário e Cinemeta em paralelo para não travar esperando addon lento
                    async Task<MetaDetail?> TryFetchMetaBoundedAsync(string baseUrl)
                    {
                        try
                        {
                            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            raceCts.CancelAfter(TimeSpan.FromSeconds(4));
                            return await _addons.FetchMetaAsync(baseUrl, item.Type, lookupId, raceCts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            return null;
                        }
                    }

                    var primaryTask = TryFetchMetaBoundedAsync(item.AddonBaseUrl!);
                    var cinemetaTask = TryFetchMetaBoundedAsync(CinemetaBaseUrl);
                    var first = await Task.WhenAny(primaryTask, cinemetaTask).ConfigureAwait(false);
                    var firstMeta = await first.ConfigureAwait(false);
                    if (firstMeta is { Videos.Count: > 0 })
                    {
                        meta = firstMeta;
                        // Se o Cinemeta ganhou, dá até 450ms para o addon primário enriquecer ficha se já estiver quase pronto
                        if (first == cinemetaTask)
                        {
                            var waited = await Task.WhenAny(primaryTask, Task.Delay(450, ct)).ConfigureAwait(false);
                            if (waited == primaryTask)
                            {
                                var pMeta = await primaryTask.ConfigureAwait(false);
                                if (pMeta is not null)
                                {
                                    meta = pMeta.Videos.Count >= firstMeta.Videos.Count
                                        ? pMeta
                                        : pMeta with { Videos = firstMeta.Videos };
                                }
                            }
                        }
                    }
                    else
                    {
                        var otherTask = first == primaryTask ? cinemetaTask : primaryTask;
                        var otherMeta = await otherTask.ConfigureAwait(false);
                        meta = otherMeta is { Videos.Count: > 0 } ? otherMeta : (firstMeta ?? otherMeta);
                    }
                }
                else if (hasPrimaryAddon)
                {
                    try
                    {
                        meta = await _addons.FetchMetaAsync(item.AddonBaseUrl!, item.Type, lookupId, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Fall back below.
                    }
                }

                // Fallback paralelo respeitando a ordem de prioridade dos addons + Cinemeta
                if (meta is null || (item.Type.Equals("series", StringComparison.OrdinalIgnoreCase) && meta.Videos.Count == 0))
                {
                    var manifests = await EnsureManifestsLoadedAsync(ct).ConfigureAwait(false);
                    var candidateUrls = manifests
                        .Where(m => m.SupportsMeta(item.Type) && !string.Equals(m.BaseUrl, item.AddonBaseUrl, StringComparison.OrdinalIgnoreCase))
                        .Select(m => m.BaseUrl)
                        .Append(CinemetaBaseUrl)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (candidateUrls.Count > 0)
                    {
                        var tasks = candidateUrls.Select(async mUrl =>
                        {
                            try
                            {
                                using var perAddonCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                perAddonCts.CancelAfter(TimeSpan.FromSeconds(5));
                                return await _addons.FetchMetaAsync(mUrl, item.Type, lookupId, perAddonCts.Token).ConfigureAwait(false);
                            }
                            catch
                            {
                                return (MetaDetail?)null;
                            }
                        }).ToArray();

                        var candidates = await Task.WhenAll(tasks).ConfigureAwait(false);
                        bool isSeries = item.Type.Equals("series", StringComparison.OrdinalIgnoreCase);
                        foreach (var candidate in candidates)
                        {
                            if (candidate is null) continue;
                            if (candidate.Videos.Count > 0 || meta is null)
                            {
                                meta = candidate;
                                if (candidate.Videos.Count > 0 || !isSeries)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }

                meta ??= new MetaDetail
                {
                    Id = lookupId,
                    ImdbId = resolvedImdb,
                    Type = item.Type,
                    Name = item.Name,
                    Poster = item.Poster,
                    Background = item.Background,
                    Logo = item.Logo,
                    Description = item.Description,
                    ReleaseInfo = item.ReleaseInfo,
                    ImdbRating = item.ImdbRating,
                    Genres = item.Genres,
                    AddonBaseUrl = item.AddonBaseUrl
                };

                if (!string.IsNullOrWhiteSpace(resolvedImdb) && string.IsNullOrWhiteSpace(meta.ImdbId))
                {
                    meta = meta with { ImdbId = resolvedImdb };
                }

                Task<MetaDetail>? deferredTmdbTask = null;
                if (parallelTmdbTask is not null)
                {
                    // Give parallel TMDB up to 380ms grace window; if slower, show Detail IMMEDIATELY and finish TMDB in background!
                    var completed = await Task.WhenAny(parallelTmdbTask, Task.Delay(380, ct)).ConfigureAwait(false);
                    if (completed == parallelTmdbTask)
                    {
                        var enriched = await parallelTmdbTask.ConfigureAwait(false);
                        meta = MergeTmdbMeta(meta, enriched);
                    }
                    else
                    {
                        deferredTmdbTask = parallelTmdbTask;
                    }
                }
                else if (enrichTmdb)
                {
                    // Ex.: kitsu:/mal: (como Black Clover) — NÃO bloqueia a abertura esperando TMDB; dispara em background!
                    deferredTmdbTask = _tmdb.EnrichMetaAsync(meta, "pt-BR", ct);
                }

                if (_detailMetaCache.Count >= 48)
                {
                    _detailMetaCache.Clear();
                }
                _detailMetaCache[detailCacheKey] = (DateTimeOffset.UtcNow, meta);

                if (deferredTmdbTask is not null)
                {
                    _ = FinishTmdbEnrichmentInBackgroundAsync(meta, deferredTmdbTask, detailCacheKey, detailGen, ct);
                }
            }

            ct.ThrowIfCancellationRequested();
            _currentMeta = meta;
            ReconcileSeriesNextUpFromMeta(meta);
            _currentRecommendations = new List<CatalogItem>();
            _postPlayRecsFetchStarted = false;

            if (autoPlaySeason is > 0 && autoPlayEpisode is > 0)
            {
                var ep = meta.Videos.FirstOrDefault(v => v.Season == autoPlaySeason && v.Episode == autoPlayEpisode);
                if (ep is not null)
                {
                    await OpenStreamPickerAsync(meta, ep).ConfigureAwait(false);
                    return;
                }
            }

            UiThreadDispatcher.Post(() =>
            {
                if (Volatile.Read(ref _detailGeneration) != detailGen) return;
                BindDetailToCurrentMeta();
                TriggerDetailStreamPrefetch(meta);
            });
            _ = LoadDetailRecommendationsAsync(meta, detailGen, ct);
            if (enrichTmdb && meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase) && meta.Videos.Count > 0)
            {
                _ = LoadDetailEpisodeRatingsAsync(meta, detailCacheKey, detailGen, ct);
            }
            if (fromDetailCache)
            {
                NuvioDiagnosticsLog.Write("PLAYER", $"DetailView cache HIT (0ms): {meta.Name}");
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded.
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() => SetStatusMessage($"Erro detalhes: {ex.Message}"));
        }
    }

    private static MetaDetail MergeTmdbMeta(MetaDetail baseMeta, MetaDetail enriched) =>
        enriched with
        {
            Id = baseMeta.Id,
            ImdbId = !string.IsNullOrWhiteSpace(enriched.ImdbId) ? enriched.ImdbId : baseMeta.ImdbId,
            Poster = !string.IsNullOrWhiteSpace(enriched.Poster) ? enriched.Poster : baseMeta.Poster,
            Background = !string.IsNullOrWhiteSpace(enriched.Background) ? enriched.Background : baseMeta.Background,
            Logo = !string.IsNullOrWhiteSpace(enriched.Logo) ? enriched.Logo : baseMeta.Logo,
            Videos = baseMeta.Videos.Count > 0 ? baseMeta.Videos : enriched.Videos,
            AddonBaseUrl = !string.IsNullOrWhiteSpace(baseMeta.AddonBaseUrl) ? baseMeta.AddonBaseUrl : enriched.AddonBaseUrl,
            ImdbRating = !string.IsNullOrWhiteSpace(baseMeta.ImdbRating) ? baseMeta.ImdbRating : enriched.ImdbRating
        };

    private async Task FinishTmdbEnrichmentInBackgroundAsync(
        MetaDetail baseMeta,
        Task<MetaDetail> tmdbTask,
        string detailCacheKey,
        long detailGen,
        CancellationToken ct)
    {
        try
        {
            var enriched = await tmdbTask.ConfigureAwait(false);
            if (ct.IsCancellationRequested || Volatile.Read(ref _detailGeneration) != detailGen) return;
            var merged = MergeTmdbMeta(baseMeta, enriched);
            _detailMetaCache[detailCacheKey] = (DateTimeOffset.UtcNow, merged);

            UiThreadDispatcher.Post(() =>
            {
                if (Volatile.Read(ref _detailGeneration) != detailGen) return;
                if (_activeScreen != ActiveScreen.Detail || _currentMeta is null ||
                    !string.Equals(_currentMeta.Id, merged.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _currentMeta = merged;
                BindDetailToCurrentMeta(preservePosition: true);
            });
        }
        catch
        {
            // Background TMDB enrichment is best-effort.
        }
    }

    private async Task LoadDetailEpisodeRatingsAsync(MetaDetail meta, string detailCacheKey, long detailGen, CancellationToken ct)
    {
        try
        {
            var enriched = await _tmdb.EnrichEpisodeRatingsAsync(meta, "pt-BR", ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || Volatile.Read(ref _detailGeneration) != detailGen || ReferenceEquals(enriched, meta)) return;

            _detailMetaCache[detailCacheKey] = (DateTimeOffset.UtcNow, enriched);
            UiThreadDispatcher.Post(() =>
            {
                if (Volatile.Read(ref _detailGeneration) != detailGen) return;
                if (_currentMeta is null || !string.Equals(_currentMeta.Id, enriched.Id, StringComparison.OrdinalIgnoreCase)) return;
                _currentMeta = enriched;
                _detailView.ApplyEpisodeRatingsInPlace(enriched);
            });
        }
        catch
        {
            // Enriquecimento opcional em segundo plano.
        }
    }

    private async Task LoadDetailRecommendationsAsync(MetaDetail meta, long detailGen, CancellationToken ct)
    {
        if (!_tmdb.IsConfigured) return;
        try
        {
            var recs = await _tmdb.GetRecommendationsAsync(meta.Type, meta.Id, meta.ImdbId, "pt-BR", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _detailGeneration) != detailGen) return;
            if (recs.Count > 0)
            {
                _currentRecommendations = recs;
                UiThreadDispatcher.Post(() =>
                {
                    if (Volatile.Read(ref _detailGeneration) != detailGen) return;
                    if (_activeScreen == ActiveScreen.Detail && _currentMeta is not null && string.Equals(_currentMeta.Id, meta.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        _detailView.BindRecommendations(recs);
                    }
                });
            }
        }
        catch
        {
            // Optional recommendations row.
        }
    }

    private void TriggerContinueWatchingPrefetch(WatchProgressEntry wp)
    {
        if (wp is null || string.IsNullOrWhiteSpace(wp.ContentId) || _activeScreen != ActiveScreen.Home)
        {
            return;
        }

        string videoId = !string.IsNullOrWhiteSpace(wp.VideoId)
            ? wp.VideoId.Trim()
            : (wp.Season is > 0 && wp.Episode is > 0 ? $"{wp.ContentId}:{wp.Season.Value}:{wp.Episode.Value}" : wp.ContentId);
        var episodeStub = wp.Season is > 0 && wp.Episode is > 0
            ? new EpisodeItem { Id = videoId, Season = wp.Season.Value, Episode = wp.Episode.Value, Title = wp.EpisodeTitle ?? string.Empty }
            : null;

        StartUnifiedStreamPrefetch(
            sourceTag: "Home",
            contentType: wp.ContentType,
            streamBaseId: wp.ContentId,
            videoId: videoId,
            titleName: wp.Name,
            episode: episodeStub,
            debounceMs: 600,
            stillRelevant: () => _activeScreen is ActiveScreen.Home or ActiveScreen.Detail);
    }

    private void TriggerDetailStreamPrefetch(MetaDetail meta)
    {
        var featuredEp = meta.Type.Equals("series", StringComparison.OrdinalIgnoreCase)
            ? _detailView.GetFeaturedEpisode()
            : null;
        var streamBaseId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var videoId = featuredEp is not null
            ? (!string.IsNullOrWhiteSpace(featuredEp.Id) ? featuredEp.Id : $"{streamBaseId}:{featuredEp.Season}:{featuredEp.Episode}")
            : streamBaseId;

        StartUnifiedStreamPrefetch(
            sourceTag: "Detail",
            contentType: meta.Type,
            streamBaseId: streamBaseId,
            videoId: videoId,
            titleName: meta.Name,
            episode: featuredEp,
            debounceMs: 450,
            stillRelevant: () => _activeScreen == ActiveScreen.Detail && ReferenceEquals(_currentMeta, meta));
    }

    private void TriggerEpisodeFocusPrefetch(MetaDetail meta, EpisodeItem episode)
    {
        var streamBaseId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var videoId = !string.IsNullOrWhiteSpace(episode.Id)
            ? episode.Id
            : $"{streamBaseId}:{episode.Season}:{episode.Episode}";

        StartUnifiedStreamPrefetch(
            sourceTag: $"EpFocus S{episode.Season:00}E{episode.Episode:00}",
            contentType: meta.Type,
            streamBaseId: streamBaseId,
            videoId: videoId,
            titleName: meta.Name,
            episode: episode,
            debounceMs: 400,
            stillRelevant: () => _activeScreen == ActiveScreen.Detail && ReferenceEquals(_currentMeta, meta));
    }

    private void StartUnifiedStreamPrefetch(
        string sourceTag,
        string contentType,
        string streamBaseId,
        string videoId,
        string titleName,
        EpisodeItem? episode,
        int debounceMs,
        Func<bool> stillRelevant)
    {
        if (string.IsNullOrWhiteSpace(videoId)) return;

        // Se já existe um prefetch em andamento para este mesmo videoId (ex.: veio do foco da Home para a DetailView),
        // não cancela nem dispara uma segunda requisição concorrente.
        lock (_inFlightPrefetchSync)
        {
            if (_inFlightPrefetchKey is not null &&
                _inFlightPrefetchKey.Contains($"::{videoId.Trim()}::", StringComparison.OrdinalIgnoreCase) &&
                _inFlightPrefetchTask is { IsCompleted: false })
            {
                return;
            }
        }

        CancelDetailStreamPrefetch();
        var pfCts = new CancellationTokenSource();
        _detailPrefetchCts = pfCts;
        var ct = pfCts.Token;

        _ = Task.Run(async () =>
        {
            string? registeredKey = null;
            try
            {
                await Task.Delay(debounceMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !stillRelevant())
                {
                    return;
                }

                var settings = _store.Current.Settings;
                var debridKeys = _store.Current.DebridKeys;
                bool hasDebrid = !string.IsNullOrWhiteSpace(debridKeys.RealDebridApiKey) ||
                                 !string.IsNullOrWhiteSpace(debridKeys.TorboxApiKey) ||
                                 !string.IsNullOrWhiteSpace(debridKeys.PremiumizeApiKey);
                var manifests = await EnsureManifestsLoadedAsync(ct).ConfigureAwait(false);
                if (manifests.Count == 0 || ct.IsCancellationRequested) return;

                var cacheKey = StreamSearchSessionCache.BuildKey(contentType, videoId, manifests, debridKeys);

                IReadOnlyList<AddonStreamItem> streams;
                if (_streamSessionCache.TryGet(cacheKey, out var cached))
                {
                    streams = cached;
                }
                else
                {
                    Task<List<AddonStreamItem>> fetchTask;
                    lock (_inFlightPrefetchSync)
                    {
                        if (string.Equals(_inFlightPrefetchKey, cacheKey, StringComparison.Ordinal) &&
                            _inFlightPrefetchTask is { IsCanceled: false, IsFaulted: false } existing)
                        {
                            fetchTask = existing;
                        }
                        else
                        {
                            fetchTask = _addons.FetchStreamsAsync(manifests, contentType, videoId, debridKeys, ct);
                            _inFlightPrefetchKey = cacheKey;
                            _inFlightPrefetchTask = fetchTask;
                            registeredKey = cacheKey;
                        }
                    }

                    streams = await fetchTask.ConfigureAwait(false);
                    if (ct.IsCancellationRequested || streams.Count == 0) return;
                    _streamSessionCache.Set(cacheKey, streams);
                }

                if (ct.IsCancellationRequested || !stillRelevant()) return;

                // Se AutoPlay estiver ativo, já pré-aquece o redirect + TLS + 256 KB iniciais da fonte #1!
                if (settings.AutoPlayBestSource)
                {
                    var ordered = OrderStreamsWithRememberedPreference(streams, episode, hasDebrid, settings, titleName, streamBaseId);
                    var safe = BuildSafeFailoverCandidates(ordered, episode, titleName, settings.PreferredAudioLanguage);
                    var top = safe.FirstOrDefault(s => s.IsDirectHttp && !string.IsNullOrWhiteSpace(s.Url));
                    if (top is not null)
                    {
                        await _player.PrewarmStreamUrlAsync(top.Url!, top.ProxyRequestHeaders, ct).ConfigureAwait(false);
                        NuvioDiagnosticsLog.Write("PLAYER", $"Prefetch + Prewarm {sourceTag} pronto ({videoId}): {top.AddonName} ({streams.Count} fontes)");
                        return;
                    }
                }

                NuvioDiagnosticsLog.Write("PLAYER", $"Prefetch {sourceTag} pronto ({videoId}): {streams.Count} fontes em cache");
            }
            catch (OperationCanceledException)
            {
                // Esperado ao trocar de card ou sair da tela.
            }
            catch
            {
                // Otimização silenciosa em background.
            }
            finally
            {
                if (registeredKey is not null)
                {
                    lock (_inFlightPrefetchSync)
                    {
                        if (string.Equals(_inFlightPrefetchKey, registeredKey, StringComparison.Ordinal))
                        {
                            _inFlightPrefetchKey = null;
                            _inFlightPrefetchTask = null;
                        }
                    }
                }
            }
        }, ct);
    }

    private async Task OpenFromContinueWatchingAsync(WatchProgressEntry wp)
    {
        var preview = new CatalogItem
        {
            Id = wp.ContentId,
            Type = wp.ContentType,
            Name = wp.Name,
            Poster = wp.Poster,
            Background = wp.Backdrop,
            Logo = wp.Logo
        };
        await OpenDetailAsync(preview, wp.Season, wp.Episode).ConfigureAwait(false);
    }

    private Task ToggleLibraryForCatalogItemAsync(CatalogItem item) =>
        ToggleLibraryForMetaAsync(new MetaDetail
        {
            Id = item.Id,
            Type = item.Type,
            Name = item.Name,
            Poster = item.Poster,
            Background = item.Background,
            Logo = item.Logo,
            Description = item.Description,
            ReleaseInfo = item.ReleaseInfo,
            ImdbRating = item.ImdbRating,
            Genres = item.Genres,
            AddonBaseUrl = item.AddonBaseUrl
        });

    private async Task ToggleLibraryForMetaAsync(MetaDetail meta)
    {
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var exists = _store.Current.LibraryItems.Any(i =>
            i.Id.Equals(contentId, StringComparison.OrdinalIgnoreCase) &&
            i.Type.Equals(meta.Type, StringComparison.OrdinalIgnoreCase));

        LibraryItem? added = null;
        _store.Update(prev =>
        {
            if (exists)
            {
                return prev with
                {
                    LibraryItems = prev.LibraryItems.Where(i =>
                        !(i.Id.Equals(contentId, StringComparison.OrdinalIgnoreCase) &&
                          i.Type.Equals(meta.Type, StringComparison.OrdinalIgnoreCase))).ToList()
                };
            }

            added = new LibraryItem
            {
                Id = contentId,
                Type = meta.Type,
                Name = meta.Name,
                Poster = meta.Poster,
                Background = meta.Background,
                Logo = meta.Logo,
                Description = meta.Description,
                ReleaseInfo = meta.ReleaseInfo,
                ImdbRating = meta.ImdbRating,
                Genres = meta.Genres,
                AddonBaseUrl = meta.AddonBaseUrl,
                AddedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            return prev with { LibraryItems = prev.LibraryItems.Prepend(added).ToList() };
        });

        UiThreadDispatcher.Post(() =>
        {
            RefreshLibraryView();
            var libIds = _store.Current.LibraryItems.Select(l => l.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _homeView.UpdateLibrarySet(libIds);
            if (_currentMeta is not null && ReferenceEquals(_currentMeta, meta))
            {
                _detailView.UpdateBookmarkAndWatchedState(!exists, IsContentWatched(_currentMeta.Id));
            }
            SetStatusMessage(exists ? $"Removido da Biblioteca: {meta.Name}" : $"Adicionado à Biblioteca: {meta.Name}");
        });

        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            try
            {
                var updatedSession = exists
                    ? await _supabase.DeleteLibraryItemAsync(state.ServerConfig, session, state.ActiveProfileId, contentId, meta.Type).ConfigureAwait(false)
                    : await _supabase.PushLibraryItemAsync(state.ServerConfig, session, state.ActiveProfileId, added!).ConfigureAwait(false);
                UpdateSessionIfRefreshed(updatedSession);
            }
            catch { /* keep local */ }
        }

        _ = PushTrackingWatchlistAsync(contentId, meta.Type, add: !exists);
    }

    private async Task ToggleWatchedAsync(MetaDetail meta, EpisodeItem? episode)
    {
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var progKey = WatchProgressEntry.BuildProgressKey(contentId, episode?.Season, episode?.Episode);
        var altProgKey = WatchProgressEntry.BuildProgressKey(meta.Id, episode?.Season, episode?.Episode);
        var item = new WatchedItemEntry
        {
            ContentId = contentId,
            ContentType = meta.Type,
            Title = episode is not null ? $"{meta.Name} — S{episode.Season:00}E{episode.Episode:00}" : meta.Name,
            Season = episode?.Season,
            Episode = episode?.Episode,
            WatchedAtMs = nowMs
        };

        bool markedAsWatched = false;
        WatchProgressEntry? completedProgress = null;
        var removedProgressKeys = new List<string>();
        var removedWatchedKeys = new List<(string ContentId, int? Season, int? Episode)>();

        _store.Update(prev =>
        {
            bool existsInWatched = prev.WatchedItems.Any(w =>
                (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) ||
                 w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)) &&
                w.Season == item.Season && w.Episode == item.Episode);

            var existingProg = prev.WatchProgress.FirstOrDefault(w =>
                string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(w.ProgressKey, altProgKey, StringComparison.OrdinalIgnoreCase));

            bool wasWatched = existsInWatched || (existingProg?.IsCompleted == true);

            if (wasWatched)
            {
                // Match Nuvio Android removeFromHistoryInternal: remove both WatchedItems and WatchProgress
                markedAsWatched = false;
                var nextWatched = new List<WatchedItemEntry>(prev.WatchedItems.Count);
                foreach (var w in prev.WatchedItems)
                {
                    bool match = (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) ||
                                  w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)) &&
                                 w.Season == item.Season && w.Episode == item.Episode;
                    if (match)
                    {
                        removedWatchedKeys.Add((w.ContentId, w.Season, w.Episode));
                    }
                    else
                    {
                        nextWatched.Add(w);
                    }
                }
                removedWatchedKeys.Add((contentId, item.Season, item.Episode));
                if (!string.Equals(meta.Id, contentId, StringComparison.OrdinalIgnoreCase))
                {
                    removedWatchedKeys.Add((meta.Id, item.Season, item.Episode));
                }

                foreach (var w in prev.WatchProgress)
                {
                    if (string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(w.ProgressKey, altProgKey, StringComparison.OrdinalIgnoreCase))
                    {
                        removedProgressKeys.Add(w.ProgressKey);
                    }
                }
                if (removedProgressKeys.Count == 0) removedProgressKeys.Add(progKey);

                var removeSet = new HashSet<string>(removedProgressKeys, StringComparer.OrdinalIgnoreCase);
                var nextProg = prev.WatchProgress.Where(w => !removeSet.Contains(w.ProgressKey)).ToList();
                return prev with { WatchProgress = nextProg, WatchedItems = nextWatched };
            }
            else
            {
                // Match Nuvio Android markAsCompletedInternal: set position = duration (100% completed) + mark watched
                markedAsWatched = true;
                long durationMs = existingProg is { DurationMs: > 1 } ? existingProg.DurationMs : 1L;
                NextEpisodeResolution nextEpRes = default;
                if (episode is { Season: > 0, Episode: > 0 } && meta.Videos.Count > 0)
                {
                    nextEpRes = meta.TryResolveNextAiredEpisode(episode.Season, episode.Episode, episode.Id);
                }
                completedProgress = new WatchProgressEntry
                {
                    ProgressKey = progKey,
                    ContentId = contentId,
                    ContentType = string.IsNullOrWhiteSpace(meta.Type) ? "movie" : meta.Type,
                    VideoId = episode is not null
                        ? (!string.IsNullOrWhiteSpace(episode.Id) ? episode.Id : $"{contentId}:{episode.Season}:{episode.Episode}")
                        : contentId,
                    Name = meta.Name,
                    Poster = existingProg?.Poster ?? meta.Poster ?? meta.Background,
                    Backdrop = existingProg?.Backdrop ?? meta.Background,
                    Logo = existingProg?.Logo ?? meta.Logo,
                    Season = episode?.Season,
                    Episode = episode?.Episode,
                    EpisodeTitle = episode?.Title ?? existingProg?.EpisodeTitle,
                    PositionMs = durationMs,
                    DurationMs = durationMs,
                    LastWatchedMs = nowMs,
                    NextUpVerifiedSeason = nextEpRes.HasKnownCatalog ? episode?.Season : null,
                    NextUpVerifiedEpisode = nextEpRes.HasKnownCatalog ? episode?.Episode : null,
                    HasNextAiredEpisode = nextEpRes.HasKnownCatalog ? nextEpRes.HasNextEpisode : null,
                    NextAiredSeason = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextSeason : null,
                    NextAiredEpisode = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisode : null,
                    NextAiredVideoId = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextVideoId : null,
                    NextAiredEpisodeTitle = nextEpRes.HasKnownCatalog && nextEpRes.HasNextEpisode ? nextEpRes.NextEpisodeTitle : null
                };

                var nextProg = prev.WatchProgress
                    .Where(w =>
                        !string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(w.ProgressKey, altProgKey, StringComparison.OrdinalIgnoreCase))
                    .Prepend(completedProgress)
                    .Take(100)
                    .ToList();

                var nextWatched = existsInWatched
                    ? prev.WatchedItems
                    : prev.WatchedItems.Prepend(item).ToList();

                return prev with { WatchProgress = nextProg, WatchedItems = nextWatched };
            }
        });

        if (!markedAsWatched &&
            (string.Equals(_markedCompletedProgressKey, progKey, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(_markedCompletedProgressKey, altProgKey, StringComparison.OrdinalIgnoreCase)))
        {
            _markedCompletedProgressKey = null;
        }

        UiThreadDispatcher.Post(() =>
        {
            PushHomeDataToUi(_loadedManifests.Count);
            if (_currentMeta is not null && ReferenceEquals(_currentMeta, meta))
            {
                BindDetailToCurrentMeta(preservePosition: true);
            }
        });

        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            try
            {
                var curSession = session;
                if (markedAsWatched)
                {
                    if (completedProgress is not null)
                    {
                        curSession = await _supabase.PushWatchProgressAsync(state.ServerConfig, curSession, state.ActiveProfileId, completedProgress).ConfigureAwait(false);
                    }
                    curSession = await _supabase.PushWatchedItemAsync(state.ServerConfig, curSession, state.ActiveProfileId, item).ConfigureAwait(false);
                }
                else
                {
                    if (removedWatchedKeys.Count > 0)
                    {
                        curSession = await _supabase.DeleteWatchedItemsAsync(state.ServerConfig, curSession, state.ActiveProfileId, removedWatchedKeys).ConfigureAwait(false);
                    }
                    foreach (var keyToDel in removedProgressKeys.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        curSession = await _supabase.DeleteWatchProgressAsync(state.ServerConfig, curSession, state.ActiveProfileId, keyToDel).ConfigureAwait(false);
                    }
                }
                UpdateSessionIfRefreshed(curSession);
            }
            catch { /* keep local */ }
        }

        _ = PushTrackingWatchedAsync(contentId, meta.Type, episode?.Season, episode?.Episode, markedAsWatched);
    }

    private void OpenSeasonActionMenu(MetaDetail meta, int season)
    {
        var seasonEps = meta.Videos
            .Where(v => v.Season == season)
            .OrderBy(v => v.Episode)
            .ToList();
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;

        var watchedSet = _store.Current.WatchedItems
            .Where(w => w.Season == season && w.Episode is > 0 &&
                (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) ||
                 w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(w => w.Episode!.Value)
            .ToHashSet();

        bool allWatched = seasonEps.Count > 0 && seasonEps.All(e => watchedSet.Contains(e.Episode));
        var nextToPlay = seasonEps.FirstOrDefault(e => !watchedSet.Contains(e.Episode)) ?? seasonEps.FirstOrDefault();

        var actions = new List<NuvioActionMenuOverlay.MenuAction>();
        if (nextToPlay is not null)
        {
            actions.Add(new NuvioActionMenuOverlay.MenuAction(
                $"Reproduzir T{season} · E{nextToPlay.Episode}",
                "ic_nuvio_play.svg",
                () => _ = OpenStreamPickerAsync(meta, nextToPlay)));
        }

        if (!allWatched)
        {
            actions.Add(new NuvioActionMenuOverlay.MenuAction(
                $"Marcar temporada {season} como assistida",
                "ic_nuvio_check.svg",
                () => _ = SetSeasonWatchedAsync(meta, season, watched: true)));
        }

        if (watchedSet.Count > 0)
        {
            actions.Add(new NuvioActionMenuOverlay.MenuAction(
                $"Marcar temporada {season} como não assistida",
                "ic_nav_series.svg",
                () => _ = SetSeasonWatchedAsync(meta, season, watched: false),
                IsDestructive: true));
        }

        actions.Add(new NuvioActionMenuOverlay.MenuAction(
            "Fechar",
            "ic_player_close.svg",
            () => { }));

        _actionMenu.Open($"TEMPORADA {season} · {seasonEps.Count} EPISÓDIOS", meta.Name, actions);
    }

    private void OpenEpisodeActionMenu(MetaDetail meta, EpisodeItem ep)
    {
        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var progKey = WatchProgressEntry.BuildProgressKey(contentId, ep.Season, ep.Episode);
        var altProgKey = WatchProgressEntry.BuildProgressKey(meta.Id, ep.Season, ep.Episode);
        var existingProg = _store.Current.WatchProgress.FirstOrDefault(w =>
            string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(w.ProgressKey, altProgKey, StringComparison.OrdinalIgnoreCase));

        bool isWatched = _store.Current.WatchedItems.Any(w =>
            w.Season == ep.Season && w.Episode == ep.Episode &&
            (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) ||
             w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase))) ||
            (existingProg?.IsCompleted == true);

        var actions = new List<NuvioActionMenuOverlay.MenuAction>
        {
            new("Reproduzir", "ic_nuvio_play.svg", () => _ = OpenStreamPickerAsync(meta, ep, forceManualPicker: false)),
            new("Escolher fonte", "ic_player_source.svg", () => _ = OpenStreamPickerAsync(meta, ep, forceManualPicker: true)),
            new(isWatched ? "Marcar como não assistido" : "Marcar como assistido", "ic_nuvio_check.svg", () => _ = ToggleWatchedAsync(meta, ep))
        };

        if (existingProg is { IsCompleted: false })
        {
            var keyToRemove = existingProg.ProgressKey;
            actions.Add(new NuvioActionMenuOverlay.MenuAction(
                "Remover de Continue Assistindo",
                "ic_player_close.svg",
                () => _ = RemoveContinueWatchingAsync(keyToRemove),
                IsDestructive: true));
        }

        actions.Add(new NuvioActionMenuOverlay.MenuAction(
            $"Marcar temporada {ep.Season} como assistida",
            "ic_nav_library.svg",
            () => _ = SetSeasonWatchedAsync(meta, ep.Season, watched: true)));

        actions.Add(new NuvioActionMenuOverlay.MenuAction(
            "Fechar",
            "ic_player_close.svg",
            () => { }));

        var title = string.IsNullOrWhiteSpace(ep.Title) ? $"Episódio {ep.Episode}" : ep.Title;
        _actionMenu.Open($"T{ep.Season} · E{ep.Episode} · {meta.Name}", title, actions);
    }

    private async Task SetSeasonWatchedAsync(MetaDetail meta, int season, bool watched)
    {
        var seasonEps = meta.Videos.Where(v => v.Season == season).OrderBy(v => v.Episode).ToList();
        if (seasonEps.Count == 0) return;

        var contentId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId! : meta.Id;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var addedEntries = new List<WatchedItemEntry>();
        var completedProgressEntries = new List<WatchProgressEntry>();
        var removedProgressKeys = new List<string>();

        _store.Update(prev =>
        {
            var nextWatched = prev.WatchedItems.ToList();
            var nextProg = prev.WatchProgress.ToList();

            if (watched)
            {
                foreach (var ep in seasonEps)
                {
                    var progKey = WatchProgressEntry.BuildProgressKey(contentId, season, ep.Episode);
                    var altProgKey = WatchProgressEntry.BuildProgressKey(meta.Id, season, ep.Episode);
                    var existingProg = nextProg.FirstOrDefault(w =>
                        string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(w.ProgressKey, altProgKey, StringComparison.OrdinalIgnoreCase));

                    long durationMs = existingProg is { DurationMs: > 1 } ? existingProg.DurationMs : 1L;
                    var epNextRes = meta.Videos.Count > 0
                        ? meta.TryResolveNextAiredEpisode(season, ep.Episode, ep.Id)
                        : default;
                    var completedProg = new WatchProgressEntry
                    {
                        ProgressKey = progKey,
                        ContentId = contentId,
                        ContentType = string.IsNullOrWhiteSpace(meta.Type) ? "series" : meta.Type,
                        VideoId = !string.IsNullOrWhiteSpace(ep.Id) ? ep.Id : $"{contentId}:{season}:{ep.Episode}",
                        Name = meta.Name,
                        Poster = existingProg?.Poster ?? meta.Poster ?? meta.Background,
                        Backdrop = existingProg?.Backdrop ?? meta.Background,
                        Logo = existingProg?.Logo ?? meta.Logo,
                        Season = season,
                        Episode = ep.Episode,
                        EpisodeTitle = ep.Title ?? existingProg?.EpisodeTitle,
                        PositionMs = durationMs,
                        DurationMs = durationMs,
                        LastWatchedMs = nowMs,
                        NextUpVerifiedSeason = epNextRes.HasKnownCatalog ? season : null,
                        NextUpVerifiedEpisode = epNextRes.HasKnownCatalog ? ep.Episode : null,
                        HasNextAiredEpisode = epNextRes.HasKnownCatalog ? epNextRes.HasNextEpisode : null,
                        NextAiredSeason = epNextRes.HasKnownCatalog && epNextRes.HasNextEpisode ? epNextRes.NextSeason : null,
                        NextAiredEpisode = epNextRes.HasKnownCatalog && epNextRes.HasNextEpisode ? epNextRes.NextEpisode : null,
                        NextAiredVideoId = epNextRes.HasKnownCatalog && epNextRes.HasNextEpisode ? epNextRes.NextVideoId : null,
                        NextAiredEpisodeTitle = epNextRes.HasKnownCatalog && epNextRes.HasNextEpisode ? epNextRes.NextEpisodeTitle : null
                    };

                    nextProg.RemoveAll(w =>
                        string.Equals(w.ProgressKey, progKey, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(w.ProgressKey, altProgKey, StringComparison.OrdinalIgnoreCase));
                    nextProg.Insert(0, completedProg);
                    completedProgressEntries.Add(completedProg);

                    bool exists = nextWatched.Any(w =>
                        w.Season == season && w.Episode == ep.Episode &&
                        (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) ||
                         w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)));
                    if (!exists)
                    {
                        var entry = new WatchedItemEntry
                        {
                            ContentId = contentId,
                            ContentType = meta.Type,
                            Title = $"{meta.Name} — S{season:00}E{ep.Episode:00}",
                            Season = season,
                            Episode = ep.Episode,
                            WatchedAtMs = nowMs
                        };
                        nextWatched.Insert(0, entry);
                        addedEntries.Add(entry);
                    }
                }
                if (nextProg.Count > 100) nextProg = nextProg.Take(100).ToList();
            }
            else
            {
                nextWatched = nextWatched.Where(w =>
                    !(w.Season == season &&
                      (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) ||
                       w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase)))).ToList();

                var seasonKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var ep in seasonEps)
                {
                    seasonKeys.Add(WatchProgressEntry.BuildProgressKey(contentId, season, ep.Episode));
                    seasonKeys.Add(WatchProgressEntry.BuildProgressKey(meta.Id, season, ep.Episode));
                }
                foreach (var w in nextProg)
                {
                    if (seasonKeys.Contains(w.ProgressKey) ||
                        (w.Season == season &&
                         (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) ||
                          w.ContentId.Equals(meta.Id, StringComparison.OrdinalIgnoreCase))))
                    {
                        removedProgressKeys.Add(w.ProgressKey);
                    }
                }
                var removeSet = new HashSet<string>(removedProgressKeys, StringComparer.OrdinalIgnoreCase);
                nextProg = nextProg.Where(w => !removeSet.Contains(w.ProgressKey)).ToList();
            }

            return prev with { WatchProgress = nextProg, WatchedItems = nextWatched };
        });

        UiThreadDispatcher.Post(() =>
        {
            PushHomeDataToUi(_loadedManifests.Count);
            if (_currentMeta is not null && ReferenceEquals(_currentMeta, meta))
            {
                BindDetailToCurrentMeta(preservePosition: true);
            }
            SetStatusMessage(watched
                ? $"Temporada {season} de {meta.Name} marcada como assistida."
                : $"Temporada {season} de {meta.Name} marcada como não assistida.");
        });

        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            var currentSession = session;
            if (watched)
            {
                foreach (var prog in completedProgressEntries)
                {
                    try
                    {
                        currentSession = await _supabase.PushWatchProgressAsync(state.ServerConfig, currentSession, state.ActiveProfileId, prog).ConfigureAwait(false);
                    }
                    catch { /* keep local */ }
                }
                foreach (var entry in addedEntries)
                {
                    try
                    {
                        currentSession = await _supabase.PushWatchedItemAsync(state.ServerConfig, currentSession, state.ActiveProfileId, entry).ConfigureAwait(false);
                    }
                    catch { /* keep local */ }
                }
            }
            else
            {
                var watchedDeletes = new List<(string ContentId, int? Season, int? Episode)>(seasonEps.Count * 2);
                foreach (var ep in seasonEps)
                {
                    watchedDeletes.Add((contentId, season, ep.Episode));
                    if (!string.Equals(meta.Id, contentId, StringComparison.OrdinalIgnoreCase))
                    {
                        watchedDeletes.Add((meta.Id, season, ep.Episode));
                    }
                }
                try
                {
                    currentSession = await _supabase.DeleteWatchedItemsAsync(state.ServerConfig, currentSession, state.ActiveProfileId, watchedDeletes).ConfigureAwait(false);
                }
                catch { /* keep local */ }

                foreach (var keyToDel in removedProgressKeys.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        currentSession = await _supabase.DeleteWatchProgressAsync(state.ServerConfig, currentSession, state.ActiveProfileId, keyToDel).ConfigureAwait(false);
                    }
                    catch { /* keep local */ }
                }
            }
            UpdateSessionIfRefreshed(currentSession);
        }
    }

    private void OpenPosterOptionsForCatalogItem(CatalogItem item, WatchProgressEntry? cwToRemove)
    {
        var lookupId = item.Id;
        bool inLib = _store.Current.LibraryItems.Any(i => i.Id.Equals(lookupId, StringComparison.OrdinalIgnoreCase));

        EpisodeItem? cwEpisode = cwToRemove is { Season: > 0, Episode: > 0 }
            ? new EpisodeItem
            {
                Id = !string.IsNullOrWhiteSpace(cwToRemove.VideoId)
                    ? cwToRemove.VideoId
                    : $"{item.Id}:{cwToRemove.Season}:{cwToRemove.Episode}",
                Season = cwToRemove.Season.Value,
                Episode = cwToRemove.Episode.Value,
                Title = cwToRemove.EpisodeTitle ?? $"Episódio {cwToRemove.Episode.Value}"
            }
            : null;

        bool watched;
        if (cwEpisode is not null)
        {
            var epKey = WatchProgressEntry.BuildProgressKey(lookupId, cwEpisode.Season, cwEpisode.Episode);
            watched = _store.Current.WatchedItems.Any(w =>
                          w.Season == cwEpisode.Season && w.Episode == cwEpisode.Episode &&
                          w.ContentId.Equals(lookupId, StringComparison.OrdinalIgnoreCase)) ||
                      _store.Current.WatchProgress.Any(w =>
                          string.Equals(w.ProgressKey, epKey, StringComparison.OrdinalIgnoreCase) && w.IsCompleted);
        }
        else
        {
            watched = IsContentWatched(lookupId);
        }

        bool canPlayDirect = item.Type.Equals("movie", StringComparison.OrdinalIgnoreCase) || cwEpisode is not null;

        _posterOptions.OpenForCatalogItem(
            item,
            inLibrary: inLib,
            isWatched: watched,
            progressToRemove: cwToRemove,
            onOpenDetails: () => _ = OpenDetailAsync(item),
            onDirectStreams: canPlayDirect
                ? () => _ = OpenDirectMovieStreamsAsync(item, forceManualPicker: false, episode: cwEpisode)
                : null,
            onChooseSource: canPlayDirect
                ? () => _ = OpenDirectMovieStreamsAsync(item, forceManualPicker: true, episode: cwEpisode)
                : null,
            onToggleLibrary: () => _ = ToggleLibraryForMetaAsync(new MetaDetail
            {
                Id = item.Id,
                Type = item.Type,
                Name = item.Name,
                Poster = item.Poster,
                Background = item.Background,
                Logo = item.Logo,
                Description = item.Description,
                ReleaseInfo = item.ReleaseInfo,
                ImdbRating = item.ImdbRating,
                Genres = item.Genres,
                AddonBaseUrl = item.AddonBaseUrl
            }),
            onToggleWatched: () => _ = ToggleWatchedAsync(new MetaDetail
            {
                Id = item.Id,
                Type = item.Type,
                Name = item.Name,
                Poster = item.Poster,
                Background = item.Background,
                Logo = item.Logo
            }, cwEpisode),
            onRemoveContinueWatching: cwToRemove is not null
                ? () => _ = RemoveContinueWatchingAsync(cwToRemove.ProgressKey)
                : null);
    }

    private void OpenPosterOptionsForContinueWatching(WatchProgressEntry wp)
    {
        var item = new CatalogItem
        {
            Id = wp.ContentId,
            Type = wp.ContentType,
            Name = wp.Name,
            Poster = wp.Poster,
            Background = wp.Backdrop,
            Logo = wp.Logo
        };
        OpenPosterOptionsForCatalogItem(item, wp);
    }

    private async Task RemoveContinueWatchingAsync(string progressKey)
    {
        var targetEntry = _store.Current.WatchProgress.FirstOrDefault(w =>
            string.Equals(w.ProgressKey, progressKey, StringComparison.OrdinalIgnoreCase));
        var seriesKey = targetEntry?.NormalizedSeriesKey;

        var keysToRemove = _store.Current.WatchProgress
            .Where(w =>
                string.Equals(w.ProgressKey, progressKey, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(seriesKey) &&
                 string.Equals(w.NormalizedSeriesKey, seriesKey, StringComparison.OrdinalIgnoreCase)))
            .Select(w => w.ProgressKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (keysToRemove.Count == 0) keysToRemove.Add(progressKey);
        var removeSet = new HashSet<string>(keysToRemove, StringComparer.OrdinalIgnoreCase);

        _store.Update(prev => prev with
        {
            WatchProgress = prev.WatchProgress.Where(w => !removeSet.Contains(w.ProgressKey)).ToList()
        });
        UiThreadDispatcher.Post(() => PushHomeDataToUi(_loadedManifests.Count));

        var state = _store.Current;
        if (state.AuthSession is { IsAuthenticated: true } session)
        {
            var curSession = session;
            foreach (var key in keysToRemove)
            {
                try
                {
                    curSession = await _supabase.DeleteWatchProgressAsync(state.ServerConfig, curSession, state.ActiveProfileId, key).ConfigureAwait(false);
                    UpdateSessionIfRefreshed(curSession);
                }
                catch { /* ignore */ }
            }
        }
    }

    private async Task OpenPersonDetailAsync(CastMemberItem member)
    {
        var prev = Interlocked.Exchange(ref _personCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var ct = _personCts!.Token;

        UiThreadDispatcher.Post(() =>
        {
            _focusBeforePerson = FocusManager.Instance.GetCurrentFocusView();
            _activeScreen = ActiveScreen.PersonDetail;
            UpdateTopBarVisibilityForScreen();
            SetOnlyVisible(_personDetailView);
            _personDetailView.ShowLoading(member);
        });

        try
        {
            var person = await _tmdb.GetPersonDetailAsync(member.TmdbId, member.Name, "pt-BR", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            UiThreadDispatcher.Post(() =>
            {
                if (_activeScreen != ActiveScreen.PersonDetail) return;
                if (person is not null)
                {
                    _personDetailView.BindPerson(person);
                }
                else
                {
                    _personDetailView.BindPerson(new PersonDetail
                    {
                        Name = member.Name,
                        ProfileUrl = member.ProfileUrl,
                        Biography = string.Empty
                    });
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer navigation.
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() => SetStatusMessage($"Erro ao carregar perfil de {member.Name}: {ex.Message}"));
        }
    }

    private void BindDetailToCurrentMeta(bool preservePosition = false)
    {
        if (_currentMeta is null) return;
        var state = _store.Current;
        var contentId = !string.IsNullOrWhiteSpace(_currentMeta.ImdbId) ? _currentMeta.ImdbId! : _currentMeta.Id;
        bool inLib = state.LibraryItems.Any(i => i.Id.Equals(contentId, StringComparison.OrdinalIgnoreCase) || i.Id.Equals(_currentMeta.Id, StringComparison.OrdinalIgnoreCase));
        bool movieWatched = IsContentWatched(contentId) || IsContentWatched(_currentMeta.Id);

        var progMap = state.WatchProgress.ToDictionary(w => w.ProgressKey, w => w, StringComparer.OrdinalIgnoreCase);
        var epWatched = state.WatchedItems
            .Where(w => w.Season is > 0 && w.Episode is > 0 &&
                (w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase) || w.ContentId.Equals(_currentMeta.Id, StringComparison.OrdinalIgnoreCase)))
            .Select(w => $"{_currentMeta.Id}:{w.Season}:{w.Episode}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _detailView.BindMeta(_currentMeta, inLib, movieWatched, progMap, epWatched, preservePosition);
    }

    private bool IsContentWatched(string contentId) =>
        _store.Current.WatchedItems.Any(w => w.Season is null or <= 0 && w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase)) ||
        _store.Current.WatchProgress.Any(w => w.Season is null or <= 0 && w.IsCompleted && w.ContentId.Equals(contentId, StringComparison.OrdinalIgnoreCase));
}
