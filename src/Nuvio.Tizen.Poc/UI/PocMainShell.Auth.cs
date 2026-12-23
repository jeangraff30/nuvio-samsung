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

    public LanConfigSnapshot GetLanConfigSnapshot()
    {
        var s = _store.Current;
        return new LanConfigSnapshot
        {
            BackendUrl = s.ServerConfig.BackendUrl,
            HasPublishableKey = !string.IsNullOrWhiteSpace(s.ServerConfig.PublishableKey),
            IsCustomServer = s.ServerConfig.IsCustom,
            IsAuthenticated = s.AuthSession?.IsAuthenticated == true,
            Email = s.AuthSession?.Email,
            ActiveProfileId = s.ActiveProfileId,
            Profiles = s.Profiles.ToList(),
            PendingTvLogin = _pendingTvLogin,
            TvLoginStatus = _tvLoginStatus,
            AddonUrls = s.AddonUrls.ToList(),
            AddonNames = new Dictionary<string, string>(s.AddonNames),
            HasTorboxKey = !string.IsNullOrWhiteSpace(s.DebridKeys.TorboxApiKey),
            HasPremiumizeKey = !string.IsNullOrWhiteSpace(s.DebridKeys.PremiumizeApiKey),
            HasRealDebridKey = !string.IsNullOrWhiteSpace(s.DebridKeys.RealDebridApiKey),
            LastSyncAtUtc = s.LastSyncAtUtc
        };
    }

    public async Task<string?> ConfigureServerAsync(string? backendUrl, string? publishableKey, string? discoveryUrl)
    {
        try
        {
            var cleanBackend = (backendUrl ?? string.Empty).Trim().TrimEnd('/');
            var cleanDiscovery = (discoveryUrl ?? string.Empty).Trim().TrimEnd('/');
            var cleanKey = (publishableKey ?? string.Empty).Trim();

            NuvioServerConfig nextConfig;
            if (!string.IsNullOrWhiteSpace(cleanBackend) && !string.IsNullOrWhiteSpace(cleanKey))
            {
                nextConfig = new NuvioServerConfig
                {
                    BackendUrl = cleanBackend,
                    PublishableKey = cleanKey,
                    TvLoginWebBaseUrl = $"{cleanBackend}/tv-login",
                    DeviceLoginWebBaseUrl = $"{cleanBackend}/link",
                    IsCustom = true
                };
            }
            else if (!string.IsNullOrWhiteSpace(cleanDiscovery) || !string.IsNullOrWhiteSpace(cleanBackend))
            {
                var target = !string.IsNullOrWhiteSpace(cleanDiscovery) ? cleanDiscovery : cleanBackend;
                nextConfig = await _supabase.DiscoverCustomServerAsync(target).ConfigureAwait(false);
            }
            else
            {
                return "Informe URL de Discovery ou Backend URL + Publishable Key.";
            }

            CancelTvLoginPolling();
            _pendingTvLogin = null;
            _tvLoginStatus = $"Servidor atualizado: {nextConfig.BackendUrl}";

            _store.Update(s => s with
            {
                ServerConfig = nextConfig,
                AuthSession = null,
                LastSyncAtUtc = null
            });

            UiThreadDispatcher.Post(RefreshAccountView);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public async Task<DeviceLoginSession?> StartTvLoginAsync()
    {
        var server = _store.Current.ServerConfig;
        if (string.IsNullOrWhiteSpace(server.BackendUrl) || string.IsNullOrWhiteSpace(server.PublishableKey))
        {
            _tvLoginStatus = "Servidor Supabase não configurado.";
            UiThreadDispatcher.Post(() =>
            {
                RefreshAccountView();
                SetStatusMessage(_tvLoginStatus!);
            });
            return null;
        }

        CancelTvLoginPolling();
        _tvLoginStatus = "Gerando código TV...";
        UiThreadDispatcher.Post(RefreshAccountView);

        try
        {
            var session = await _supabase.StartDeviceLoginAsync(server, $"Samsung Tizen {_tizenVersion}").ConfigureAwait(false);
            _pendingTvLogin = session;
            _tvLoginStatus = $"Código {session.UserCode} ativo — aguardando aprovação...";
            UiThreadDispatcher.Post(() =>
            {
                RefreshAccountView();
                SetStatusMessage(_tvLoginStatus);
            });

            _tvLoginPollCts = new CancellationTokenSource();
            var ct = _tvLoginPollCts.Token;
            _ = Task.Run(() => PollTvLoginLoopAsync(server, session, ct), ct);
            return session;
        }
        catch (Exception ex)
        {
            _pendingTvLogin = null;
            _tvLoginStatus = $"Falha ao iniciar TV Login: {ex.Message}";
            UiThreadDispatcher.Post(() =>
            {
                RefreshAccountView();
                SetStatusMessage(_tvLoginStatus);
            });
            throw;
        }
    }

    public async Task<string?> EmailLoginAsync(string email, string password)
    {
        var server = _store.Current.ServerConfig;
        if (string.IsNullOrWhiteSpace(server.BackendUrl) || string.IsNullOrWhiteSpace(server.PublishableKey))
        {
            return "Configure primeiro a URL do Backend Supabase e Publishable Key.";
        }

        try
        {
            CancelTvLoginPolling();
            var auth = await _supabase.SignInWithEmailAsync(server, email.Trim(), password).ConfigureAwait(false);
            _pendingTvLogin = null;
            _tvLoginStatus = $"Login efetuado como {auth.Email}. Sincronizando...";
            _store.Update(s => s with { AuthSession = auth });
            UiThreadDispatcher.Post(RefreshAccountView);

            await SyncNowAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public async Task<string?> SyncNowAsync()
    {
        await _syncGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = _store.Current;
            if (state.AuthSession is not { IsAuthenticated: true } session)
            {
                return "Nenhuma conta Nuvio conectada. Use Código TV ou E-mail.";
            }

            var result = await _supabase.PullFullSyncAsync(
                state.ServerConfig,
                session,
                state.ActiveProfileId).ConfigureAwait(false);

            _store.Update(prev =>
            {
                var addons = result.AddonUrls.Count > 0 ? result.AddonUrls : prev.AddonUrls;
                var names = new Dictionary<string, string>(prev.AddonNames, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in result.AddonNames)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        names[kv.Key] = kv.Value;
                    }
                }

                var keys = prev.DebridKeys with
                {
                    TorboxApiKey = !string.IsNullOrWhiteSpace(result.DebridKeys.TorboxApiKey)
                        ? result.DebridKeys.TorboxApiKey
                        : prev.DebridKeys.TorboxApiKey,
                    PremiumizeApiKey = !string.IsNullOrWhiteSpace(result.DebridKeys.PremiumizeApiKey)
                        ? result.DebridKeys.PremiumizeApiKey
                        : prev.DebridKeys.PremiumizeApiKey,
                    RealDebridApiKey = !string.IsNullOrWhiteSpace(result.DebridKeys.RealDebridApiKey)
                        ? result.DebridKeys.RealDebridApiKey
                        : prev.DebridKeys.RealDebridApiKey
                };

                var mergedProgress = MergeWatchProgress(prev.WatchProgress, result.WatchProgress);
                var mergedLibrary = MergeLibrary(prev.LibraryItems, result.LibraryItems);
                var mergedWatched = MergeWatched(prev.WatchedItems, result.WatchedItems);
                var collections = result.Collections.Count > 0 ? result.Collections : prev.Collections;

                return prev with
                {
                    AuthSession = result.Session,
                    ActiveProfileId = result.EffectiveProfileId,
                    Profiles = result.Profiles.Count > 0 ? result.Profiles : prev.Profiles,
                    AddonUrls = addons,
                    AddonNames = names,
                    DebridKeys = keys,
                    HomeCatalogOrder = result.HomeCatalogOrder.Count > 0 ? result.HomeCatalogOrder : prev.HomeCatalogOrder,
                    WatchProgress = mergedProgress,
                    LibraryItems = mergedLibrary,
                    WatchedItems = mergedWatched,
                    Collections = collections,
                    LastSyncAtUtc = DateTimeOffset.UtcNow
                };
            });

            _tvLoginStatus = $"Sync OK: {result.AddonUrls.Count} addons, {result.Collections.Count} coleções, {result.LibraryItems.Count} biblioteca, Perfil #{result.EffectiveProfileId}.";
            UiThreadDispatcher.Post(() =>
            {
                RefreshAllBoundViews();
                _addonsManagerView.SetStatus(_tvLoginStatus);
                SetStatusMessage(_tvLoginStatus);
            });

            await RefreshCatalogsAsync().ConfigureAwait(false);
            _ = EnrichContinueWatchingMetadataAsync();
            return null;
        }
        catch (Exception ex)
        {
            _tvLoginStatus = $"Erro no sync: {ex.Message}";
            UiThreadDispatcher.Post(() =>
            {
                RefreshAccountView();
                _addonsManagerView.SetStatus(_tvLoginStatus);
                SetStatusMessage(_tvLoginStatus);
            });
            return ex.Message;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task EnterProfileAndWaitForHomeAsync(int profileId)
    {
        try
        {
            Task loadTask;
            if (_store.Current.ActiveProfileId != profileId)
            {
                loadTask = SwitchProfileAsync(profileId);
            }
            else if (_currentCatalogRows.Count == 0)
            {
                loadTask = RefreshCatalogsAsync();
            }
            else
            {
                loadTask = Task.CompletedTask;
            }

            // Aguarda o carregamento da Home antes de abrir (com limite de 8s para nunca travar sem rede)
            await Task.WhenAny(loadTask, Task.Delay(8000)).ConfigureAwait(false);
        }
        catch
        {
            // Continua abrindo a Home mesmo em caso de erro de rede
        }
        finally
        {
            UiThreadDispatcher.Post(() =>
            {
                _profilePicker.Dismiss(() => RevealDashboardAndShowSection(ActiveScreen.Home));
            });
        }
    }

    public async Task SwitchProfileAsync(int profileId)
    {
        if (_store.Current.ActiveProfileId == profileId) return;
        _store.Update(s => s with
        {
            ActiveProfileId = profileId,
            WatchProgress = new(),
            LibraryItems = new(),
            WatchedItems = new(),
            Collections = new(),
            HomeCatalogOrder = new()
        });
        _tvLoginStatus = $"Alternando para Perfil #{profileId}...";
        UiThreadDispatcher.Post(RefreshAllBoundViews);

        if (_store.Current.AuthSession is { IsAuthenticated: true })
        {
            await SyncNowAsync().ConfigureAwait(false);
        }
        else
        {
            await RefreshCatalogsAsync().ConfigureAwait(false);
        }
    }

    public Task LogoutAsync()
    {
        CancelTvLoginPolling();
        _pendingTvLogin = null;
        _tvLoginStatus = "Desconectado. Addons padrão restaurados.";

        _store.Update(s => s with
        {
            AuthSession = null,
            LastSyncAtUtc = null,
            ActiveProfileId = 1,
            DebridKeys = new DebridKeys(),
            HomeCatalogOrder = new(),
            WatchProgress = new(),
            LibraryItems = new(),
            WatchedItems = new(),
            Collections = new(),
            AddonUrls = new List<string>(LocalStateStore.DefaultAddonUrls)
        });

        UiThreadDispatcher.Post(RefreshAllBoundViews);
        _ = RefreshCatalogsAsync();
        return Task.CompletedTask;
    }

    public async Task<string?> AddAddonAsync(string rawUrl)
    {
        var canonical = StremioAddonClient.CanonicalizeAddonUrl(rawUrl);
        if (string.IsNullOrWhiteSpace(canonical))
        {
            return "URL do addon vazia.";
        }

        try
        {
            var manifest = await _addons.FetchManifestAsync(canonical).ConfigureAwait(false);
            var addonName = manifest?.Name ?? canonical;

            _store.Update(prev =>
            {
                var nextUrls = new List<string>(prev.AddonUrls);
                if (!nextUrls.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                {
                    nextUrls.Insert(0, canonical);
                }
                var nextNames = new Dictionary<string, string>(prev.AddonNames, StringComparer.OrdinalIgnoreCase)
                {
                    [canonical] = addonName
                };
                return prev with { AddonUrls = nextUrls, AddonNames = nextNames };
            });

            UiThreadDispatcher.Post(() =>
            {
                RefreshAccountView();
                RefreshAddonsManagerView();
                _addonsManagerView.SetStatus($"Addon adicionado: {addonName}");
            });
            await RefreshCatalogsAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() => _addonsManagerView.SetStatus($"Falha ao adicionar addon: {ex.Message}"));
            return ex.Message;
        }
    }

    public Task RemoveAddonAsync(string addonUrl)
    {
        var canonical = StremioAddonClient.CanonicalizeAddonUrl(addonUrl);
        _store.Update(prev =>
        {
            var nextUrls = prev.AddonUrls
                .Where(u => !string.Equals(u, canonical, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return prev with { AddonUrls = nextUrls };
        });

        UiThreadDispatcher.Post(() =>
        {
            RefreshAccountView();
            RefreshAddonsManagerView();
            _addonsManagerView.SetStatus("Addon removido.");
            if (_activeScreen == ActiveScreen.Addons)
            {
                var target = _addonsManagerView.GetPrimaryFocusView() ?? _nuvioTopPill;
                FocusManager.Instance.SetCurrentFocusView(target);
            }
        });
        _ = RefreshCatalogsAsync();
        return Task.CompletedTask;
    }

    private void MoveAddonPriority(string addonUrl, int delta)
    {
        var canonical = StremioAddonClient.CanonicalizeAddonUrl(addonUrl);
        _store.Update(prev =>
        {
            var nextUrls = new List<string>(prev.AddonUrls);
            int idx = nextUrls.FindIndex(u => string.Equals(u, canonical, StringComparison.OrdinalIgnoreCase));
            int targetIdx = idx + delta;
            if (idx < 0 || targetIdx < 0 || targetIdx >= nextUrls.Count)
            {
                return prev;
            }
            (nextUrls[idx], nextUrls[targetIdx]) = (nextUrls[targetIdx], nextUrls[idx]);
            return prev with { AddonUrls = nextUrls };
        });

        RefreshAccountView();
        RefreshAddonsManagerView();
        _addonsManagerView.SetStatus("Ordem de prioridade atualizada!");
        _ = RefreshCatalogsAsync();
    }

    public Task SaveDebridKeysAsync(string? torbox, string? premiumize, string? realDebrid)
    {
        _store.Update(prev => prev with
        {
            DebridKeys = prev.DebridKeys with
            {
                TorboxApiKey = torbox is not null ? torbox.Trim() : prev.DebridKeys.TorboxApiKey,
                PremiumizeApiKey = premiumize is not null ? premiumize.Trim() : prev.DebridKeys.PremiumizeApiKey,
                RealDebridApiKey = realDebrid is not null ? realDebrid.Trim() : prev.DebridKeys.RealDebridApiKey
            }
        });

        UiThreadDispatcher.Post(() =>
        {
            RefreshAccountView();
            SetStatusMessage("Chaves Debrid salvas com sucesso.");
        });
        return Task.CompletedTask;
    }

    private async Task InitializeStartupDataAsync()
    {
        if (_store.Current.AuthSession is { IsAuthenticated: true })
        {
            string? syncErr = null;
            try
            {
                syncErr = await SyncNowAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                syncErr = ex.Message;
            }

            // SyncNowAsync já executa RefreshCatalogsAsync quando bem-sucedido; só cai aqui em modo offline/erro
            if (syncErr is not null && _currentCatalogRows.Count == 0)
            {
                await RefreshCatalogsAsync().ConfigureAwait(false);
            }
            return;
        }

        await RefreshCatalogsAsync().ConfigureAwait(false);
    }

    private async Task PollTvLoginLoopAsync(NuvioServerConfig server, DeviceLoginSession session, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        if (DateTimeOffset.TryParse(session.ExpiresAt, out var parsedExp))
        {
            deadline = parsedExp;
        }

        int intervalSec = Math.Clamp(session.PollIntervalSeconds, 2, 15);
        while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var (status, nextPoll) = await _supabase.PollTvLoginAsync(
                    server,
                    session.DeviceCode,
                    session.DeviceNonce,
                    ct).ConfigureAwait(false);

                if (nextPoll is > 1 and <= 15)
                {
                    intervalSec = nextPoll.Value;
                }

                if (status is "approved" or "authorized" or "complete")
                {
                    _tvLoginStatus = "Código aprovado! Autenticando e sincronizando conta...";
                    UiThreadDispatcher.Post(RefreshAccountView);

                    var authSession = await _supabase.ExchangeTvLoginAsync(
                        server,
                        session.DeviceCode,
                        session.DeviceNonce,
                        ct).ConfigureAwait(false);

                    _pendingTvLogin = null;
                    _store.Update(s => s with { AuthSession = authSession });
                    await SyncNowAsync().ConfigureAwait(false);
                    return;
                }

                if (status is "expired" or "denied" or "cancelled" or "canceled" or "used" or "consumed")
                {
                    _pendingTvLogin = null;
                    _tvLoginStatus = $"Código {status}. Clique em 'Conectar com Código TV' para gerar outro.";
                    UiThreadDispatcher.Post(RefreshAccountView);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _tvLoginStatus = $"Aguardando aprovação... ({Truncate(ex.Message, 48)})";
                UiThreadDispatcher.Post(RefreshAccountView);
            }
        }

        if (!ct.IsCancellationRequested)
        {
            _pendingTvLogin = null;
            _tvLoginStatus = "Código expirado. Gere um novo código.";
            UiThreadDispatcher.Post(RefreshAccountView);
        }
    }

    private void UpdateSessionIfRefreshed(NuvioAuthSession next)
    {
        if (!string.Equals(next.AccessToken, _store.Current.AuthSession?.AccessToken, StringComparison.Ordinal))
        {
            _store.Update(prev => prev with { AuthSession = next });
        }
    }

    private void CancelTvLoginPolling()
    {
        var prev = Interlocked.Exchange(ref _tvLoginPollCts, null);
        prev?.Cancel();
        prev?.Dispose();
    }

    private static List<WatchProgressEntry> MergeWatchProgress(List<WatchProgressEntry> local, List<WatchProgressEntry> remote)
    {
        var map = new Dictionary<string, WatchProgressEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in local) map[l.ProgressKey] = l;
        foreach (var r in remote)
        {
            if (!map.TryGetValue(r.ProgressKey, out var existing) || r.LastWatchedMs >= existing.LastWatchedMs)
            {
                map[r.ProgressKey] = r with
                {
                    Name = !IsRawContentId(existing?.Name)
                        ? existing!.Name
                        : r.Name,
                    Poster = FirstNonEmptyString(existing?.Poster, r.Poster),
                    Backdrop = FirstNonEmptyString(existing?.Backdrop, r.Backdrop),
                    Logo = FirstNonEmptyString(existing?.Logo, r.Logo),
                    NextUpVerifiedSeason = existing?.NextUpVerifiedSeason ?? r.NextUpVerifiedSeason,
                    NextUpVerifiedEpisode = existing?.NextUpVerifiedEpisode ?? r.NextUpVerifiedEpisode,
                    HasNextAiredEpisode = existing?.HasNextAiredEpisode ?? r.HasNextAiredEpisode,
                    NextAiredSeason = existing?.NextAiredSeason ?? r.NextAiredSeason,
                    NextAiredEpisode = existing?.NextAiredEpisode ?? r.NextAiredEpisode,
                    NextAiredVideoId = existing?.NextAiredVideoId ?? r.NextAiredVideoId,
                    NextAiredEpisodeTitle = existing?.NextAiredEpisodeTitle ?? r.NextAiredEpisodeTitle
                };
            }
        }
        return map.Values.OrderByDescending(w => w.LastWatchedMs).Take(100).ToList();
    }

    private static List<LibraryItem> MergeLibrary(List<LibraryItem> local, List<LibraryItem> remote)
    {
        if (remote.Count == 0) return local;
        var map = new Dictionary<string, LibraryItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in local) map[$"{l.Type}:{l.Id}"] = l;
        foreach (var r in remote) map[$"{r.Type}:{r.Id}"] = r;
        return map.Values.OrderByDescending(l => l.AddedAtMs).ToList();
    }

    private static List<WatchedItemEntry> MergeWatched(List<WatchedItemEntry> local, List<WatchedItemEntry> remote)
    {
        var map = new Dictionary<string, WatchedItemEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in local) map[$"{l.ContentId}:{l.Season}:{l.Episode}"] = l;
        foreach (var r in remote) map[$"{r.ContentId}:{r.Season}:{r.Episode}"] = r;
        return map.Values.OrderByDescending(w => w.WatchedAtMs).ToList();
    }
}
