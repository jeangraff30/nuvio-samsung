using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Auth;

/// <summary>
/// Direct HTTP client implementing NuvioTV's Supabase REST/RPC/Edge auth and sync protocol
/// (TV/Device QR code login, email/password, token refresh, /.well-known/nuvio discovery,
/// profiles, addons, and provider credentials sync).
/// </summary>
public sealed class NuvioSupabaseClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public NuvioSupabaseClient(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    public async Task<NuvioServerConfig> DiscoverCustomServerAsync(string inputUrl, CancellationToken ct = default)
    {
        var trimmed = (inputUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("URL do servidor inválida.", nameof(inputUrl));
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("URL do servidor deve ser http ou https.", nameof(inputUrl));
        }

        const string suffix = "/.well-known/nuvio";
        var basePath = uri.AbsolutePath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? uri.AbsolutePath[..^suffix.Length].TrimEnd('/')
            : uri.AbsolutePath.TrimEnd('/');
        var discoveryUri = new UriBuilder(uri)
        {
            Path = string.IsNullOrEmpty(basePath) ? suffix : basePath + suffix,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;

        using var req = new HttpRequestMessage(HttpMethod.Get, discoveryUri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Discovery falhou (HTTP {(int)resp.StatusCode}): {body}");
        }

        var node = JsonNode.Parse(body)?.AsObject()
            ?? throw new InvalidDataException("Documento /.well-known/nuvio inválido.");

        var service = node["service"]?.GetValue<string>();
        var selfHosted = node["self_hosted"]?.GetValue<bool>() ?? false;
        var backendUrl = (node["backend_url"]?.GetValue<string>() ?? string.Empty).Trim().TrimEnd('/');
        var publishableKey = (node["publishable_key"]?.GetValue<string>() ?? string.Empty).Trim();

        if (!string.Equals(service, "nuvio", StringComparison.OrdinalIgnoreCase) || !selfHosted)
        {
            throw new InvalidDataException("Servidor não é uma instância Nuvio self-hosted válida.");
        }
        if (string.IsNullOrWhiteSpace(backendUrl) || string.IsNullOrWhiteSpace(publishableKey))
        {
            throw new InvalidDataException("Discovery sem backend_url ou publishable_key.");
        }

        return new NuvioServerConfig
        {
            BackendUrl = backendUrl,
            PublishableKey = publishableKey,
            TvLoginWebBaseUrl = $"{backendUrl}/tv-login",
            DeviceLoginWebBaseUrl = $"{backendUrl}/link",
            IsCustom = true
        };
    }

    public async Task<DeviceLoginSession> StartDeviceLoginAsync(
        NuvioServerConfig server,
        string deviceName = "Samsung Tizen 9 TV",
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var nonce = GenerateNonce();

        var v2Payload = new JsonObject
        {
            ["p_device_nonce"] = nonce,
            ["p_redirect_base_url"] = string.IsNullOrWhiteSpace(server.DeviceLoginWebBaseUrl)
                ? "https://nuvio.tv/link"
                : server.DeviceLoginWebBaseUrl,
            ["p_device_type"] = "tv",
            ["p_device_name"] = deviceName
        };

        try
        {
            var body = await SendJsonAsync(
                server,
                HttpMethod.Post,
                "/rest/v1/rpc/start_device_login_session",
                v2Payload.ToJsonString(),
                accessToken: null,
                ct).ConfigureAwait(false);

            var obj = FirstObject(body);
            var deviceCode = GetString(obj, "device_code");
            var userCode = GetString(obj, "user_code");
            var verificationUri = GetString(obj, "verification_uri");
            var verificationUriComplete = GetString(obj, "verification_uri_complete");

            if (!string.IsNullOrWhiteSpace(deviceCode) && !string.IsNullOrWhiteSpace(userCode))
            {
                return new DeviceLoginSession
                {
                    DeviceCode = deviceCode,
                    UserCode = userCode,
                    VerificationUri = string.IsNullOrWhiteSpace(verificationUri) ? server.DeviceLoginWebBaseUrl : verificationUri,
                    VerificationUriComplete = string.IsNullOrWhiteSpace(verificationUriComplete) ? server.DeviceLoginWebBaseUrl : verificationUriComplete,
                    DeviceNonce = nonce,
                    ExpiresAt = GetString(obj, "expires_at"),
                    PollIntervalSeconds = Math.Clamp(GetInt(obj, "poll_interval_seconds", 3), 2, 15),
                    Legacy = false
                };
            }
        }
        catch (SupabaseHttpException ex) when (ex.Body.Contains("start_device_login_session", StringComparison.OrdinalIgnoreCase) &&
                                               ex.Body.Contains("could not find the function", StringComparison.OrdinalIgnoreCase))
        {
            // Fall through to legacy start_tv_login_session RPC.
        }

        var legacyPayload = new JsonObject
        {
            ["p_device_nonce"] = nonce,
            ["p_redirect_base_url"] = string.IsNullOrWhiteSpace(server.TvLoginWebBaseUrl)
                ? "https://nuvio.tv/tv-login"
                : server.TvLoginWebBaseUrl,
            ["p_device_name"] = deviceName
        };

        var legacyBody = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/rest/v1/rpc/start_tv_login_session",
            legacyPayload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        var legacyObj = FirstObject(legacyBody);
        var code = GetString(legacyObj, "code");
        var webUrl = GetString(legacyObj, "web_url");
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(webUrl))
        {
            throw new InvalidDataException("Resposta vazia de start_tv_login_session.");
        }

        return new DeviceLoginSession
        {
            DeviceCode = code,
            UserCode = code,
            VerificationUri = server.TvLoginWebBaseUrl,
            VerificationUriComplete = webUrl,
            DeviceNonce = nonce,
            ExpiresAt = GetString(legacyObj, "expires_at"),
            PollIntervalSeconds = Math.Clamp(GetInt(legacyObj, "poll_interval_seconds", 3), 2, 15),
            Legacy = true
        };
    }

    public async Task<(string Status, int? PollIntervalSeconds)> PollTvLoginAsync(
        NuvioServerConfig server,
        string code,
        string deviceNonce,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["p_code"] = code,
            ["p_device_nonce"] = deviceNonce
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/rest/v1/rpc/poll_tv_login_session",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        var obj = FirstObject(body);
        var status = GetString(obj, "status").Trim().ToLowerInvariant();
        int? poll = obj?["poll_interval_seconds"]?.GetValue<int>();
        return (string.IsNullOrEmpty(status) ? "pending" : status, poll);
    }

    public async Task<NuvioAuthSession> ExchangeTvLoginAsync(
        NuvioServerConfig server,
        string code,
        string deviceNonce,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["code"] = code,
            ["device_nonce"] = deviceNonce
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/functions/v1/tv-logins-exchange",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        return ParseAuthTokenResponse(body);
    }

    public async Task<NuvioAuthSession> SignInWithEmailAsync(
        NuvioServerConfig server,
        string email,
        string password,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["email"] = email.Trim(),
            ["password"] = password
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/auth/v1/token?grant_type=password",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        return ParseAuthTokenResponse(body, fallbackEmail: email.Trim());
    }

    public async Task<NuvioAuthSession> RefreshSessionAsync(
        NuvioServerConfig server,
        string refreshToken,
        string? existingEmail = null,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["refresh_token"] = refreshToken
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/auth/v1/token?grant_type=refresh_token",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        return ParseAuthTokenResponse(body, fallbackEmail: existingEmail);
    }

    public async Task<SyncPullResult> PullFullSyncAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int requestedProfileId = 1,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        if (!session.IsAuthenticated)
        {
            throw new InvalidOperationException("Sessão Nuvio não autenticada.");
        }

        var activeSession = session;

        async Task<string> ExecuteAuthed(HttpMethod method, string endpoint, string? jsonBody)
        {
            try
            {
                return await SendJsonAsync(server, method, endpoint, jsonBody, activeSession.AccessToken, ct).ConfigureAwait(false);
            }
            catch (SupabaseHttpException ex) when (IsJwtExpired(ex) && !string.IsNullOrWhiteSpace(activeSession.RefreshToken))
            {
                activeSession = await RefreshSessionAsync(server, activeSession.RefreshToken, activeSession.Email, ct).ConfigureAwait(false);
                return await SendJsonAsync(server, method, endpoint, jsonBody, activeSession.AccessToken, ct).ConfigureAwait(false);
            }
        }

        // 1. Resolve sync owner ID
        string ownerId = activeSession.UserId;
        try
        {
            var ownerBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/get_sync_owner", "{}").ConfigureAwait(false);
            var parsedOwner = JsonSerializer.Deserialize<string>(ownerBody);
            if (!string.IsNullOrWhiteSpace(parsedOwner))
            {
                ownerId = parsedOwner.Trim();
            }
        }
        catch
        {
            // Fall back to own UserId if get_sync_owner fails.
        }

        // 2. Pull profiles (+ resolve avatar_id -> public storage URL matching Nuvio Android AvatarRepository)
        var profiles = new List<NuvioProfile>();
        try
        {
            var profilesBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_profiles", "{}").ConfigureAwait(false);
            if (JsonNode.Parse(profilesBody) is JsonArray arr)
            {
                var rawProfiles = new List<NuvioProfile>();
                foreach (var item in arr.OfType<JsonObject>())
                {
                    int idx = GetInt(item, "profile_index", 1);
                    var rawAvatarId = GetString(item, "avatar_id");
                    var rawAvatarUrl = GetString(item, "avatar_url");
                    rawProfiles.Add(new NuvioProfile
                    {
                        Id = idx,
                        Name = string.IsNullOrWhiteSpace(GetString(item, "name")) ? $"Perfil {idx}" : GetString(item, "name"),
                        AvatarColorHex = string.IsNullOrWhiteSpace(GetString(item, "avatar_color_hex")) ? "#38BDF8" : GetString(item, "avatar_color_hex"),
                        AvatarId = string.IsNullOrWhiteSpace(rawAvatarId) ? null : rawAvatarId.Trim(),
                        AvatarUrl = string.IsNullOrWhiteSpace(rawAvatarUrl) ? null : rawAvatarUrl.Trim(),
                        UsesPrimaryAddons = GetBool(item, "uses_primary_addons", false)
                    });
                }

                // Resolve avatar_id via get_avatar_catalog (and member catalog fallback) when avatar_url is absent
                if (rawProfiles.Any(p => string.IsNullOrWhiteSpace(p.AvatarUrl) && !string.IsNullOrWhiteSpace(p.AvatarId)))
                {
                    var baseAvatarUrl = $"{server.BackendUrl.TrimEnd('/')}/storage/v1/object/public/avatars";
                    var avatarMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    async Task TryMergeCatalogAsync(string rpcPath)
                    {
                        try
                        {
                            var catalogBody = await ExecuteAuthed(HttpMethod.Post, rpcPath, "{}").ConfigureAwait(false);
                            if (JsonNode.Parse(catalogBody) is JsonArray catArr)
                            {
                                foreach (var catItem in catArr.OfType<JsonObject>())
                                {
                                    var cid = GetString(catItem, "id");
                                    var path = GetString(catItem, "storage_path");
                                    if (string.IsNullOrWhiteSpace(path)) path = GetString(catItem, "image_url");
                                    if (string.IsNullOrWhiteSpace(path)) path = GetString(catItem, "url");
                                    path = path.Trim().TrimStart('/');
                                    if (!string.IsNullOrWhiteSpace(cid) && !string.IsNullOrWhiteSpace(path))
                                    {
                                        avatarMap[cid] = path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                                         path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                            ? path
                                            : $"{baseAvatarUrl}/{path}";
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Catalog RPC is optional; keep initials fallback safely.
                        }
                    }

                    await TryMergeCatalogAsync("/rest/v1/rpc/get_avatar_catalog").ConfigureAwait(false);
                    if (rawProfiles.Any(p => string.IsNullOrWhiteSpace(p.AvatarUrl) &&
                                             !string.IsNullOrWhiteSpace(p.AvatarId) &&
                                             !avatarMap.ContainsKey(p.AvatarId)))
                    {
                        await TryMergeCatalogAsync("/rest/v1/rpc/get_member_profile_avatar_catalog").ConfigureAwait(false);
                    }

                    for (int i = 0; i < rawProfiles.Count; i++)
                    {
                        var p = rawProfiles[i];
                        if (string.IsNullOrWhiteSpace(p.AvatarUrl) &&
                            !string.IsNullOrWhiteSpace(p.AvatarId) &&
                            avatarMap.TryGetValue(p.AvatarId, out var resolvedUrl))
                        {
                            rawProfiles[i] = p with { AvatarUrl = resolvedUrl };
                        }
                    }
                }

                profiles.AddRange(rawProfiles);
            }
        }
        catch
        {
            // Keep default profile if profiles RPC fails.
        }

        if (profiles.Count == 0)
        {
            profiles.Add(new NuvioProfile { Id = 1, Name = "Principal" });
        }

        int targetProfileId = requestedProfileId <= 0 ? 1 : requestedProfileId;
        var activeProfile = profiles.FirstOrDefault(p => p.Id == targetProfileId) ?? profiles[0];
        int effectiveAddonProfileId = (activeProfile.Id != 1 && activeProfile.UsesPrimaryAddons) ? 1 : activeProfile.Id;

        // 3. Pull addons for effective profile
        var addonsBody = await ExecuteAuthed(
            HttpMethod.Get,
            $"/rest/v1/addons?user_id=eq.{Uri.EscapeDataString(ownerId)}&profile_id=eq.{effectiveAddonProfileId}&select=*&order=sort_order.asc",
            null).ConfigureAwait(false);

        var addonUrls = new List<string>();
        var addonNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (JsonNode.Parse(addonsBody) is JsonArray addonsArr)
        {
            var sorted = addonsArr
                .OfType<JsonObject>()
                .OrderBy(o => GetInt(o, "sort_order", 0));

            foreach (var row in sorted)
            {
                bool enabled = GetBool(row, "enabled", true);
                var rawUrl = GetString(row, "url");
                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    continue;
                }

                var canonical = StremioAddonClient.CanonicalizeAddonUrl(rawUrl);
                var customName = GetString(row, "name");
                if (!string.IsNullOrWhiteSpace(customName))
                {
                    addonNames[canonical] = customName;
                }

                if (enabled && !addonUrls.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                {
                    addonUrls.Add(canonical);
                }
            }
        }

        // 4. Pull provider credentials (Debrid API keys)
        var credPayload = new JsonObject { ["p_profile_id"] = activeProfile.Id }.ToJsonString();
        string torbox = string.Empty;
        string premiumize = string.Empty;
        string realDebrid = string.Empty;
        try
        {
            var credBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_provider_credentials", credPayload).ConfigureAwait(false);
            if (JsonNode.Parse(credBody) is JsonArray credArr)
            {
                foreach (var row in credArr.OfType<JsonObject>())
                {
                    var provider = GetString(row, "provider").Trim().ToLowerInvariant();
                    var credJson = row["credential_json"] as JsonObject;
                    var apiKey = credJson is null ? string.Empty : GetString(credJson, "api_key").Trim();
                    switch (provider)
                    {
                        case "debrid:torbox":
                            torbox = apiKey;
                            break;
                        case "debrid:premiumize":
                            premiumize = apiKey;
                            break;
                        case "debrid:realdebrid":
                            realDebrid = apiKey;
                            break;
                    }
                }
            }
        }
        catch
        {
            // Continue with synced addons even if provider credentials RPC isn't present.
        }

        // 5. Pull Home catalog order/settings
        var homeCatalogOrder = new List<HomeCatalogOrderEntry>();
        try
        {
            var hcPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id,
                ["p_platform"] = "home_catalog_shared"
            }.ToJsonString();
            var hcBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_home_catalog_settings", hcPayload).ConfigureAwait(false);
            var hcObj = FirstObject(hcBody);
            if (hcObj?["settings_json"]?["items"] is JsonArray hcItems)
            {
                foreach (var item in hcItems.OfType<JsonObject>())
                {
                    if (GetBool(item, "is_collection", false)) continue;
                    var addonId = GetString(item, "addon_id");
                    var cType = GetString(item, "type");
                    var cId = GetString(item, "catalog_id");
                    if (string.IsNullOrWhiteSpace(addonId) || string.IsNullOrWhiteSpace(cId)) continue;
                    homeCatalogOrder.Add(new HomeCatalogOrderEntry
                    {
                        AddonId = addonId,
                        Type = cType,
                        CatalogId = cId,
                        Enabled = GetBool(item, "enabled", true),
                        Order = GetInt(item, "order", 0),
                        CustomTitle = GetString(item, "custom_title")
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }

        // 6. Pull Watch Progress (Continue Watching)
        var watchProgress = new List<WatchProgressEntry>();
        try
        {
            var wpPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id,
                ["p_limit"] = 100
            }.ToJsonString();
            var wpBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_watch_progress", wpPayload).ConfigureAwait(false);
            if (JsonNode.Parse(wpBody) is JsonArray wpArr)
            {
                foreach (var row in wpArr.OfType<JsonObject>())
                {
                    var contentId = GetString(row, "content_id");
                    var contentType = GetString(row, "content_type");
                    var key = GetString(row, "progress_key");
                    if (string.IsNullOrWhiteSpace(contentId)) continue;
                    int? season = row["season"]?.GetValue<int?>();
                    int? episode = row["episode"]?.GetValue<int?>();
                    watchProgress.Add(new WatchProgressEntry
                    {
                        ProgressKey = string.IsNullOrWhiteSpace(key)
                            ? WatchProgressEntry.BuildProgressKey(contentId, season, episode)
                            : key,
                        ContentId = contentId,
                        ContentType = string.IsNullOrWhiteSpace(contentType) ? "movie" : contentType,
                        VideoId = GetString(row, "video_id"),
                        Name = GetString(row, "content_id"),
                        Season = season,
                        Episode = episode,
                        PositionMs = row["position"]?.GetValue<long?>() ?? 0,
                        DurationMs = row["duration"]?.GetValue<long?>() ?? 0,
                        LastWatchedMs = row["last_watched"]?.GetValue<long?>() ?? 0
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }

        // 7. Pull Library items
        var libraryItems = new List<LibraryItem>();
        try
        {
            var libPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id,
                ["p_limit"] = 200,
                ["p_offset"] = 0
            }.ToJsonString();
            var libBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_library", libPayload).ConfigureAwait(false);
            if (JsonNode.Parse(libBody) is JsonArray libArr)
            {
                foreach (var row in libArr.OfType<JsonObject>())
                {
                    var contentId = GetString(row, "content_id");
                    var name = GetString(row, "name");
                    if (string.IsNullOrWhiteSpace(contentId)) continue;
                    var genres = new List<string>();
                    if (row["genres"] is JsonArray ga)
                    {
                        foreach (var g in ga)
                        {
                            var gs = g is JsonValue gv && gv.TryGetValue<string>(out var s) ? s : g?.ToString();
                            if (!string.IsNullOrWhiteSpace(gs)) genres.Add(gs!);
                        }
                    }

                    var ratingVal = row["imdb_rating"]?.GetValue<double?>();
                    libraryItems.Add(new LibraryItem
                    {
                        Id = contentId,
                        Type = string.IsNullOrWhiteSpace(GetString(row, "content_type")) ? "movie" : GetString(row, "content_type"),
                        Name = string.IsNullOrWhiteSpace(name) ? contentId : name,
                        Poster = row["poster"]?.GetValue<string?>(),
                        Background = row["background"]?.GetValue<string?>(),
                        Description = row["description"]?.GetValue<string?>(),
                        ReleaseInfo = row["release_info"]?.GetValue<string?>(),
                        ImdbRating = ratingVal is > 0 ? ratingVal.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : null,
                        Genres = genres,
                        AddonBaseUrl = row["addon_base_url"]?.GetValue<string?>() ?? string.Empty,
                        AddedAtMs = row["added_at"]?.GetValue<long?>() ?? 0
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }

        // 8. Pull Watched items
        var watchedItems = new List<WatchedItemEntry>();
        try
        {
            var wiPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id,
                ["p_page"] = 1,
                ["p_page_size"] = 300
            }.ToJsonString();
            var wiBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_watched_items", wiPayload).ConfigureAwait(false);
            if (JsonNode.Parse(wiBody) is JsonArray wiArr)
            {
                foreach (var row in wiArr.OfType<JsonObject>())
                {
                    var contentId = GetString(row, "content_id");
                    if (string.IsNullOrWhiteSpace(contentId)) continue;
                    watchedItems.Add(new WatchedItemEntry
                    {
                        ContentId = contentId,
                        ContentType = string.IsNullOrWhiteSpace(GetString(row, "content_type")) ? "movie" : GetString(row, "content_type"),
                        Title = GetString(row, "title"),
                        Season = row["season"]?.GetValue<int?>(),
                        Episode = row["episode"]?.GetValue<int?>(),
                        WatchedAtMs = row["watched_at"]?.GetValue<long?>() ?? 0
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }

        // 9. Pull Synced Collections
        var collections = new List<SyncedCollectionSummary>();
        try
        {
            var colPayload = new JsonObject { ["p_profile_id"] = activeProfile.Id }.ToJsonString();
            var colBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_collections", colPayload).ConfigureAwait(false);
            var colBlob = FirstObject(colBody);
            if (colBlob?["collections_json"] is JsonArray colArr)
            {
                foreach (var cObj in colArr.OfType<JsonObject>())
                {
                    var cId = GetString(cObj, "id");
                    var title = GetString(cObj, "title");
                    if (string.IsNullOrWhiteSpace(title)) title = GetString(cObj, "name");
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    var colItems = new List<CatalogItem>();
                    if (cObj["items"] is JsonArray itemArr)
                    {
                        foreach (var it in itemArr.OfType<JsonObject>())
                        {
                            var iid = GetString(it, "id");
                            var iName = GetString(it, "name");
                            if (string.IsNullOrWhiteSpace(iid) || string.IsNullOrWhiteSpace(iName)) continue;
                            colItems.Add(new CatalogItem
                            {
                                Id = iid,
                                Type = string.IsNullOrWhiteSpace(GetString(it, "type")) ? "movie" : GetString(it, "type"),
                                Name = iName,
                                Poster = it["poster"]?.GetValue<string?>(),
                                Background = it["background"]?.GetValue<string?>(),
                                ReleaseInfo = it["releaseInfo"]?.GetValue<string?>() ?? it["release_info"]?.GetValue<string?>()
                            });
                        }
                    }

                    collections.Add(new SyncedCollectionSummary
                    {
                        Id = string.IsNullOrWhiteSpace(cId) ? title : cId,
                        Title = title,
                        Backdrop = cObj["backdropImageUrl"]?.GetValue<string?>() ?? cObj["backdrop"]?.GetValue<string?>(),
                        Items = colItems
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }

        activeSession = activeSession with { EffectiveOwnerId = ownerId };

        return new SyncPullResult
        {
            Session = activeSession,
            EffectiveOwnerId = ownerId,
            EffectiveProfileId = activeProfile.Id,
            Profiles = profiles,
            AddonUrls = addonUrls,
            AddonNames = addonNames,
            DebridKeys = new DebridKeys
            {
                TorboxApiKey = torbox,
                PremiumizeApiKey = premiumize,
                RealDebridApiKey = realDebrid
            },
            HomeCatalogOrder = homeCatalogOrder,
            WatchProgress = watchProgress.OrderByDescending(w => w.LastWatchedMs).ToList(),
            LibraryItems = libraryItems.OrderByDescending(l => l.AddedAtMs).ToList(),
            WatchedItems = watchedItems,
            Collections = collections
        };
    }

    public async Task<NuvioAuthSession> PushWatchProgressAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        WatchProgressEntry entry,
        CancellationToken ct = default)
    {
        var itemObj = new JsonObject
        {
            ["content_id"] = entry.ContentId,
            ["content_type"] = entry.ContentType,
            ["video_id"] = string.IsNullOrWhiteSpace(entry.VideoId) ? entry.ContentId : entry.VideoId,
            ["position"] = entry.PositionMs,
            ["duration"] = entry.DurationMs,
            ["last_watched"] = entry.LastWatchedMs,
            ["progress_key"] = string.IsNullOrWhiteSpace(entry.ProgressKey)
                ? WatchProgressEntry.BuildProgressKey(entry.ContentId, entry.Season, entry.Episode)
                : entry.ProgressKey
        };
        if (entry.Season is > 0) itemObj["season"] = entry.Season.Value;
        if (entry.Episode is > 0) itemObj["episode"] = entry.Episode.Value;

        var payload = new JsonObject
        {
            ["p_entries"] = new JsonArray { itemObj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_watch_progress", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> DeleteWatchProgressAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        string progressKey,
        CancellationToken ct = default)
    {
        var payload = new JsonObject
        {
            ["p_keys"] = new JsonArray { JsonValue.Create(progressKey) },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_delete_watch_progress", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> PushWatchedItemAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        WatchedItemEntry item,
        CancellationToken ct = default)
    {
        var obj = new JsonObject
        {
            ["content_id"] = item.ContentId,
            ["content_type"] = item.ContentType,
            ["title"] = item.Title,
            ["season"] = item.Season is > 0 ? JsonValue.Create(item.Season.Value) : null,
            ["episode"] = item.Episode is > 0 ? JsonValue.Create(item.Episode.Value) : null,
            ["watched_at"] = item.WatchedAtMs
        };

        var payload = new JsonObject
        {
            ["p_items"] = new JsonArray { obj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_watched_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> DeleteWatchedItemsAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        IEnumerable<(string ContentId, int? Season, int? Episode)> keys,
        CancellationToken ct = default)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keysArray = new JsonArray();
        foreach (var (cid, season, episode) in keys)
        {
            if (string.IsNullOrWhiteSpace(cid)) continue;
            var cleanId = cid.Trim();
            int? s = season is > 0 ? season : null;
            int? e = episode is > 0 ? episode : null;
            var dedup = $"{cleanId}|{s?.ToString() ?? ""}|{e?.ToString() ?? ""}";
            if (!seen.Add(dedup)) continue;

            var obj = new JsonObject { ["content_id"] = cleanId };
            if (s.HasValue) obj["season"] = s.Value;
            if (e.HasValue) obj["episode"] = e.Value;
            keysArray.Add(obj);
        }

        if (keysArray.Count == 0) return session;

        var payload = new JsonObject
        {
            ["p_profile_id"] = profileId,
            ["p_keys"] = keysArray
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_delete_watched_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> PushLibraryItemAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        LibraryItem item,
        CancellationToken ct = default)
    {
        float? parsedRating = float.TryParse(
            item.ImdbRating,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var r)
            ? r
            : null;

        var genresArr = new JsonArray();
        foreach (var g in item.Genres)
        {
            genresArr.Add(JsonValue.Create(g));
        }

        var obj = new JsonObject
        {
            ["content_id"] = item.Id,
            ["content_type"] = item.Type,
            ["name"] = item.Name,
            ["poster"] = item.Poster,
            ["poster_shape"] = "POSTER",
            ["background"] = item.Background,
            ["description"] = item.Description,
            ["release_info"] = item.ReleaseInfo,
            ["imdb_rating"] = parsedRating.HasValue ? JsonValue.Create(parsedRating.Value) : null,
            ["genres"] = genresArr,
            ["addon_base_url"] = item.AddonBaseUrl,
            ["added_at"] = item.AddedAtMs,
            ["status"] = null,
            ["status_updated_at"] = null
        };

        var payload = new JsonObject
        {
            ["p_items"] = new JsonArray { obj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_library_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> DeleteLibraryItemAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        string contentId,
        string contentType,
        CancellationToken ct = default)
    {
        var keyObj = new JsonObject
        {
            ["content_id"] = contentId,
            ["content_type"] = contentType
        };

        var payload = new JsonObject
        {
            ["p_keys"] = new JsonArray { keyObj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_delete_library_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    private async Task<(string Body, NuvioAuthSession Session)> ExecuteAuthedWithRefreshAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        HttpMethod method,
        string endpoint,
        string? jsonBody,
        CancellationToken ct)
    {
        EnsureServerConfigured(server);
        try
        {
            var body = await SendJsonAsync(server, method, endpoint, jsonBody, session.AccessToken, ct).ConfigureAwait(false);
            return (body, session);
        }
        catch (SupabaseHttpException ex) when (IsJwtExpired(ex) && !string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            var refreshed = await RefreshSessionAsync(server, session.RefreshToken, session.Email, ct).ConfigureAwait(false);
            refreshed = refreshed with { EffectiveOwnerId = session.EffectiveOwnerId };
            var body = await SendJsonAsync(server, method, endpoint, jsonBody, refreshed.AccessToken, ct).ConfigureAwait(false);
            return (body, refreshed);
        }
    }

    private async Task<string> SendJsonAsync(
        NuvioServerConfig server,
        HttpMethod method,
        string endpoint,
        string? jsonBody,
        string? accessToken,
        CancellationToken ct)
    {
        var url = server.BackendUrl.TrimEnd('/') + endpoint;
        using var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("apikey", server.PublishableKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new SupabaseHttpException(endpoint, resp.StatusCode, body);
        }
        return body;
    }

    private static NuvioAuthSession ParseAuthTokenResponse(string jsonBody, string? fallbackEmail = null)
    {
        var obj = JsonNode.Parse(jsonBody)?.AsObject()
            ?? throw new InvalidDataException("Resposta de token inválida.");

        var accessToken = GetString(obj, "access_token");
        var refreshToken = GetString(obj, "refresh_token");
        var expiresIn = obj["expires_in"]?.GetValue<long?>();
        var userObj = obj["user"] as JsonObject;
        var userId = userObj is not null ? GetString(userObj, "id") : string.Empty;
        var email = userObj is not null ? GetString(userObj, "email") : string.Empty;

        if (string.IsNullOrWhiteSpace(userId) && !string.IsNullOrWhiteSpace(accessToken))
        {
            userId = TryExtractClaimFromJwt(accessToken, "sub") ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(accessToken))
        {
            email = TryExtractClaimFromJwt(accessToken, "email") ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(fallbackEmail))
        {
            email = fallbackEmail;
        }

        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidDataException("Token de acesso ou ID do usuário ausente na resposta.");
        }

        return new NuvioAuthSession
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            UserId = userId,
            Email = email,
            ExpiresAtUtc = expiresIn is > 0 ? DateTimeOffset.UtcNow.AddSeconds(expiresIn.Value) : null
        };
    }

    private static string? TryExtractClaimFromJwt(string jwt, string claim)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            switch (payload.Length % 4)
            {
                case 2: payload += "=="; break;
                case 3: payload += "="; break;
            }
            var bytes = Convert.FromBase64String(payload);
            var obj = JsonNode.Parse(bytes)?.AsObject();
            if (obj is null) return null;
            var val = GetString(obj, claim);
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsJwtExpired(SupabaseHttpException ex)
    {
        if (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            return true;
        }
        var lower = ex.Body.ToLowerInvariant();
        return lower.Contains("jwt expired", StringComparison.Ordinal) ||
               lower.Contains("token is expired", StringComparison.Ordinal) ||
               lower.Contains("invalid jwt", StringComparison.Ordinal);
    }

    private static void EnsureServerConfigured(NuvioServerConfig server)
    {
        if (string.IsNullOrWhiteSpace(server.BackendUrl) || string.IsNullOrWhiteSpace(server.PublishableKey))
        {
            throw new InvalidOperationException("URL ou Publishable Key do Supabase Nuvio não configurada.");
        }
    }

    private static string GenerateNonce()
    {
        var bytes = new byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static JsonObject? FirstObject(string body)
    {
        var node = JsonNode.Parse(body);
        if (node is JsonArray arr)
        {
            return arr.FirstOrDefault() as JsonObject;
        }
        return node as JsonObject;
    }

    private static string GetString(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var val) || val is null)
        {
            return string.Empty;
        }
        return val is JsonValue jv && jv.TryGetValue<string>(out var s) ? s ?? string.Empty : val.ToString();
    }

    private static int GetInt(JsonObject? obj, string key, int fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var val) || val is null)
        {
            return fallback;
        }
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) return i;
            if (int.TryParse(jv.ToString(), out var parsed)) return parsed;
        }
        return fallback;
    }

    private static bool GetBool(JsonObject? obj, string key, bool fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var val) || val is null)
        {
            return fallback;
        }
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

public sealed class SupabaseHttpException : HttpRequestException
{
    public string Endpoint { get; }
    public new HttpStatusCode StatusCode { get; }
    public string Body { get; }

    public SupabaseHttpException(string endpoint, HttpStatusCode statusCode, string body)
        : base($"Supabase request failed ({endpoint}) HTTP {(int)statusCode}: {body}")
    {
        Endpoint = endpoint;
        StatusCode = statusCode;
        Body = body;
    }
}
