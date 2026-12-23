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

    private async Task RefreshCatalogsAsync()
    {
        var previous = Interlocked.Exchange(ref _catalogCts, new CancellationTokenSource());
        previous?.Cancel();
        previous?.Dispose();
        var ct = _catalogCts!.Token;

        var state = _store.Current;
        UiThreadDispatcher.Post(() =>
        {
            _homeView.SetLoadingMessage($"Carregando catálogos (Filmes e Séries) de {state.AddonUrls.Count} addons...");
        });

        try
        {
            using var manifestGate = new SemaphoreSlim(4, 4);
            var manifestTasks = state.AddonUrls.Select(async u =>
            {
                await manifestGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var mTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    mTimeout.CancelAfter(TimeSpan.FromSeconds(6));
                    return await SafeFetchManifestAsync(u, mTimeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    manifestGate.Release();
                }
            }).ToList();

            var manifests = (await Task.WhenAll(manifestTasks).ConfigureAwait(false))
                .Where(m => m is not null)
                .Cast<AddonManifest>()
                .ToList();

            ct.ThrowIfCancellationRequested();
            _loadedManifests = manifests;

            if (manifests.Count > 0)
            {
                _store.Update(prev =>
                {
                    var nextNames = new Dictionary<string, string>(prev.AddonNames, StringComparer.OrdinalIgnoreCase);
                    foreach (var m in manifests)
                    {
                        if (!string.IsNullOrWhiteSpace(m.Name))
                        {
                            nextNames[m.BaseUrl] = m.Name;
                        }
                    }
                    return prev with { AddonNames = nextNames };
                });
            }

            int refreshGen = Interlocked.Increment(ref _homeRefreshGen);
            var allSelected = StremioAddonClient.SelectBalancedHomeCatalogs(manifests, state.HomeCatalogOrder, maxRows: 64);

            if (!allSelected.Any(s => s.Catalog.Type.Equals("series", StringComparison.OrdinalIgnoreCase)))
            {
                var cinemetaManifest = manifests.FirstOrDefault(m => m.BaseUrl.Contains("cinemeta", StringComparison.OrdinalIgnoreCase))
                    ?? await SafeFetchManifestAsync(CinemetaBaseUrl, ct).ConfigureAwait(false);
                if (cinemetaManifest is not null)
                {
                    foreach (var c in cinemetaManifest.Catalogs.Where(c =>
                        c.Type.Equals("series", StringComparison.OrdinalIgnoreCase) && !c.RequiresExtra).Take(2))
                    {
                        allSelected.Add((cinemetaManifest, c, string.Empty));
                    }
                }
            }

            const int initialCatalogBatch = 10;
            var selected = allSelected.Take(initialCatalogBatch).ToList();
            lock (_pendingHomeCatalogsLock)
            {
                _pendingHomeCatalogs.Clear();
                if (allSelected.Count > initialCatalogBatch)
                {
                    _pendingHomeCatalogs.AddRange(allSelected.Skip(initialCatalogBatch));
                }
            }

            using var catalogGate = new SemaphoreSlim(4, 4);
            var orderedSlots = new CatalogRowData?[selected.Count];
            int readyCount = 0;
            int firstPaintSent = 0;

            void PublishRowsToUi(List<CatalogRowData> snapshot, bool isFinal)
            {
                _currentCatalogRows = snapshot;
                if (_waitingFirstLoginWall && Interlocked.CompareExchange(ref _firstLoginWallPreloadStarted, 1, 0) == 0)
                {
                    var wallUrls = CollectLoginWallPosterUrls(snapshot, 36);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (wallUrls.Count > 0)
                            {
                                using var preloadCts = new CancellationTokenSource(TimeSpan.FromSeconds(5.5));
                                await _imageCache.PreloadBatchAsync(wallUrls, 216, preloadCts.Token).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            UiThreadDispatcher.Post(() =>
                            {
                                _waitingFirstLoginWall = false;
                                if (_splashLottieFinished && _splashOverlay.Visibility && !_splashDismissing)
                                {
                                    DismissSplash();
                                }
                            });
                        }
                    });
                }
                UiThreadDispatcher.Post(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    PushHomeDataToUi(manifests.Count);
                    if (_welcomeLogin.Visibility)
                    {
                        var wallUrls = CollectLoginWallPosterUrls(snapshot, 36);
                        if (wallUrls.Count > 0) _welcomeLogin.UpdatePosterWallFromUrls(wallUrls);
                    }
                    if (isFinal)
                    {
                        RefreshAccountView();
                        RefreshAddonsManagerView();
                    }
                    SyncTopNavDownExit();
                    if (_dashboardContainer.Visibility &&
                        _activeScreen is ActiveScreen.Home or ActiveScreen.Series or ActiveScreen.Movies &&
                        !_splashOverlay.Visibility && !_player.IsInPlaybackMode && !_posterOptions.Visibility &&
                        !_actionMenu.IsOpen && !_streamPopup.IsOpen &&
                        !_profilePicker.Visibility && !_welcomeLogin.Visibility && !_nuvioSidebar.IsOpen)
                    {
                        var focus = _homeView.GetResumeFocusView() ?? _homeView.GetPrimaryFocusView() ?? _nuvioTopPill;
                        FocusManager.Instance.SetCurrentFocusView(focus);
                    }
                });
            }

            var rowTasks = selected.Select(async (pair, idx) =>
            {
                await catalogGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using var rowTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    rowTimeout.CancelAfter(TimeSpan.FromSeconds(6));

                    var items = await _addons.FetchCatalogAsync(
                        pair.Manifest.BaseUrl,
                        pair.Catalog.Type,
                        pair.Catalog.Id,
                        searchQuery: null,
                        skip: 0,
                        ct: rowTimeout.Token).ConfigureAwait(false);

                    if (items.Count == 0) return;

                    orderedSlots[idx] = new CatalogRowData
                    {
                        Key = $"{pair.Manifest.Id}:{pair.Catalog.Type}:{pair.Catalog.Id}",
                        CatalogId = pair.Catalog.Id,
                        Title = FormatCatalogTitle(
                            string.IsNullOrWhiteSpace(pair.CustomTitle) ? pair.Catalog.Name : pair.CustomTitle,
                            pair.Catalog.Type),
                        Type = pair.Catalog.Type,
                        AddonBaseUrl = pair.Manifest.BaseUrl,
                        SupportsSkip = pair.Catalog.SupportsSkip,
                        SkipStep = pair.Catalog.SkipStep,
                        NextSkip = items.Count,
                        HasMore = pair.Catalog.SupportsSkip && items.Count >= Math.Min(15, pair.Catalog.SkipStep),
                        Items = items
                    };

                    // First paint rápido: exibe a Home assim que os primeiros 4 trilhos responderem
                    if (Interlocked.Increment(ref readyCount) >= Math.Min(4, selected.Count) &&
                        Interlocked.CompareExchange(ref firstPaintSent, 1, 0) == 0 &&
                        selected.Count > 4)
                    {
                        var partial = orderedSlots.Where(r => r is not null).Cast<CatalogRowData>().ToList();
                        if (partial.Count > 0)
                        {
                            PublishRowsToUi(partial, isFinal: false);
                        }
                    }
                }
                catch
                {
                    // Catálogo lento ou indisponível não trava os demais
                }
                finally
                {
                    catalogGate.Release();
                }
            }).ToList();

            await Task.WhenAll(rowTasks).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var finalRows = orderedSlots.Where(r => r is not null).Cast<CatalogRowData>().ToList();
            var cachedRecs = TryGetCachedHomeRecommendations();
            if (cachedRecs is { Count: > 0 })
            {
                finalRows = MergeRecommendationRows(finalRows, cachedRecs);
            }

            // Cria o token de enriquecimento ANTES de publicar na UI, evitando cancelar RowEnrichmentRequested disparado por HydrateRowsAround(0)
            var prevEnrich = Interlocked.Exchange(ref _homeEnrichCts, new CancellationTokenSource());
            prevEnrich?.Cancel();
            prevEnrich?.Dispose();
            var enrichCt = _homeEnrichCts!.Token;
            _enrichedHomeItems.Clear();

            PublishRowsToUi(finalRows, isFinal: true);

            if (_tmdb.IsConfigured)
            {
                if (cachedRecs is null)
                {
                    _ = InjectHomeRecommendationsAsync(refreshGen, ct);
                }
                if (_store.Current.Settings.EnrichMetadataWithTmdbPtBr)
                {
                    _ = EnrichHomeArtworkAsync(finalRows, enrichCt);
                }
            }
            else
            {
                NuvioDiagnosticsLog.Write("TMDB", "TMDB API Key não configurada neste build — usando capas originais dos addons.");
            }
            _ = EnrichContinueWatchingMetadataAsync();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh.
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() =>
            {
                _homeView.SetLoadingMessage($"Erro ao carregar catálogos: {ex.Message}");
                SetStatusMessage($"Erro catálogo: {ex.Message}");
            });
        }
    }

    private async Task LoadNextHomeCatalogBatchAsync()
    {
        if (Interlocked.CompareExchange(ref _loadingMoreHomeCatalogs, 1, 0) != 0) return;
        try
        {
            int gen = Volatile.Read(ref _homeRefreshGen);
            var ct = _catalogCts?.Token ?? CancellationToken.None;
            string activeFilter = _homeView.ActiveFilter;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (ct.IsCancellationRequested || gen != Volatile.Read(ref _homeRefreshGen)) return;

                List<(AddonManifest Manifest, AddonCatalogDescriptor Catalog, string CustomTitle)> batch;
                lock (_pendingHomeCatalogsLock)
                {
                    if (_pendingHomeCatalogs.Count == 0) return;
                    int take = Math.Min(6, _pendingHomeCatalogs.Count);
                    batch = _pendingHomeCatalogs.GetRange(0, take);
                    _pendingHomeCatalogs.RemoveRange(0, take);
                }

                using var gate = new SemaphoreSlim(4, 4);
                var slots = new CatalogRowData?[batch.Count];
                var tasks = batch.Select(async (pair, idx) =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        using var rowTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        rowTimeout.CancelAfter(TimeSpan.FromSeconds(6));

                        var items = await _addons.FetchCatalogAsync(
                            pair.Manifest.BaseUrl,
                            pair.Catalog.Type,
                            pair.Catalog.Id,
                            searchQuery: null,
                            skip: 0,
                            ct: rowTimeout.Token).ConfigureAwait(false);

                        if (items.Count == 0) return;
                        slots[idx] = new CatalogRowData
                        {
                            Key = $"{pair.Manifest.Id}:{pair.Catalog.Type}:{pair.Catalog.Id}",
                            CatalogId = pair.Catalog.Id,
                            Title = FormatCatalogTitle(
                                string.IsNullOrWhiteSpace(pair.CustomTitle) ? pair.Catalog.Name : pair.CustomTitle,
                                pair.Catalog.Type),
                            Type = pair.Catalog.Type,
                            AddonBaseUrl = pair.Manifest.BaseUrl,
                            SupportsSkip = pair.Catalog.SupportsSkip,
                            SkipStep = pair.Catalog.SkipStep,
                            NextSkip = items.Count,
                            HasMore = pair.Catalog.SupportsSkip && items.Count >= Math.Min(15, pair.Catalog.SkipStep),
                            Items = items
                        };
                    }
                    catch
                    {
                        // Catálogo lento ou indisponível não trava os demais
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks).ConfigureAwait(false);
                if (ct.IsCancellationRequested || gen != Volatile.Read(ref _homeRefreshGen)) return;

                var loaded = slots.Where(r => r is not null).Cast<CatalogRowData>().ToList();
                if (loaded.Count == 0) continue;

                var existingKeys = new HashSet<string>(_currentCatalogRows.Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
                var uniqueLoaded = loaded.Where(r => existingKeys.Add(r.Key)).ToList();
                if (uniqueLoaded.Count == 0) continue;

                _currentCatalogRows = _currentCatalogRows.Concat(uniqueLoaded).ToList();
                NuvioDiagnosticsLog.Write("HOME", $"Lazy-load Home: +{uniqueLoaded.Count} catálogo(s) carregado(s) ao rolar");

                UiThreadDispatcher.Post(() =>
                {
                    if (gen != Volatile.Read(ref _homeRefreshGen)) return;
                    _homeView.AppendCatalogRows(uniqueLoaded);
                });

                bool matchedFilter = activeFilter.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                    uniqueLoaded.Any(r => r.Type.Equals(activeFilter, StringComparison.OrdinalIgnoreCase));
                if (matchedFilter) return;
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh.
        }
        catch
        {
            // Non-blocking background pagination.
        }
        finally
        {
            Interlocked.Exchange(ref _loadingMoreHomeCatalogs, 0);
        }
    }

    private static string NormalizeRecTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        return new string(title.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    private static string NormalizeRootContentId(string? rawId)
    {
        var raw = rawId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        int firstColon = raw.IndexOf(':');
        if (firstColon > 0 && raw.IndexOf(':', firstColon + 1) > firstColon)
        {
            return raw[..firstColon];
        }
        int sIdx = raw.LastIndexOf("_s", StringComparison.OrdinalIgnoreCase);
        if (sIdx > 0 && raw.IndexOf('e', sIdx + 2) > sIdx + 2)
        {
            return raw[..sIdx];
        }
        return raw;
    }

    private List<CatalogRowData>? TryGetCachedHomeRecommendations()
    {
        var cached = _homeRecommendationsCache;
        if (cached is null) return null;
        if ((DateTimeOffset.UtcNow - cached.Value.CachedAt).TotalMinutes >= 30) return null;
        var (_, _, _, cacheKey) = CollectRecommendationSeeds();
        return string.Equals(cached.Value.CacheKey, cacheKey, StringComparison.Ordinal) ? cached.Value.Rows : null;
    }

    private async Task<List<CatalogRowData>> BuildHomeRecommendationRowsAsync(CancellationToken ct)
    {
        if (!_tmdb.IsConfigured) return new List<CatalogRowData>();

        var (seeds, excludedIds, excludedTitles, cacheKey) = CollectRecommendationSeeds();
        if (seeds.Count == 0) return new List<CatalogRowData>();

        var cached = _homeRecommendationsCache;
        if (cached is not null &&
            string.Equals(cached.Value.CacheKey, cacheKey, StringComparison.Ordinal) &&
            (DateTimeOffset.UtcNow - cached.Value.CachedAt).TotalMinutes < 30)
        {
            return cached.Value.Rows;
        }

        using var gate = new SemaphoreSlim(4, 4);
        var seedResults = new List<CatalogItem>?[seeds.Count];
        var tasks = seeds.Select(async (seed, idx) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                tCts.CancelAfter(TimeSpan.FromSeconds(5));
                var recs = await _tmdb.GetRecommendationsAsync(seed.Type, seed.ContentId, seed.ImdbId, "pt-BR", tCts.Token).ConfigureAwait(false);
                seedResults[idx] = recs;
            }
            catch
            {
                seedResults[idx] = null;
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        bool IsValidCandidate(CatalogItem it)
        {
            if (string.IsNullOrWhiteSpace(it.Poster) || string.IsNullOrWhiteSpace(it.Name)) return false;
            if (excludedIds.Contains(NormalizeRootContentId(it.Id))) return false;
            var nt = NormalizeRecTitle(it.Name);
            if (!string.IsNullOrEmpty(nt) && excludedTitles.Contains(nt)) return false;
            return true;
        }

        // 1. Fileira agregada "Para você" (prioriza títulos recomendados por 2+ itens assistidos)
        var scored = new Dictionary<string, (CatalogItem Item, int Hits, int BestRank, double Rating)>(StringComparer.OrdinalIgnoreCase);
        for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
        {
            var list = seedResults[sIdx];
            if (list is null || list.Count == 0) continue;
            for (int rIdx = 0; rIdx < list.Count; rIdx++)
            {
                var it = list[rIdx];
                if (!IsValidCandidate(it)) continue;
                var key = $"{it.Type}:{it.Id}";
                double rating = double.TryParse(it.ImdbRating, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0.0;
                if (scored.TryGetValue(key, out var cur))
                {
                    scored[key] = (cur.Item, cur.Hits + 1, Math.Min(cur.BestRank, rIdx), Math.Max(cur.Rating, rating));
                }
                else
                {
                    scored[key] = (it, 1, rIdx, rating);
                }
            }
        }

        var rows = new List<CatalogRowData>();
        var forYouItems = scored.Values
            .OrderByDescending(v => (v.Hits * 100.0) + (v.Rating * 4.0) - (v.BestRank * 0.5))
            .Select(v => v.Item)
            .Take(20)
            .ToList();

        if (forYouItems.Count >= 4)
        {
            rows.Add(new CatalogRowData
            {
                Key = "nuvio:rec:for_you",
                CatalogId = "nuvio_for_you",
                Title = "Para você",
                Type = "all",
                AddonBaseUrl = "tmdb",
                SupportsSkip = false,
                HasMore = false,
                Items = forYouItems
            });
        }

        // 2. Até 2 fileiras "Porque você assistiu [Título]" (preferindo 1 filme + 1 série se disponíveis)
        var eligibleSeeds = new List<(RecommendationSeed Seed, List<CatalogItem> Items)>();
        for (int sIdx = 0; sIdx < seeds.Count; sIdx++)
        {
            var list = seedResults[sIdx];
            if (list is null || list.Count == 0) continue;
            var filtered = list.Where(IsValidCandidate).Take(16).ToList();
            if (filtered.Count >= 4)
            {
                eligibleSeeds.Add((seeds[sIdx], filtered));
            }
        }

        var pickedSeeds = new List<(RecommendationSeed Seed, List<CatalogItem> Items)>();
        if (eligibleSeeds.Count > 0)
        {
            pickedSeeds.Add(eligibleSeeds[0]);
            var otherType = eligibleSeeds.Skip(1).FirstOrDefault(e => !e.Seed.Type.Equals(eligibleSeeds[0].Seed.Type, StringComparison.OrdinalIgnoreCase));
            if (otherType.Seed is not null)
            {
                pickedSeeds.Add(otherType);
            }
            else if (eligibleSeeds.Count > 1)
            {
                pickedSeeds.Add(eligibleSeeds[1]);
            }
        }

        foreach (var (seed, items) in pickedSeeds)
        {
            rows.Add(new CatalogRowData
            {
                Key = $"nuvio:rec:because:{seed.Type}:{seed.ContentId}",
                CatalogId = $"nuvio_because_{seed.ContentId}",
                Title = $"Porque você assistiu {seed.Name}",
                Type = seed.Type,
                AddonBaseUrl = "tmdb",
                SupportsSkip = false,
                HasMore = false,
                Items = items
            });
        }

        _homeRecommendationsCache = (cacheKey, DateTimeOffset.UtcNow, rows);
        NuvioDiagnosticsLog.Write("HOME", $"Recomendações nativas geradas: {rows.Count} fileira(s) a partir de {seeds.Count} título(s) do histórico");
        return rows;
    }

    private static List<CatalogRowData> MergeRecommendationRows(List<CatalogRowData> baseRows, List<CatalogRowData> recRows)
    {
        var result = baseRows
            .Where(r => !r.Key.StartsWith("nuvio:rec:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (recRows.Count == 0) return result;
        int insertAt = Math.Min(1, result.Count);
        result.InsertRange(insertAt, recRows);
        return result;
    }

    private async Task InjectHomeRecommendationsAsync(int refreshGen, CancellationToken ct)
    {
        try
        {
            var recRows = await BuildHomeRecommendationRowsAsync(ct).ConfigureAwait(false);
            if (recRows.Count == 0 || ct.IsCancellationRequested || refreshGen != Volatile.Read(ref _homeRefreshGen)) return;

            UiThreadDispatcher.Post(() =>
            {
                if (ct.IsCancellationRequested || refreshGen != Volatile.Read(ref _homeRefreshGen)) return;
                _currentCatalogRows = MergeRecommendationRows(_currentCatalogRows, recRows);
                PushHomeDataToUi(_loadedManifests.Count);
            });

            if (_tmdb.IsConfigured && _store.Current.Settings.EnrichMetadataWithTmdbPtBr)
            {
                var enrichCt = _homeEnrichCts?.Token ?? ct;
                var recTargets = recRows
                    .SelectMany(r => r.Items.Take(10))
                    .Where(it => !string.IsNullOrWhiteSpace(it.Id) && !it.HasCompleteHomeArt)
                    .GroupBy(it => it.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();
                if (recTargets.Count > 0)
                {
                    await EnrichItemsBatchAsync(recTargets, preloadHeroArt: false, enrichCt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh.
        }
        catch
        {
            // Non-blocking background recommendations.
        }
    }

    private async Task LoadMoreForRowAsync(CatalogRowData row)
    {
        if (!row.SupportsSkip || !row.HasMore) return;
        try
        {
            var more = await _addons.FetchCatalogAsync(
                row.AddonBaseUrl,
                row.Type,
                row.CatalogId,
                searchQuery: null,
                skip: row.NextSkip).ConfigureAwait(false);

            if (more.Count == 0) return;

            var existingIds = new HashSet<string>(row.Items.Select(i => i.Id), StringComparer.OrdinalIgnoreCase);
            var distinctNew = more.Where(i => existingIds.Add(i.Id)).ToList();
            if (distinctNew.Count == 0) return;

            var updated = row with
            {
                Items = row.Items.Concat(distinctNew).ToList(),
                NextSkip = row.NextSkip + more.Count,
                HasMore = distinctNew.Count >= Math.Min(10, row.SkipStep)
            };

            int idx = _currentCatalogRows.FindIndex(r => string.Equals(r.Key, row.Key, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _currentCatalogRows[idx] = updated;

            UiThreadDispatcher.Post(() =>
            {
                if (_activeScreen == ActiveScreen.SeeAll)
                {
                    _seeAllView.RefreshCatalog(updated);
                    _ = EnrichSeeAllItemsAsync(distinctNew);
                }
            });
        }
        catch
        {
            // Ignore pagination fetch errors.
        }
    }

    private async Task LoadDiscoverAsync(string type, int? genreId, int? year, string sortBy, int page)
    {
        var prev = Interlocked.Exchange(ref _discoverCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var ct = _discoverCts!.Token;

        if (!_tmdb.IsConfigured)
        {
            UiThreadDispatcher.Post(() =>
                _discoverView.SetLoading("TMDB API Key não configurada em local.tizen.props para Descobrir."));
            return;
        }

        UiThreadDispatcher.Post(() =>
            _discoverView.SetLoading($"Carregando Descobrir ({(type == "series" ? "Séries" : "Filmes")} • pág. {page})..."));

        try
        {
            var items = await _tmdb.DiscoverAsync(type, genreId, year, sortBy, page, "pt-BR", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            UiThreadDispatcher.Post(() =>
            {
                _discoverView.BindResults(items, page, append: page > 1);
                SyncTopNavDownExit();
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded.
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() => _discoverView.SetLoading($"Erro em Descobrir: {ex.Message}"));
        }
    }

    private async Task LoadTmdbCollectionAsync(int collectionId, string collectionName)
    {
        var prev = Interlocked.Exchange(ref _collectionCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var ct = _collectionCts!.Token;

        if (!_tmdb.IsConfigured)
        {
            return;
        }

        try
        {
            var info = await _tmdb.GetCollectionAsync(collectionId, "pt-BR", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (info is not null)
            {
                _collectionsInitialLoaded = true;
                UiThreadDispatcher.Post(() =>
                {
                    _collectionsView.BindTmdbCollection(info);
                    SyncTopNavDownExit();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded.
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() => SetStatusMessage($"Erro coleção {collectionName}: {ex.Message}"));
        }
    }

    private async Task PreloadTmdbCollectionsAsync()
    {
        if (!_tmdb.IsConfigured || _collectionsInitialLoaded) return;
        _collectionsInitialLoaded = true;

        using var gate = new SemaphoreSlim(4, 4);
        var tasks = TmdbMetadataClient.CuratedCollectionPresets.Select(async preset =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var info = await _tmdb.GetCollectionAsync(preset.Id, "pt-BR", CancellationToken.None).ConfigureAwait(false);
                if (info is not null)
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        _collectionsView.EnrichTmdbCollection(info);
                        SyncTopNavDownExit();
                    });
                }
            }
            catch { /* ignore individual collection timeout */ }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task OpenCollectionByIdAsync(int collectionId, string collectionName)
    {
        ShowSection(ActiveScreen.Collections, moveFocusToContent: true);
        await LoadTmdbCollectionAsync(collectionId, collectionName).ConfigureAwait(false);
    }

    private static async Task<T> RunWithTimeoutAsync<T>(
        Func<CancellationToken, Task<T>> factory,
        int timeoutMs,
        T fallback,
        CancellationToken outerCt)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        linked.CancelAfter(timeoutMs);
        try
        {
            return await factory(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            return fallback;
        }
        catch when (!outerCt.IsCancellationRequested)
        {
            return fallback;
        }
    }

    private async Task ExecuteSearchAsync(string query)
    {
        var normalizedQuery = query.Trim();
        if (string.IsNullOrWhiteSpace(normalizedQuery)) return;

        var prev = Interlocked.Exchange(ref _searchCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var ct = _searchCts!.Token;

        // Instant in-memory cache hit for repeated or backspaced queries
        lock (_searchCache)
        {
            if (_searchCache.TryGetValue(normalizedQuery, out var cached))
            {
                var cachedMovies = cached.Movies.ToList();
                var cachedSeries = cached.Series.ToList();
                UiThreadDispatcher.Post(() =>
                {
                    _searchView.BindResults(query, cachedMovies, cachedSeries);
                    SyncTopNavDownExit();
                });
                return;
            }
        }

        UiThreadDispatcher.Post(() => _searchView.SetSearching(query));

        try
        {
            var movies = new List<CatalogItem>();
            var series = new List<CatalogItem>();
            var seenMovieKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenSeriesKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool AddMergedItems(IEnumerable<CatalogItem> source)
            {
                bool addedAny = false;
                foreach (var item in source)
                {
                    if (item.Type.Equals("series", StringComparison.OrdinalIgnoreCase))
                    {
                        var normKey = item.Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                            ? item.Id
                            : $"series:{item.Name.ToLowerInvariant()}:{item.ReleaseInfo}";
                        if (seenSeriesKeys.Add(normKey) && seenSeriesKeys.Add(item.Id))
                        {
                            series.Add(item);
                            addedAny = true;
                        }
                    }
                    else
                    {
                        var normKey = item.Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
                            ? item.Id
                            : $"movie:{item.Name.ToLowerInvariant()}:{item.ReleaseInfo}";
                        if (seenMovieKeys.Add(normKey) && seenMovieKeys.Add(item.Id))
                        {
                            movies.Add(item);
                            addedAny = true;
                        }
                    }
                }
                return addedAny;
            }

            // Stage 1: Fire fast primary sources (TMDB + Cinemeta) immediately without waiting for addon manifests
            var tmdbTask = _store.Current.Settings.EnrichMetadataWithTmdbPtBr && _tmdb.IsConfigured
                ? RunWithTimeoutAsync(t => _tmdb.SearchMultiAsync(normalizedQuery, "pt-BR", t), 3000, new List<CatalogItem>(), ct)
                : Task.FromResult(new List<CatalogItem>());
            var cinemetaMovieTask = RunWithTimeoutAsync(
                t => _addons.FetchCatalogAsync(CinemetaBaseUrl, "movie", "top", normalizedQuery, 0, t),
                3000, new List<CatalogItem>(), ct);
            var cinemetaSeriesTask = RunWithTimeoutAsync(
                t => _addons.FetchCatalogAsync(CinemetaBaseUrl, "series", "top", normalizedQuery, 0, t),
                3000, new List<CatalogItem>(), ct);

            // Load addon manifests in parallel for Stage 2
            var manifestsTask = RunWithTimeoutAsync(
                t => EnsureManifestsLoadedAsync(t),
                2500, new List<AddonManifest>(), ct);

            await Task.WhenAll(tmdbTask, cinemetaMovieTask, cinemetaSeriesTask).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            AddMergedItems(cinemetaMovieTask.Result);
            AddMergedItems(cinemetaSeriesTask.Result);
            AddMergedItems(tmdbTask.Result);

            bool paintedStage1 = movies.Count > 0 || series.Count > 0;
            if (paintedStage1)
            {
                var snapMovies = movies.ToList();
                var snapSeries = series.ToList();
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _searchView.BindResults(query, snapMovies, snapSeries);
                        SyncTopNavDownExit();
                    }
                });
            }

            // Stage 2: Merge any extra searchable custom addons (with strict per-addon timeout)
            var manifests = await manifestsTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var cinemetaCanon = StremioAddonClient.CanonicalizeAddonUrl(CinemetaBaseUrl);
            var extraTargets = new List<(string BaseUrl, string Type, string Id)>();
            var targetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var m in manifests)
            {
                var canon = StremioAddonClient.CanonicalizeAddonUrl(m.BaseUrl);
                if (string.Equals(canon, cinemetaCanon, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var c in m.Catalogs.Where(c => c.HasSearch))
                {
                    var k = $"{canon}|{c.Type.ToLowerInvariant()}|{c.Id}";
                    if (targetKeys.Add(k))
                    {
                        extraTargets.Add((m.BaseUrl, c.Type, c.Id));
                        if (extraTargets.Count >= 4) break;
                    }
                }
                if (extraTargets.Count >= 4) break;
            }

            bool addedStage2 = false;
            if (extraTargets.Count > 0)
            {
                var extraTasks = extraTargets.Select(sc => RunWithTimeoutAsync(
                    t => _addons.FetchCatalogAsync(sc.BaseUrl, sc.Type, sc.Id, normalizedQuery, 0, t),
                    3200, new List<CatalogItem>(), ct)).ToList();

                await Task.WhenAll(extraTasks).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                foreach (var t in extraTasks)
                {
                    if (AddMergedItems(t.Result)) addedStage2 = true;
                }
            }

            lock (_searchCache)
            {
                if (_searchCache.Count >= 40) _searchCache.Clear();
                _searchCache[normalizedQuery] = (movies.ToList(), series.ToList());
            }

            if (!paintedStage1 || addedStage2)
            {
                var finalMovies = movies.ToList();
                var finalSeries = series.ToList();
                UiThreadDispatcher.Post(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _searchView.BindResults(query, finalMovies, finalSeries);
                        SyncTopNavDownExit();
                    }
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search.
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() => SetStatusMessage($"Erro na busca: {ex.Message}"));
        }
    }

    private async Task EnrichHomeArtworkAsync(List<CatalogRowData> rows, CancellationToken ct)
    {
        try
        {
            // Prioriza os 8 itens reais do destaque (HeroSpotlights) garantindo arte limpa (sem texto/logo embutido)
            // e sem pular esses mesmos itens nas fileiras de baixo caso precisem de pôster limpo!
            var heroNeedEnrich = new List<CatalogItem>();
            var rowNeedEnrich = new List<CatalogItem>();
            var queued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var heroIt in _homeView.HeroSpotlights.ToList())
            {
                if (string.IsNullOrWhiteSpace(heroIt.Id)) continue;
                if (heroIt.HasHeroArt && heroIt.HasCleanTextlessBackground)
                {
                    _imageCache.Preload(heroIt.Background, isBackdrop: true, maxWidthHint: 1280);
                    _imageCache.Preload(heroIt.Logo, isBackdrop: true, maxWidthHint: 500);
                }
                else if (queued.Add(heroIt.Id))
                {
                    heroNeedEnrich.Add(heroIt);
                }
            }

            foreach (var row in rows.Take(4))
            {
                foreach (var it in row.Items.Take(10))
                {
                    if (string.IsNullOrWhiteSpace(it.Id)) continue;
                    if (!it.HasCompleteHomeArt && queued.Add(it.Id))
                    {
                        rowNeedEnrich.Add(it);
                    }
                }
            }

            if (heroNeedEnrich.Count > 0)
            {
                await EnrichItemsBatchAsync(heroNeedEnrich, preloadHeroArt: true, ct).ConfigureAwait(false);
            }
            if (rowNeedEnrich.Count > 0)
            {
                await EnrichItemsBatchAsync(rowNeedEnrich, preloadHeroArt: false, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh.
        }
        catch
        {
            // Non-blocking background enhancement.
        }
    }

    private async Task EnrichCatalogRowOnDemandAsync(CatalogRowData row)
    {
        var ct = _homeEnrichCts?.Token ?? CancellationToken.None;
        if (ct.IsCancellationRequested || row.Items.Count == 0) return;

        try
        {
            // Mantém ordem exata da esquerda para a direita (primeiro card até o último)
            var targets = row.Items
                .Take(10)
                .Where(it => !string.IsNullOrWhiteSpace(it.Id) && !it.HasCompleteHomeArt)
                .ToList();

            if (targets.Count == 0) return;
            await EnrichItemsBatchAsync(targets, preloadHeroArt: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer refresh.
        }
        catch
        {
            // Non-blocking on-demand enrichment.
        }
    }

    private async Task EnrichSeeAllItemsAsync(IReadOnlyList<CatalogItem> items)
    {
        var ct = _homeEnrichCts?.Token ?? CancellationToken.None;
        if (ct.IsCancellationRequested || items.Count == 0) return;

        try
        {
            var targets = items
                .Where(it => !string.IsNullOrWhiteSpace(it.Id) && !it.HasCompleteHomeArt)
                .OrderByDescending(it => it.IsLandscapePoster)
                .ToList();
            if (targets.Count == 0) return;

            // Enriquece em lotes de 18 (3 linhas do grid 6-col) para as capas visíveis aparecerem rápido
            for (int start = 0; start < targets.Count; start += 18)
            {
                if (ct.IsCancellationRequested || _activeScreen != ActiveScreen.SeeAll) break;
                var chunk = targets.Skip(start).Take(18).ToList();
                await EnrichItemsBatchAsync(chunk, preloadHeroArt: false, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer navigation.
        }
        catch
        {
            // Non-blocking enrichment.
        }
    }

    private async Task EnrichItemsBatchAsync(List<CatalogItem> batch, bool preloadHeroArt, CancellationToken ct)
    {
        if (batch.Count == 0) return;
        var enrichedMap = new System.Collections.Concurrent.ConcurrentDictionary<string, CatalogItem>(StringComparer.OrdinalIgnoreCase);
        var tasks = batch.Select(async item =>
        {
            if (_enrichedHomeItems.TryGetValue(item.Id, out var cachedItem))
            {
                enrichedMap[item.Id] = cachedItem;
                return;
            }

            await _rowEnrichGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var enriched = await _tmdb.EnrichCatalogArtworkAsync(item, "pt-BR", wantCleanPoster: true, ct).ConfigureAwait(false);
                // Nunca envenena o cache com retorno não enriquecido de erro transitório/429
                if (!ReferenceEquals(enriched, item) || enriched.HasCleanTextlessPoster || enriched.HasCleanTextlessBackground)
                {
                    _enrichedHomeItems[item.Id] = enriched;
                }
                enrichedMap[item.Id] = enriched;

                // Pré-carrega apenas imagens do Hero; fileiras abaixo baixam sob demanda ao ficarem visíveis
                if (preloadHeroArt)
                {
                    if (!string.IsNullOrWhiteSpace(enriched.Background))
                    {
                        _imageCache.Preload(enriched.Background, isBackdrop: true, maxWidthHint: 1280);
                    }
                    if (!string.IsNullOrWhiteSpace(enriched.Logo))
                    {
                        _imageCache.Preload(enriched.Logo, isBackdrop: true, maxWidthHint: 500);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Fallback seguro: garante que cards que aguardavam pôster vertical nunca fiquem sem imagem.
                enrichedMap[item.Id] = item;
            }
            finally
            {
                _rowEnrichGate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (enrichedMap.Count == 0) return;

        // Preserva rigorosamente a ordem da esquerda para a direita (primeiro card até o último) ao disparar downloads
        var orderedEnriched = new Dictionary<string, CatalogItem>(enrichedMap.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in batch)
        {
            if (enrichedMap.TryGetValue(item.Id, out var upd))
            {
                orderedEnriched[item.Id] = upd;
            }
        }
        foreach (var kv in enrichedMap)
        {
            orderedEnriched.TryAdd(kv.Key, kv.Value);
        }

        // Update backing rows so switching filters keeps the clean TMDB artwork
        for (int r = 0; r < _currentCatalogRows.Count; r++)
        {
            var row = _currentCatalogRows[r];
            bool changed = false;
            var updatedItems = new List<CatalogItem>(row.Items.Count);
            foreach (var it in row.Items)
            {
                if (orderedEnriched.TryGetValue(it.Id, out var upd))
                {
                    updatedItems.Add(upd);
                    changed = true;
                }
                else
                {
                    updatedItems.Add(it);
                }
            }
            if (changed) _currentCatalogRows[r] = row with { Items = updatedItems };
        }

        UiThreadDispatcher.Post(() =>
        {
            _homeView.ApplyEnrichedItemsInPlace(orderedEnriched);
            if (_activeScreen == ActiveScreen.SeeAll)
            {
                _seeAllView.ApplyEnrichedItemsInPlace(orderedEnriched);
            }
        });
    }

    private static readonly HttpClient KitsuFallbackHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private static string? FirstNonEmptyString(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }

    private static bool IsRawContentId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var s = value.Trim();
        if (s.StartsWith("kitsu:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("mal:", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("anilist:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (s.Length >= 5 &&
            (s[0] == 't' || s[0] == 'T') &&
            (s[1] == 't' || s[1] == 'T') &&
            char.IsDigit(s[2]))
        {
            int end = s.IndexOf(':');
            var core = end > 0 ? s[2..end] : s[2..];
            return core.Length >= 3 && core.All(char.IsDigit);
        }
        return false;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _verifiedNextUpKeys = new(StringComparer.OrdinalIgnoreCase);

    private static bool NeedsContinueWatchingEnrichment(WatchProgressEntry w)
    {
        if (IsRawContentId(w.Name)) return true;
        if (string.IsNullOrWhiteSpace(w.Backdrop) && string.IsNullOrWhiteSpace(w.Poster)) return true;
        if (string.IsNullOrWhiteSpace(w.Backdrop) && w.ContentId.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private bool NeedsContinueWatchingNextUpVerification(WatchProgressEntry seed)
    {
        if (seed.Season is not > 0 || seed.Episode is not > 0) return false;
        var checkKey = $"{seed.NormalizedSeriesKey}:{seed.Season}:{seed.Episode}";
        if (_verifiedNextUpKeys.ContainsKey(checkKey)) return false;
        // Sempre valida 1x por sessão (e imediatamente se ainda não tem verificação persistida para este seed)
        return true;
    }

    private static string NormalizeLookupContentId(string rawId)
    {
        return WatchProgressEntry.NormalizeContentKey(rawId);
    }

    private static async Task<MetaDetail?> FetchKitsuFallbackMetaAsync(string kitsuContentId, string contentType, int seedEpisode = 0)
    {
        try
        {
            var parts = kitsuContentId.Split(':');
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1])) return null;
            var kitsuNum = parts[1].Trim();
            using var resp = await KitsuFallbackHttp.GetAsync(
                $"https://kitsu.io/api/edge/anime/{Uri.EscapeDataString(kitsuNum)}").ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var attrs = System.Text.Json.Nodes.JsonNode.Parse(json)?["data"]?["attributes"]?.AsObject();
            if (attrs is null) return null;

            var title = FirstNonEmptyString(
                attrs["canonicalTitle"]?.GetValue<string>(),
                attrs["titles"]?["en"]?.GetValue<string>(),
                attrs["titles"]?["en_jp"]?.GetValue<string>());
            if (string.IsNullOrWhiteSpace(title)) return null;

            var poster = FirstNonEmptyString(
                attrs["posterImage"]?["large"]?.GetValue<string>(),
                attrs["posterImage"]?["medium"]?.GetValue<string>(),
                attrs["posterImage"]?["original"]?.GetValue<string>());
            var cover = FirstNonEmptyString(
                attrs["coverImage"]?["large"]?.GetValue<string>(),
                attrs["coverImage"]?["original"]?.GetValue<string>(),
                poster);

            var videos = new List<EpisodeItem>();
            var status = attrs["status"]?.GetValue<string>() ?? string.Empty;
            int epCount = attrs["episodeCount"]?.GetValue<int?>() ?? 0;
            if (epCount > 0 && string.Equals(status, "finished", StringComparison.OrdinalIgnoreCase))
            {
                for (int ep = 1; ep <= epCount; ep++)
                {
                    videos.Add(new EpisodeItem
                    {
                        Id = $"{kitsuContentId}:{ep}",
                        Season = 1,
                        Episode = ep,
                        Title = $"Episódio {ep}",
                        Available = true
                    });
                }
            }
            else
            {
                // Anime em andamento ou sem episodeCount fixo: consulta episódios reais com `airdate` no Kitsu
                try
                {
                    int offset = Math.Max(0, seedEpisode - 5);
                    using var epResp = await KitsuFallbackHttp.GetAsync(
                        $"https://kitsu.io/api/edge/anime/{Uri.EscapeDataString(kitsuNum)}/episodes?page[limit]=20&page[offset]={offset}&sort=number").ConfigureAwait(false);
                    if (epResp.IsSuccessStatusCode)
                    {
                        var epJson = await epResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (System.Text.Json.Nodes.JsonNode.Parse(epJson)?["data"] is System.Text.Json.Nodes.JsonArray epArr)
                        {
                            foreach (var node in epArr.OfType<System.Text.Json.Nodes.JsonObject>())
                            {
                                var ea = node["attributes"]?.AsObject();
                                if (ea is null) continue;
                                int num = ea["number"]?.GetValue<int?>() ?? ea["relativeNumber"]?.GetValue<int?>() ?? 0;
                                if (num <= 0) continue;
                                var epTitle = FirstNonEmptyString(
                                    ea["canonicalTitle"]?.GetValue<string>(),
                                    ea["titles"]?["en_us"]?.GetValue<string>(),
                                    ea["titles"]?["en_jp"]?.GetValue<string>()) ?? $"Episódio {num}";
                                var airDate = ea["airdate"]?.GetValue<string?>();
                                videos.Add(new EpisodeItem
                                {
                                    Id = $"{kitsuContentId}:{num}",
                                    Season = 1,
                                    Episode = num,
                                    Title = epTitle,
                                    Released = airDate
                                });
                            }
                        }
                    }
                }
                catch
                {
                    // Best-effort Kitsu episodes lookup.
                }
            }

            return new MetaDetail
            {
                Id = kitsuContentId,
                Type = string.IsNullOrWhiteSpace(contentType) ? "series" : contentType,
                Name = title!,
                Poster = poster,
                Background = cover,
                Videos = videos
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task EnrichContinueWatchingMetadataAsync()
    {
        var stateSnapshot = _store.Current;
        var cwCards = WatchProgressEntry.DeduplicateForContinueWatching(
            stateSnapshot.WatchProgress,
            maxCount: 24,
            watchedItems: stateSnapshot.WatchedItems);
        var completedSeeds = WatchProgressEntry.ExtractCompletedSeriesSeeds(
            stateSnapshot.WatchProgress,
            stateSnapshot.WatchedItems,
            maxCount: 32);

        var workBySeries = new Dictionary<string, (WatchProgressEntry Entry, bool NeedsNextUpCheck)>(StringComparer.OrdinalIgnoreCase);
        foreach (var seed in completedSeeds)
        {
            bool needsCheck = NeedsContinueWatchingNextUpVerification(seed);
            bool needsArt = NeedsContinueWatchingEnrichment(seed);
            if (needsCheck || needsArt)
            {
                workBySeries[seed.NormalizedSeriesKey] = (seed, needsCheck);
            }
        }
        foreach (var card in cwCards)
        {
            if (NeedsContinueWatchingEnrichment(card) && !workBySeries.ContainsKey(card.NormalizedSeriesKey))
            {
                workBySeries[card.NormalizedSeriesKey] = (card, false);
            }
        }

        var items = workBySeries.Values.Take(32).ToList();
        if (items.Count == 0) return;

        List<AddonManifest> manifests;
        try
        {
            manifests = await EnsureManifestsLoadedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            manifests = _loadedManifests;
        }

        var cinemetaCanon = StremioAddonClient.CanonicalizeAddonUrl(CinemetaBaseUrl);
        using var gate = new SemaphoreSlim(4, 4);
        var enrichedByKey = new System.Collections.Concurrent.ConcurrentDictionary<string, MetaDetail>(StringComparer.OrdinalIgnoreCase);

        var tasks = items.Select(async work =>
        {
            var entry = work.Entry;
            var needVideos = work.NeedsNextUpCheck;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var lookupId = NormalizeLookupContentId(entry.ContentId);
                if (string.IsNullOrWhiteSpace(lookupId)) return;

                var primaryType = string.IsNullOrWhiteSpace(entry.ContentType) ? "series" : entry.ContentType;
                var altType = primaryType.Equals("series", StringComparison.OrdinalIgnoreCase) ? "movie" : "series";
                bool isImdb = lookupId.StartsWith("tt", StringComparison.OrdinalIgnoreCase);
                bool isKitsu = lookupId.StartsWith("kitsu:", StringComparison.OrdinalIgnoreCase);
                bool isTmdb = lookupId.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase);

                MetaDetail? meta = null;

                bool IsMetaComplete(MetaDetail? m) =>
                    m is not null && !IsRawContentId(m.Name) && (!needVideos || m.Videos.Count > 0);

                // 1. For non-IMDb IDs (e.g., kitsu:42143, tmdb:12345), try installed meta addons first
                if (!isImdb)
                {
                    var customMetaUrls = manifests
                        .Where(m => !string.Equals(StremioAddonClient.CanonicalizeAddonUrl(m.BaseUrl), cinemetaCanon, StringComparison.OrdinalIgnoreCase)
                                    && (m.SupportsMeta(primaryType) || m.SupportsMeta("anime") || m.SupportsMeta("series")))
                        .Select(m => m.BaseUrl)
                        .Distinct(StringComparer.OrdinalIgnoreCase);

                    foreach (var mUrl in customMetaUrls)
                    {
                        try
                        {
                            var cand = await _addons.FetchMetaAsync(mUrl, primaryType, lookupId).ConfigureAwait(false);
                            if (cand is null && isKitsu && !primaryType.Equals("anime", StringComparison.OrdinalIgnoreCase))
                            {
                                cand = await _addons.FetchMetaAsync(mUrl, "anime", lookupId).ConfigureAwait(false);
                            }
                            if (cand is not null)
                            {
                                if (meta is null || (meta.Videos.Count == 0 && cand.Videos.Count > 0))
                                {
                                    meta = cand;
                                }
                            }
                            if (IsMetaComplete(meta)) break;
                        }
                        catch
                        {
                            // Try next addon.
                        }
                    }

                    if ((meta is null || IsRawContentId(meta.Name) || (needVideos && meta.Videos.Count == 0)) && isKitsu)
                    {
                        var kitsuMeta = await FetchKitsuFallbackMetaAsync(lookupId, primaryType, entry.Episode ?? 0).ConfigureAwait(false);
                        if (kitsuMeta is not null)
                        {
                            meta = meta is null
                                ? kitsuMeta
                                : meta with
                                {
                                    Name = !IsRawContentId(meta.Name) ? meta.Name : kitsuMeta.Name,
                                    Poster = FirstNonEmptyString(meta.Poster, kitsuMeta.Poster),
                                    Background = FirstNonEmptyString(meta.Background, kitsuMeta.Background),
                                    Videos = meta.Videos.Count > 0 ? meta.Videos : kitsuMeta.Videos
                                };
                        }
                    }
                }
                else
                {
                    // 2. For IMDb IDs (tt...), try Cinemeta (with series/movie fallback), then installed meta addons if Videos missing
                    try
                    {
                        meta = await _addons.FetchMetaAsync(CinemetaBaseUrl, primaryType, lookupId).ConfigureAwait(false);
                    }
                    catch { }

                    if (meta is null || IsRawContentId(meta.Name) || (needVideos && meta.Videos.Count == 0))
                    {
                        try
                        {
                            var altMeta = await _addons.FetchMetaAsync(CinemetaBaseUrl, altType, lookupId).ConfigureAwait(false);
                            if (altMeta is not null && (meta is null || (meta.Videos.Count == 0 && altMeta.Videos.Count > 0)))
                            {
                                meta = altMeta;
                            }
                        }
                        catch { }
                    }

                    if (needVideos && (meta is null || meta.Videos.Count == 0))
                    {
                        var customMetaUrls = manifests
                            .Where(m => !string.Equals(StremioAddonClient.CanonicalizeAddonUrl(m.BaseUrl), cinemetaCanon, StringComparison.OrdinalIgnoreCase)
                                        && (m.SupportsMeta(primaryType) || m.SupportsMeta("series")))
                            .Select(m => m.BaseUrl)
                            .Distinct(StringComparer.OrdinalIgnoreCase);

                        foreach (var mUrl in customMetaUrls)
                        {
                            try
                            {
                                var cand = await _addons.FetchMetaAsync(mUrl, "series", lookupId).ConfigureAwait(false);
                                if (cand is not null && cand.Videos.Count > 0)
                                {
                                    meta = meta is null ? cand : meta with { Videos = cand.Videos };
                                    break;
                                }
                            }
                            catch { }
                        }
                    }
                }

                // 3. Even if Cinemeta returned null (common for newer IMDb IDs or tmdb: IDs),
                // create a stub so TMDB resolves title, backdrop, poster, logo AND episodes!
                if (meta is null && (isImdb || isTmdb))
                {
                    meta = new MetaDetail
                    {
                        Id = lookupId,
                        ImdbId = isImdb ? lookupId : null,
                        Type = primaryType,
                        Name = entry.Name,
                        Poster = entry.Poster,
                        Background = entry.Backdrop,
                        Logo = entry.Logo
                    };
                }

                if (meta is not null && _tmdb.IsConfigured &&
                    (_store.Current.Settings.EnrichMetadataWithTmdbPtBr || IsRawContentId(meta.Name) || string.IsNullOrWhiteSpace(meta.Background)))
                {
                    meta = await _tmdb.EnrichMetaAsync(meta, "pt-BR").ConfigureAwait(false);
                }

                // 4. Fallback TMDB para episódios reais quando Cinemeta/addon não retornou `Videos`
                if (needVideos && meta is not null && meta.Videos.Count == 0 && _tmdb.IsConfigured && (isImdb || isTmdb || !string.IsNullOrWhiteSpace(meta.ImdbId)))
                {
                    meta = await _tmdb.PopulateEpisodesFromTmdbAsync(meta, entry.Season ?? 1, "pt-BR").ConfigureAwait(false);
                }

                if (meta is null) return;
                bool hasUsefulImprovement =
                    !IsRawContentId(meta.Name) ||
                    !string.IsNullOrWhiteSpace(meta.Background) ||
                    !string.IsNullOrWhiteSpace(meta.Poster) ||
                    !string.IsNullOrWhiteSpace(meta.Logo) ||
                    meta.Videos.Count > 0;

                if (hasUsefulImprovement)
                {
                    enrichedByKey[entry.NormalizedSeriesKey] = meta;
                }
                if (needVideos && meta.Videos.Count > 0 && entry.Season is > 0 && entry.Episode is > 0)
                {
                    _verifiedNextUpKeys[$"{entry.NormalizedSeriesKey}:{entry.Season}:{entry.Episode}"] = 1;
                }
            }
            catch
            {
                // Skip individual item errors.
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        if (enrichedByKey.IsEmpty) return;

        // Consolida metadados + verificação real do próximo episódio lançado em uma única gravação
        _store.Update(prev =>
        {
            var nextUpBySeries = new Dictionary<string, (int CompletedS, int CompletedE, NextEpisodeResolution Res)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (seriesKey, meta) in enrichedByKey)
            {
                if (meta.Videos.Count == 0) continue;
                var (furthestS, furthestE, seedVideoId) = FindFurthestCompletedEpisode(prev, seriesKey);
                if (furthestS <= 0 || furthestE <= 0) continue;
                var res = meta.TryResolveNextAiredEpisode(furthestS, furthestE, seedVideoId);
                if (res.HasKnownCatalog)
                {
                    nextUpBySeries[seriesKey] = (furthestS, furthestE, res);
                    NuvioDiagnosticsLog.Write("HOME", res.HasNextEpisode
                        ? $"NextUp confirmado: {meta.Name} (S{furthestS:00}E{furthestE:00} -> S{res.NextSeason:00}E{res.NextEpisode:00})"
                        : $"NextUp oculto (sem próximo ep lançado): {meta.Name} (concluído em S{furthestS:00}E{furthestE:00})");
                }
            }

            var next = prev.WatchProgress.Select(w =>
            {
                var updated = w;
                if (enrichedByKey.TryGetValue(w.NormalizedSeriesKey, out var meta))
                {
                    updated = updated with
                    {
                        Name = !IsRawContentId(meta.Name) ? meta.Name : updated.Name,
                        Poster = FirstNonEmptyString(meta.Poster, updated.Poster),
                        Backdrop = FirstNonEmptyString(meta.Background, updated.Backdrop),
                        Logo = FirstNonEmptyString(meta.Logo, updated.Logo)
                    };
                }
                if (nextUpBySeries.TryGetValue(w.NormalizedSeriesKey, out var nu))
                {
                    updated = updated with
                    {
                        NextUpVerifiedSeason = nu.CompletedS,
                        NextUpVerifiedEpisode = nu.CompletedE,
                        HasNextAiredEpisode = nu.Res.HasNextEpisode,
                        NextAiredSeason = nu.Res.HasNextEpisode ? nu.Res.NextSeason : null,
                        NextAiredEpisode = nu.Res.HasNextEpisode ? nu.Res.NextEpisode : null,
                        NextAiredVideoId = nu.Res.HasNextEpisode ? nu.Res.NextVideoId : null,
                        NextAiredEpisodeTitle = nu.Res.HasNextEpisode ? nu.Res.NextEpisodeTitle : null
                    };
                }
                return updated;
            }).ToList();
            return prev with { WatchProgress = next };
        });

        UiThreadDispatcher.Post(() => PushHomeDataToUi(_loadedManifests.Count));
    }

    private static (int Season, int Episode, string? VideoId) FindFurthestCompletedEpisode(AppPersistedState state, string seriesKey)
    {
        int bestS = -1;
        int bestE = -1;
        string? bestVideoId = null;

        foreach (var e in state.WatchProgress)
        {
            if (!e.IsCompleted || e.Season is not > 0 || e.Episode is not > 0) continue;
            if (!string.Equals(e.NormalizedSeriesKey, seriesKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (e.Season.Value > bestS || (e.Season.Value == bestS && e.Episode.Value > bestE))
            {
                bestS = e.Season.Value;
                bestE = e.Episode.Value;
                bestVideoId = e.VideoId;
            }
        }

        foreach (var wi in state.WatchedItems)
        {
            if (wi.Season is not > 0 || wi.Episode is not > 0) continue;
            var k = WatchProgressEntry.NormalizeContentKey(wi.ContentId);
            if (!string.Equals(k, seriesKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (wi.Season.Value > bestS || (wi.Season.Value == bestS && wi.Episode.Value > bestE))
            {
                bestS = wi.Season.Value;
                bestE = wi.Episode.Value;
                bestVideoId = null;
            }
        }

        return (bestS, bestE, bestVideoId);
    }

    private void ReconcileSeriesNextUpFromMeta(MetaDetail meta)
    {
        if (meta.Videos.Count == 0) return;
        var candidateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kImdb = WatchProgressEntry.NormalizeContentKey(meta.ImdbId);
        var kId = WatchProgressEntry.NormalizeContentKey(meta.Id);
        if (!string.IsNullOrWhiteSpace(kImdb)) candidateKeys.Add(kImdb);
        if (!string.IsNullOrWhiteSpace(kId)) candidateKeys.Add(kId);
        if (candidateKeys.Count == 0) return;

        var state = _store.Current;
        bool anyChanged = false;
        foreach (var seriesKey in candidateKeys)
        {
            var (furthestS, furthestE, seedVideoId) = FindFurthestCompletedEpisode(state, seriesKey);
            if (furthestS <= 0 || furthestE <= 0) continue;

            var res = meta.TryResolveNextAiredEpisode(furthestS, furthestE, seedVideoId);
            if (!res.HasKnownCatalog) continue;
            _verifiedNextUpKeys[$"{seriesKey}:{furthestS}:{furthestE}"] = 1;

            bool changed = false;
            _store.Update(prev =>
            {
                var next = prev.WatchProgress.Select(w =>
                {
                    if (!string.Equals(w.NormalizedSeriesKey, seriesKey, StringComparison.OrdinalIgnoreCase)) return w;
                    if (w.NextUpVerifiedSeason == furthestS &&
                        w.NextUpVerifiedEpisode == furthestE &&
                        w.HasNextAiredEpisode == res.HasNextEpisode &&
                        w.NextAiredSeason == (res.HasNextEpisode ? res.NextSeason : null) &&
                        w.NextAiredEpisode == (res.HasNextEpisode ? res.NextEpisode : null))
                    {
                        return w;
                    }
                    changed = true;
                    return w with
                    {
                        NextUpVerifiedSeason = furthestS,
                        NextUpVerifiedEpisode = furthestE,
                        HasNextAiredEpisode = res.HasNextEpisode,
                        NextAiredSeason = res.HasNextEpisode ? res.NextSeason : null,
                        NextAiredEpisode = res.HasNextEpisode ? res.NextEpisode : null,
                        NextAiredVideoId = res.HasNextEpisode ? res.NextVideoId : null,
                        NextAiredEpisodeTitle = res.HasNextEpisode ? res.NextEpisodeTitle : null
                    };
                }).ToList();
                return changed ? prev with { WatchProgress = next } : prev;
            });
            if (changed) anyChanged = true;
        }

        if (anyChanged)
        {
            UiThreadDispatcher.Post(() => PushHomeDataToUi(_loadedManifests.Count));
        }
    }

    private async Task<List<AddonManifest>> EnsureManifestsLoadedAsync(CancellationToken ct)
    {
        if (_loadedManifests.Count > 0)
        {
            return _loadedManifests;
        }

        var tasks = _store.Current.AddonUrls.Select(u => SafeFetchManifestAsync(u, ct)).ToList();
        var loaded = (await Task.WhenAll(tasks).ConfigureAwait(false))
            .Where(m => m is not null)
            .Cast<AddonManifest>()
            .ToList();
        _loadedManifests = loaded;
        return loaded;
    }

    private async Task<AddonManifest?> SafeFetchManifestAsync(string url, CancellationToken ct)
    {
        try
        {
            return await _addons.FetchManifestAsync(url, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatCatalogTitle(string? rawName, string catalogType)
    {
        var typeTag = catalogType.Equals("series", StringComparison.OrdinalIgnoreCase) ? "Séries"
            : catalogType.Equals("movie", StringComparison.OrdinalIgnoreCase) ? "Filmes"
            : catalogType;

        var baseName = string.IsNullOrWhiteSpace(rawName) ? typeTag : rawName.Trim();
        // Remove any trailing addon source separator (" — Cinemeta", " — TMDB", etc.)
        int emDashIdx = baseName.IndexOf(" — ", StringComparison.Ordinal);
        if (emDashIdx > 0) baseName = baseName[..emDashIdx].Trim();

        // Remove any parenthesized segment like "(Séries)", "(Filmes)", "(TMDB)"
        baseName = System.Text.RegularExpressions.Regex.Replace(baseName, @"\s*\([^)]*\)", string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(baseName)) baseName = typeTag;

        if (baseName.Contains(typeTag, StringComparison.OrdinalIgnoreCase) ||
            (typeTag == "Séries" && baseName.Contains("Series", StringComparison.OrdinalIgnoreCase)) ||
            (typeTag == "Filmes" && baseName.Contains("Movies", StringComparison.OrdinalIgnoreCase)))
        {
            return baseName;
        }

        return $"{baseName} - {typeTag}";
    }
}
