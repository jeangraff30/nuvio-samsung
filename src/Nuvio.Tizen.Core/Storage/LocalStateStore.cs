using System.Text.Json;
using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Storage;

/// <summary>
/// Thread-safe JSON persistence for Supabase config, Nuvio session, active profile,
/// installed Stremio addons, and Debrid API keys.
/// </summary>
public sealed class LocalStateStore
{
    public static readonly string[] DefaultAddonUrls =
    {
        "https://v3-cinemeta.strem.io",
        "https://opensubtitles-v3.strem.io"
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly NuvioServerConfig _defaultServerConfig;
    private readonly object _lock = new();
    private readonly object _ioLock = new();
    private AppPersistedState _state;
    private int _deferredSavePending;
    private int _deferredSaveRunning;

    public LocalStateStore(string dataDirectory, NuvioServerConfig? defaultServerConfig = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _filePath = Path.Combine(dataDirectory, "nuvio_state.json");
        _defaultServerConfig = defaultServerConfig ?? new NuvioServerConfig();
        _state = LoadInternal();
    }

    public AppPersistedState Current
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    public AppPersistedState Update(Func<AppPersistedState, AppPersistedState> mutator)
    {
        AppPersistedState next;
        lock (_lock)
        {
            next = NormalizeState(mutator(_state));
            _state = next;
        }
        SaveInternal(next);
        return next;
    }

    /// <summary>
    /// Updates in-memory state immediately (&lt;0.05ms, zero UI-thread I/O) and coalesces
    /// the JSON flash write onto a single background worker. Use for frequent playback checkpoints.
    /// </summary>
    public AppPersistedState UpdateDeferred(Func<AppPersistedState, AppPersistedState> mutator)
    {
        AppPersistedState next;
        lock (_lock)
        {
            next = NormalizeState(mutator(_state));
            _state = next;
        }

        Interlocked.Exchange(ref _deferredSavePending, 1);
        if (Interlocked.CompareExchange(ref _deferredSaveRunning, 1, 0) == 0)
        {
            _ = Task.Run(DrainDeferredSaves);
        }
        return next;
    }

    /// <summary>
    /// Persists any pending deferred state synchronously (safe to call on OnPause / OnTerminate).
    /// </summary>
    public void Flush()
    {
        if (Interlocked.Exchange(ref _deferredSavePending, 0) != 0)
        {
            SaveInternal(Current);
        }
    }

    private void DrainDeferredSaves()
    {
        try
        {
            while (Interlocked.Exchange(ref _deferredSavePending, 0) != 0)
            {
                SaveInternal(Current);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _deferredSaveRunning, 0);
            if (Volatile.Read(ref _deferredSavePending) != 0 &&
                Interlocked.CompareExchange(ref _deferredSaveRunning, 1, 0) == 0)
            {
                _ = Task.Run(DrainDeferredSaves);
            }
        }
    }

    private AppPersistedState LoadInternal()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                var loaded = JsonSerializer.Deserialize<AppPersistedState>(json, JsonOptions);
                if (loaded is not null)
                {
                    return NormalizeState(loaded);
                }
            }
        }
        catch
        {
            // Fall back to defaults if state file is corrupted.
        }

        return NormalizeState(new AppPersistedState());
    }

    private AppPersistedState NormalizeState(AppPersistedState raw)
    {
        var srv = raw.ServerConfig;
        if (string.IsNullOrWhiteSpace(srv.BackendUrl) && !string.IsNullOrWhiteSpace(_defaultServerConfig.BackendUrl))
        {
            srv = _defaultServerConfig;
        }
        else if (!srv.IsCustom &&
                 string.IsNullOrWhiteSpace(srv.PublishableKey) &&
                 !string.IsNullOrWhiteSpace(_defaultServerConfig.PublishableKey))
        {
            srv = srv with
            {
                BackendUrl = string.IsNullOrWhiteSpace(srv.BackendUrl) ? _defaultServerConfig.BackendUrl : srv.BackendUrl,
                PublishableKey = _defaultServerConfig.PublishableKey,
                TvLoginWebBaseUrl = string.IsNullOrWhiteSpace(srv.TvLoginWebBaseUrl)
                    ? _defaultServerConfig.TvLoginWebBaseUrl
                    : srv.TvLoginWebBaseUrl,
                DeviceLoginWebBaseUrl = string.IsNullOrWhiteSpace(srv.DeviceLoginWebBaseUrl)
                    ? _defaultServerConfig.DeviceLoginWebBaseUrl
                    : srv.DeviceLoginWebBaseUrl
            };
        }

        var addons = raw.AddonUrls
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(StremioAddonClient.CanonicalizeAddonUrl)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (addons.Count == 0)
        {
            addons.AddRange(DefaultAddonUrls);
        }

        var profiles = raw.Profiles.Count > 0
            ? raw.Profiles
            : new List<NuvioProfile> { new() { Id = 1, Name = "Principal" } };

        return raw with
        {
            ServerConfig = srv,
            AddonUrls = addons,
            Profiles = profiles,
            ActiveProfileId = raw.ActiveProfileId <= 0 ? 1 : raw.ActiveProfileId,
            AddonNames = new Dictionary<string, string>(raw.AddonNames ?? new(), StringComparer.OrdinalIgnoreCase),
            WatchProgress = raw.WatchProgress ?? new(),
            LibraryItems = raw.LibraryItems ?? new(),
            WatchedItems = raw.WatchedItems ?? new(),
            HomeCatalogOrder = raw.HomeCatalogOrder ?? new(),
            Collections = raw.Collections ?? new(),
            Settings = raw.Settings ?? new()
        };
    }

    private void SaveInternal(AppPersistedState state)
    {
        lock (_ioLock)
        {
            try
            {
                var tmp = _filePath + ".tmp";
                var json = JsonSerializer.Serialize(state, JsonOptions);
                File.WriteAllText(tmp, json);
                File.Move(tmp, _filePath, overwrite: true);
            }
            catch
            {
                // Ignore transient storage write failures.
            }
        }
    }
}
