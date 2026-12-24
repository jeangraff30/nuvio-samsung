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

    private static string ResolveAnimeSkipClientId(AppUserSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.AnimeSkipClientId)
            ? settings.AnimeSkipClientId
            : NuvioBuildConfig.AnimeSkipClientId;

    private void BindSettingsViewState(bool? preservePosition = null)
    {
        var st = _store.Current;
        var availableCatalogs = _currentCatalogRows
            .Where(r => r.Items.Count > 0 && !string.IsNullOrWhiteSpace(r.Key))
            .Select(r => (r.Key, r.Title, r.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ? L.T("ambient.type_series") : L.T("ambient.type_movie")))
            .ToList();
        _settingsView.BindState(
            st.Settings,
            st.TraktSession,
            st.SimklSession,
            _trakt.IsConfigured,
            _simkl.IsConfigured,
            !string.IsNullOrWhiteSpace(NuvioBuildConfig.AnimeSkipClientId),
            availableCatalogs,
            keepFocusIndex: preservePosition ?? (_activeScreen == ActiveScreen.Settings),
            lanServerState: _lanServer.GetStateSnapshot(),
            debridKeys: st.DebridKeys,
            premiumizeAuthConfigured: !string.IsNullOrWhiteSpace(NuvioBuildConfig.PremiumizeClientId));
    }

    private async Task StartDebridDeviceAuthFlowAsync(string providerId)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        string displayName = norm == "torbox" ? "TorBox" : norm == "premiumize" ? "Premiumize" : (string.IsNullOrWhiteSpace(norm) ? "Debrid" : norm);

        if (norm == "premiumize" && string.IsNullOrWhiteSpace(NuvioBuildConfig.PremiumizeClientId))
        {
            _settingsView.SetStatus("Configure NuvioPremiumizeClientId ou sincronize pela Conta Nuvio.");
            return;
        }

        CancelTrackingAuthFlow();
        var cts = new CancellationTokenSource();
        _trackingAuthCts = cts;
        var ct = cts.Token;

        UiThreadDispatcher.Post(() => _trackingAuthModal.OpenLoading(displayName));
        try
        {
            var session = await _debrid.StartDeviceAuthAsync(norm, NuvioBuildConfig.PremiumizeClientId, ct).ConfigureAwait(false);
            if (session is null)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _trackingAuthModal.Close(notifyCancel: false);
                    _settingsView.SetStatus($"Falha ao iniciar pareamento com {displayName}.");
                    FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
                });
                return;
            }

            UiThreadDispatcher.Post(() =>
                _trackingAuthModal.ShowCode(displayName, session.FriendlyVerificationUrl, session.UserCode, session.VerificationUrl));

            int intervalSec = Math.Max(3, session.IntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var poll = await _debrid.PollDeviceAuthAsync(norm, session.DeviceCode, NuvioBuildConfig.PremiumizeClientId, ct).ConfigureAwait(false);
                if (poll.Status == DebridDeviceAuthPollStatus.Authorized && !string.IsNullOrWhiteSpace(poll.AccessToken))
                {
                    var token = poll.AccessToken!.Trim();
                    _store.Update(s => s with
                    {
                        DebridKeys = norm == "torbox"
                            ? s.DebridKeys with { TorboxApiKey = token }
                            : s.DebridKeys with { PremiumizeApiKey = token }
                    });
                    _debrid.ClearResolvedCache();
                    NuvioDiagnosticsLog.Write("DEBRID", $"{displayName} conectado via Device Code/QR.");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        RefreshAccountView();
                        BindSettingsViewState(preservePosition: true);
                        _settingsView.SetStatus($"{displayName} conectado com sucesso!");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
                if (poll.Status is DebridDeviceAuthPollStatus.Expired or DebridDeviceAuthPollStatus.Failed)
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        _settingsView.SetStatus($"{displayName}: {poll.ErrorMessage ?? "autorização expirada."}");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() =>
            {
                _trackingAuthModal.Close(notifyCancel: false);
                _settingsView.SetStatus($"Erro {displayName}: {ex.Message}");
                FocusManager.Instance.SetCurrentFocusView(_settingsView.GetResumeFocusView() ?? _nuvioTopPill);
            });
        }
    }

    private void DisconnectDebridProvider(string providerId)
    {
        var norm = (providerId ?? string.Empty).Trim().ToLowerInvariant();
        _store.Update(s => s with
        {
            DebridKeys = norm switch
            {
                "torbox" => s.DebridKeys with { TorboxApiKey = string.Empty },
                "premiumize" => s.DebridKeys with { PremiumizeApiKey = string.Empty },
                "realdebrid" => s.DebridKeys with { RealDebridApiKey = string.Empty },
                _ => s.DebridKeys
            }
        });
        _debrid.ClearResolvedCache();
        RefreshAccountView();
        BindSettingsViewState(preservePosition: true);
        _settingsView.SetStatus($"Provedor {norm} desconectado.");
    }

    private void CancelTrackingAuthFlow()
    {
        var prev = Interlocked.Exchange(ref _trackingAuthCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
    }

    private async Task StartTraktAuthFlowAsync()
    {
        if (!_trakt.IsConfigured)
        {
            _settingsView.SetStatus("Configure NuvioTraktClientId em local.tizen.props.");
            return;
        }

        CancelTrackingAuthFlow();
        var cts = new CancellationTokenSource();
        _trackingAuthCts = cts;
        var ct = cts.Token;

        UiThreadDispatcher.Post(() => _trackingAuthModal.OpenLoading("Trakt"));
        try
        {
            var codeInfo = await _trakt.RequestDeviceCodeAsync(ct).ConfigureAwait(false);
            if (codeInfo is null)
            {
                UiThreadDispatcher.Post(() =>
                {
                    _trackingAuthModal.Close(notifyCancel: false);
                    _settingsView.SetStatus("Falha ao iniciar pareamento com o Trakt.");
                    FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                });
                return;
            }

            UiThreadDispatcher.Post(() =>
                _trackingAuthModal.ShowCode("Trakt", codeInfo.VerificationUrl, codeInfo.UserCode, codeInfo.VerificationUrl));

            int intervalSec = Math.Max(5, codeInfo.PollIntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, codeInfo.ExpiresInSeconds));
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var poll = await _trakt.PollDeviceTokenAsync(codeInfo.DeviceCode, ct).ConfigureAwait(false);
                if (poll.Status == "approved" && poll.Session is not null)
                {
                    _store.Update(s => s with { TraktSession = poll.Session });
                    NuvioDiagnosticsLog.Write("SYNC", $"Trakt conectado como @{poll.Session.Username}");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        BindSettingsViewState();
                        _settingsView.SetStatus($"Trakt conectado (@{poll.Session.Username}). Sincronizando...");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    await SyncTraktNowAsync(showToast: true).ConfigureAwait(false);
                    return;
                }
                if (poll.Status == "slow_down")
                {
                    intervalSec = Math.Min(15, intervalSec + 2);
                }
                else if (poll.Status is "expired" or "denied" or "failed")
                {
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        _settingsView.SetStatus($"Trakt não autorizado ({poll.Status}).");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UiThreadDispatcher.Post(() =>
            {
                _trackingAuthModal.Close(notifyCancel: false);
                _settingsView.SetStatus($"Erro Trakt: {ex.Message}");
                FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
            });
        }
    }

    private async Task StartSimklAuthFlowAsync()
    {
        if (!_simkl.IsConfigured)
        {
            NuvioDiagnosticsLog.Write("SYNC", "Simkl Connect: NuvioSimklClientId não configurado no build (local.tizen.props).");
            _settingsView.SetStatus("Configure NuvioSimklClientId em local.tizen.props.");
            return;
        }

        CancelTrackingAuthFlow();
        var cts = new CancellationTokenSource();
        _trackingAuthCts = cts;
        var ct = cts.Token;

        NuvioDiagnosticsLog.Write("SYNC", "Simkl Connect: iniciando fluxo PIN...");
        UiThreadDispatcher.Post(() => _trackingAuthModal.OpenLoading("Simkl"));
        try
        {
            var pinInfo = await _simkl.StartPinAuthAsync(ct).ConfigureAwait(false);
            if (pinInfo is null)
            {
                NuvioDiagnosticsLog.Write("SYNC", "Simkl Connect: StartPinAuthAsync retornou null.");
                UiThreadDispatcher.Post(() =>
                {
                    _trackingAuthModal.Close(notifyCancel: false);
                    _settingsView.SetStatus("Falha ao gerar PIN do Simkl.");
                    FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                });
                return;
            }

            string qrUrl = !string.IsNullOrWhiteSpace(pinInfo.VerificationUriComplete)
                ? pinInfo.VerificationUriComplete!
                : $"{pinInfo.VerificationUrl.TrimEnd('/')}?user_code={Uri.EscapeDataString(pinInfo.UserCode)}";
            UiThreadDispatcher.Post(() =>
                _trackingAuthModal.ShowCode("Simkl", pinInfo.VerificationUrl, pinInfo.UserCode, qrUrl));

            int intervalSec = Math.Max(5, pinInfo.PollIntervalSeconds);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, pinInfo.ExpiresInSeconds));
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct).ConfigureAwait(false);
                var poll = await _simkl.PollPinAsync(pinInfo, ct).ConfigureAwait(false);
                if (poll.Status == "approved" && poll.Session is not null)
                {
                    _store.Update(s => s with { SimklSession = poll.Session });
                    NuvioDiagnosticsLog.Write("SYNC", $"Simkl conectado como @{poll.Session.Username}");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        BindSettingsViewState();
                        _settingsView.SetStatus($"Simkl conectado (@{poll.Session.Username}). Sincronizando...");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    await SyncSimklNowAsync(showToast: true).ConfigureAwait(false);
                    return;
                }
                if (poll.Status == "slow_down")
                {
                    intervalSec = Math.Min(15, intervalSec + 2);
                }
                else if (poll.Status is "expired" or "denied" or "failed")
                {
                    NuvioDiagnosticsLog.Write("SYNC", $"Simkl Connect encerrado: status={poll.Status} err={poll.ErrorMessage}");
                    UiThreadDispatcher.Post(() =>
                    {
                        _trackingAuthModal.Close(notifyCancel: false);
                        _settingsView.SetStatus($"Simkl não autorizado ({poll.ErrorMessage ?? poll.Status}).");
                        FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
                    });
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SYNC", $"Simkl Connect exceção: {ex.GetType().Name}: {ex.Message}");
            UiThreadDispatcher.Post(() =>
            {
                _trackingAuthModal.Close(notifyCancel: false);
                _settingsView.SetStatus($"Erro Simkl: {ex.Message}");
                FocusManager.Instance.SetCurrentFocusView(_settingsView.GetPrimaryFocusView() ?? _nuvioTopPill);
            });
        }
    }

    private async Task SyncTraktNowAsync(bool showToast)
    {
        var session = await _trakt.EnsureValidSessionAsync(_store.Current.TraktSession).ConfigureAwait(false);
        if (session is null || !session.IsAuthenticated) return;
        if (!ReferenceEquals(session, _store.Current.TraktSession))
        {
            _store.Update(s => s with { TraktSession = session });
        }

        var snap = await _trakt.PullSyncSnapshotAsync(session).ConfigureAwait(false);
        var (addedWatched, addedLib, addedPb) = MergeTrackingSnapshot(snap);
        NuvioDiagnosticsLog.Write("SYNC", $"Trakt sync: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento");
        if (addedPb > 0 || addedWatched > 0) _ = EnrichContinueWatchingMetadataAsync();
        if (showToast)
        {
            UiThreadDispatcher.Post(() =>
            {
                PushHomeDataToUi(_loadedManifests.Count);
                RefreshLibraryView();
                _settingsView.SetStatus($"Trakt sincronizado: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento.");
            });
        }
    }

    private async Task SyncSimklNowAsync(bool showToast)
    {
        var session = _store.Current.SimklSession;
        if (session is null || !session.IsAuthenticated) return;

        var snap = await _simkl.PullSyncSnapshotAsync(session).ConfigureAwait(false);
        var (addedWatched, addedLib, addedPb) = MergeTrackingSnapshot(snap);
        NuvioDiagnosticsLog.Write("SYNC", $"Simkl sync: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento");
        if (addedPb > 0 || addedWatched > 0) _ = EnrichContinueWatchingMetadataAsync();
        if (showToast)
        {
            UiThreadDispatcher.Post(() =>
            {
                PushHomeDataToUi(_loadedManifests.Count);
                RefreshLibraryView();
                _settingsView.SetStatus($"Simkl sincronizado: +{addedWatched} assistidos, +{addedLib} biblioteca, +{addedPb} em andamento.");
            });
        }
    }

    private async Task DisconnectTraktAsync()
    {
        var cur = _store.Current.TraktSession;
        _store.Update(s => s with { TraktSession = null });
        await _trakt.RevokeAsync(cur).ConfigureAwait(false);
        UiThreadDispatcher.Post(() =>
        {
            BindSettingsViewState();
            _settingsView.SetStatus("Trakt desconectado.");
        });
    }

    private Task DisconnectSimklAsync()
    {
        _store.Update(s => s with { SimklSession = null });
        UiThreadDispatcher.Post(() =>
        {
            BindSettingsViewState();
            _settingsView.SetStatus("Simkl desconectado.");
        });
        return Task.CompletedTask;
    }

    private async Task SendTrackingScrobbleAsync(string action, StreamPlaybackRequest req, double progressPercent)
    {
        var state = _store.Current;
        var contentId = !string.IsNullOrWhiteSpace(req.ContentId) ? req.ContentId! : string.Empty;
        var contentType = !string.IsNullOrWhiteSpace(req.ContentType) ? req.ContentType! : (req.Season is > 0 ? "series" : "movie");
        if (string.IsNullOrWhiteSpace(contentId)) return;

        if (state.Settings.TraktScrobbleEnabled && state.TraktSession is { IsAuthenticated: true } traktSess)
        {
            var valid = await _trakt.EnsureValidSessionAsync(traktSess).ConfigureAwait(false);
            if (valid is not null)
            {
                if (!ReferenceEquals(valid, traktSess)) _store.Update(s => s with { TraktSession = valid });
                bool ok = await _trakt.ScrobbleAsync(valid, action, contentId, contentType, req.Season, req.Episode, progressPercent).ConfigureAwait(false);
                if (ok) NuvioDiagnosticsLog.Write("SYNC", $"Trakt scrobble/{action} ({contentId} {progressPercent:0.0}%)");
            }
        }

        if (state.Settings.SimklScrobbleEnabled && state.SimklSession is { IsAuthenticated: true } simklSess)
        {
            bool ok = await _simkl.ScrobbleAsync(simklSess, action, contentId, contentType, req.Season, req.Episode, progressPercent).ConfigureAwait(false);
            if (ok) NuvioDiagnosticsLog.Write("SYNC", $"Simkl scrobble/{action} ({contentId} {progressPercent:0.0}%)");
        }
    }

    private async Task PushTrackingWatchedAsync(string contentId, string contentType, int? season, int? episode, bool watched)
    {
        var state = _store.Current;
        if (state.TraktSession is { IsAuthenticated: true } traktSess)
        {
            var valid = await _trakt.EnsureValidSessionAsync(traktSess).ConfigureAwait(false);
            if (valid is not null)
            {
                await _trakt.SetWatchedAsync(valid, watched, contentId, contentType, season, episode).ConfigureAwait(false);
            }
        }
        if (state.SimklSession is { IsAuthenticated: true } simklSess)
        {
            await _simkl.SetWatchedAsync(simklSess, watched, contentId, contentType, season, episode).ConfigureAwait(false);
        }
    }

    private async Task PushTrackingWatchlistAsync(string contentId, string contentType, bool add)
    {
        var state = _store.Current;
        if (state.TraktSession is { IsAuthenticated: true } traktSess)
        {
            var valid = await _trakt.EnsureValidSessionAsync(traktSess).ConfigureAwait(false);
            if (valid is not null)
            {
                await _trakt.SetWatchlistAsync(valid, add, contentId, contentType).ConfigureAwait(false);
            }
        }
        if (state.SimklSession is { IsAuthenticated: true } simklSess)
        {
            await _simkl.SetWatchlistAsync(simklSess, add, contentId, contentType).ConfigureAwait(false);
        }
    }
}
