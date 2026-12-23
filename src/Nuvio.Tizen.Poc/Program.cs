using System.Runtime.InteropServices;
using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Debrid;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Metadata;
using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Proxy;
using Nuvio.Tizen.Core.Server;
using Nuvio.Tizen.Core.Storage;
using Nuvio.Tizen.Poc.Player;
using Nuvio.Tizen.Poc.Theme;
using Nuvio.Tizen.Poc.UI;
using Tizen.NUI;

namespace Nuvio.Tizen.Poc;

internal sealed class Program : NUIApplication
{
    private readonly Dictionary<string, long> _keyDownTicks = new();

    private LocalStreamProxy? _proxy;
    private LocalStateStore? _store;
    private NuvioSupabaseClient? _supabase;
    private StremioAddonClient? _addons;
    private DirectDebridClient? _debrid;
    private TmdbMetadataClient? _tmdb;
    private YouTubeInnerTubeClient? _youtube;
    private PosterImageCache? _imageCache;
    private LanControlServer? _lanServer;
    private TizenPlayerController? _playerController;
    private PocMainShell? _shell;
    private string _tizenVersion = "9.0+";

    protected override void OnCreate()
    {
        base.OnCreate();

        UiThreadDispatcher.Initialize();
        RegisterCustomFonts();
        _tizenVersion = ReadTizenPlatformVersion();

        var window = Window.Default;
        // Start fully opaque so Tizen launcher / live TV NEVER shows through at startup
        window.SetTransparency(false);
        window.BackgroundColor = NuvioThemeTokens.Background;
        FocusManager.Instance.EnableDefaultAlgorithm(true);
        // Remove Tizen NUI's default blue rectangle focus indicator globally across the entire app
        FocusManager.Instance.FocusIndicator = new global::Tizen.NUI.BaseComponents.View
        {
            Size = new Size(0, 0),
            BackgroundColor = Color.Transparent
        };

        _proxy = new LocalStreamProxy(port: 0);
        _proxy.Start();

        var defaultServer = new NuvioServerConfig
        {
            BackendUrl = NuvioBuildConfig.SupabaseUrl,
            PublishableKey = NuvioBuildConfig.SupabaseAnonKey,
            TvLoginWebBaseUrl = NuvioBuildConfig.TvLoginWebBaseUrl,
            DeviceLoginWebBaseUrl = NuvioBuildConfig.DeviceLoginWebBaseUrl
        };

        var dataDir = string.IsNullOrWhiteSpace(Current.DirectoryInfo.Data)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NuvioTizen")
            : Current.DirectoryInfo.Data;

        NuvioDiagnosticsLog.InitializeCrashPersistence(dataDir);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            NuvioDiagnosticsLog.RecordUnhandledCrash("AppDomain", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            NuvioDiagnosticsLog.RecordUnhandledCrash("TaskScheduler", args.Exception);
            args.SetObserved();
        };

        _store = new LocalStateStore(dataDir, defaultServer);
        _supabase = new NuvioSupabaseClient();
        _addons = new StremioAddonClient();
        _debrid = new DirectDebridClient();
        _tmdb = new TmdbMetadataClient(NuvioBuildConfig.TmdbApiKey);
        _youtube = new YouTubeInnerTubeClient();
        _imageCache = new PosterImageCache();
        _playerController = new TizenPlayerController(window, _proxy);

        var callbacks = new LanControlCallbacks
        {
            GetConfig = () => _shell?.GetLanConfigSnapshot() ?? new LanConfigSnapshot(),
            ConfigureServerAsync = (url, key, tvUrl) =>
                _shell is not null ? _shell.ConfigureServerAsync(url, key, tvUrl) : Task.FromResult<string?>(null),
            StartTvLoginAsync = () =>
                _shell is not null ? _shell.StartTvLoginAsync() : Task.FromResult<DeviceLoginSession?>(null),
            EmailLoginAsync = (email, pwd) =>
                _shell is not null ? _shell.EmailLoginAsync(email, pwd) : Task.FromResult<string?>(null),
            SyncNowAsync = () =>
                _shell is not null ? _shell.SyncNowAsync() : Task.FromResult<string?>(null),
            LogoutAsync = () =>
                _shell is not null ? _shell.LogoutAsync() : Task.CompletedTask,
            AddAddonAsync = url =>
                _shell is not null ? _shell.AddAddonAsync(url) : Task.FromResult<string?>(null),
            RemoveAddonAsync = url =>
                _shell is not null ? _shell.RemoveAddonAsync(url) : Task.CompletedTask,
            SaveDebridKeysAsync = (tb, pm, rd) =>
                _shell is not null ? _shell.SaveDebridKeysAsync(tb, pm, rd) : Task.CompletedTask,
            SearchRequested = query =>
                UiThreadDispatcher.Post(() => _shell?.TriggerRemoteSearch(query))
        };

        _lanServer = new LanControlServer(
            statusProvider: BuildStatusSnapshot,
            onPlayRequested: req => UiThreadDispatcher.Post(() => _shell?.StartStream(req)),
            onCommandRequested: cmd => UiThreadDispatcher.Post(() => _shell?.HandleLanCommand(cmd)),
            port: 8787,
            callbacks: callbacks);
        _lanServer.Start();

        _shell = new PocMainShell(
            window,
            _playerController,
            _proxy,
            _store,
            _supabase,
            _addons,
            _debrid,
            _tmdb,
            _youtube,
            _imageCache,
            _lanServer.BaseUrl,
            _tizenVersion,
            IsRunningOnEmulator());
        _shell.ExitAppRequested += () =>
        {
            Window.Default.Dispose();
            Exit();
        };

        window.InterceptKeyEvent += OnWindowInterceptKeyEvent;
        window.KeyEvent += OnWindowKeyEvent;
        UpdatePlaybackMediaKeyGrabs(window, grab: true);
        _playerController.PlaybackModeChanged += (playing, _) =>
        {
            if (playing) UpdatePlaybackMediaKeyGrabs(window, grab: true);
        };
    }

    protected override void OnPause()
    {
        _playerController?.OnAppPaused();
        _store?.Flush();
        base.OnPause();
    }

    protected override void OnResume()
    {
        base.OnResume();
        _playerController?.OnAppResumed();
    }

    protected override void OnTerminate()
    {
        try
        {
            UpdatePlaybackMediaKeyGrabs(Window.Default, grab: false);
            _shell?.Dispose();
            _playerController?.Dispose();
            _store?.Flush();
            _lanServer?.Dispose();
            _proxy?.Dispose();
            _addons?.Dispose();
            _supabase?.Dispose();
            _debrid?.Dispose();
            _tmdb?.Dispose();
            _youtube?.Dispose();
            _imageCache?.Dispose();
            UiThreadDispatcher.Shutdown();
        }
        finally
        {
            base.OnTerminate();
        }
    }

    private LanStatusResponse BuildStatusSnapshot()
    {
        return new LanStatusResponse
        {
            AppVersion = "0.0.1",
            TizenPlatformVersion = _tizenVersion,
            LanUrl = _lanServer?.BaseUrl ?? string.Empty,
            ProxyBaseUrl = _proxy?.BaseUrl ?? string.Empty,
            BlurEnabled = false,
            LastActionMessage = _shell?.LastActionMessage ?? string.Empty,
            Player = _playerController?.BuildTelemetrySnapshot() ?? new PlayerTelemetrySnapshot(),
            RecentKeys = _shell?.RecentKeys.ToList() ?? new List<RemoteKeyRecord>()
        };
    }

    // Reserva de teclas de mídia por NOME via libecore_wl2.so.1 (ECORE_WL2_WINDOW_KEYGRAB_TOPMOST = 2).
    // Window.GrabKey(int) do NUI traduz por tabela DALi que NÃO mapeia XF86PlayBack do Smart Remote 2021+,
    // fazendo a TV exibir "Não disponível" ao pausar. TOPMOST dispensa privilégio keygrab e só atua com o app no topo.
    // Nunca toca em Volume/Mute.
    [DllImport("libecore_wl2.so.1")]
    private static extern IntPtr ecore_wl2_window_find(uint id);

    [DllImport("libecore_wl2.so.1")]
    private static extern byte ecore_wl2_window_keygrab_set(IntPtr win, string key, int mod, int notMod, int priority, int grabMode);

    [DllImport("libecore_wl2.so.1")]
    private static extern byte ecore_wl2_window_keygrab_unset(IntPtr win, string key, int mod, int notMod);

    private static readonly string[] SamsungMediaKeyNames =
    {
        "XF86AudioPlay", "XF86AudioPause", "XF86AudioPlayPause", "XF86PlayBack",
        "XF86AudioStop", "XF86AudioRewind", "XF86AudioForward",
        "XF86AudioNext", "XF86AudioPrev", "XF86NextChapter", "XF86PreviousChapter"
    };

    private static readonly int[] DaliFallbackMediaKeyCodes = { 172, 173, 174, 175, 176, 177, 178, 180 };

    private static void UpdatePlaybackMediaKeyGrabs(Window window, bool grab)
    {
        const int EcoreWl2KeygrabTopmost = 2;
        try
        {
            var wlWindows = new List<IntPtr>();
            for (uint id = 0; id < 64; id++)
            {
                IntPtr w = ecore_wl2_window_find(id);
                if (w != IntPtr.Zero && !wlWindows.Contains(w))
                {
                    wlWindows.Add(w);
                }
            }

            if (wlWindows.Count == 0)
            {
                throw new InvalidOperationException("nenhuma janela wl2 encontrada");
            }

            int okCount = 0;
            foreach (var keyName in SamsungMediaKeyNames)
            {
                bool any = false;
                foreach (var w in wlWindows)
                {
                    try
                    {
                        byte res = grab
                            ? ecore_wl2_window_keygrab_set(w, keyName, 0, 0, 0, EcoreWl2KeygrabTopmost)
                            : ecore_wl2_window_keygrab_unset(w, keyName, 0, 0);
                        if (res != 0) any = true;
                    }
                    catch { }
                }
                if (any) okCount++;
            }

            NuvioDiagnosticsLog.Write("PLAYER", grab
                ? $"ecore_wl2 keygrab TOPMOST: {okCount}/{SamsungMediaKeyNames.Length} teclas em {wlWindows.Count} janela(s) wl2"
                : $"ecore_wl2 keygrab liberado ({okCount} teclas)");
        }
        catch (Exception ex)
        {
            // Fallback NUI GrabKey com códigos DALi oficiais (nunca usar 170 = XF86Standby)
            int ok = 0;
            foreach (int code in DaliFallbackMediaKeyCodes)
            {
                try
                {
                    bool res = grab
                        ? window.GrabKey(code, Window.KeyGrabMode.Topmost)
                        : window.UngrabKey(code);
                    if (res) ok++;
                }
                catch { }
            }
            NuvioDiagnosticsLog.Write("PLAYER", $"ecore_wl2 indisponível ({ex.Message}); fallback NUI GrabKey={ok}/{DaliFallbackMediaKeyCodes.Length}");
        }
    }

    private static bool IsTvSystemVolumeOrMenuKey(string keyName, string logical, int keyCode)
    {
        if (keyCode is 74 or 75 or 76 or 121 or 122 or 123 or 447 or 448 or 449) return true;
        var combined = $"{keyName}|{logical}";
        return combined.Contains("Volume", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("Mute", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("XF86AudioRaise", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("XF86AudioLower", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("XF86AudioMute", StringComparison.OrdinalIgnoreCase);
    }

    private bool OnWindowInterceptKeyEvent(object source, Window.KeyEventArgs e)
    {
        var key = e.Key;
        var keyName = key.KeyPressedName ?? string.Empty;
        var logical = key.LogicalKey ?? string.Empty;
        int keyCode = key.KeyCode;

        // Volume Up/Down/Mute: NEVER intercept or adjust player/media volume — let Samsung TV OS control
        // the real TV/soundbar hardware volume (0-100) and native TV volume OSD directly.
        if (IsTvSystemVolumeOrMenuKey(keyName, logical, keyCode))
        {
            if (key.State == Key.StateType.Down)
            {
                NuvioDiagnosticsLog.Write("PLAYER", $"Tecla volume repassada para a TV: {keyName}/{logical} (#{keyCode})");
            }
            return false;
        }

        if (_shell is not null && _shell.HandleAmbientKeyIntercept(keyCode, key.State == Key.StateType.Down, key.State == Key.StateType.Up))
        {
            return true;
        }

        if (IsHardwareMediaKey(keyName, logical, keyCode))
        {
            if (key.State == Key.StateType.Down)
            {
                NuvioDiagnosticsLog.Write("PLAYER", $"Tecla mídia interceptada: {keyName}/{logical} (#{keyCode}) playing={_playerController?.IsInPlaybackMode}");
            }
            if (_playerController is { IsInPlaybackMode: true })
            {
                if (key.State == Key.StateType.Down)
                {
                    _shell?.RecordRemoteKey(new RemoteKeyRecord
                    {
                        KeyName = $"{keyName}/{logical} (#{keyCode})",
                        State = "InterceptDown",
                        HeldMs = 0,
                        IsLongPress = false,
                        TimestampUtc = DateTimeOffset.UtcNow
                    });
                    TryHandleHardwareMediaKey(keyName, logical, keyCode);
                }
                else if (key.State == Key.StateType.Up)
                {
                    _shell?.HandlePlaybackSeekKeyUp();
                }
            }
            // Always consume hardware transport keys so Samsung TV OS does not pop up "Não disponível"
            return true;
        }

        return false;
    }


    private void OnWindowKeyEvent(object? sender, Window.KeyEventArgs e)
    {
        var key = e.Key;
        var keyName = key.KeyPressedName ?? "Unknown";
        int keyCode = key.KeyCode;

        if (IsTvSystemVolumeOrMenuKey(keyName, key.LogicalKey ?? string.Empty, keyCode))
        {
            return;
        }

        if (key.State == Key.StateType.Down)
        {
            _keyDownTicks.TryAdd(keyName, Environment.TickCount64);

            if (_shell is not null && _shell.DismissSplashIfVisible())
            {
                return;
            }

            if (_playerController is { IsInPlaybackMode: true })
            {
                if (TryHandleHardwareMediaKey(keyName, key.LogicalKey ?? string.Empty, keyCode))
                {
                    return;
                }

                // PauseOverlay 1-click resume on OK/Enter or dismiss to HUD on arrows (exact Android PauseOverlay.kt)
                if (_shell is { IsPauseOverlayVisible: true })
                {
                    if (keyName is "Return" or "KP_Enter" or "Enter" or "Select")
                    {
                        _shell.HandleMediaPlayPause("play");
                        return;
                    }
                    if (keyName is "Up" or "Down" or "Left" or "Right")
                    {
                        _shell.DismissPauseOverlayToHud();
                        return;
                    }
                }

                if (_shell is { HasActivePlayerOverlay: false })
                {
                    if (keyName == "Left")
                    {
                        _shell.HandlePlaybackQuickSeek(-10_000);
                        return;
                    }
                    if (keyName == "Right")
                    {
                        _shell.HandlePlaybackQuickSeek(10_000);
                        return;
                    }
                }
            }
            return;
        }

        if (key.State != Key.StateType.Up)
        {
            return;
        }

        long heldMs = 0;
        if (_keyDownTicks.Remove(keyName, out var downTicks))
        {
            heldMs = Math.Max(0, Environment.TickCount64 - downTicks);
        }

        _shell?.RecordRemoteKey(new RemoteKeyRecord
        {
            KeyName = $"{keyName} (#{keyCode})",
            State = "Up",
            HeldMs = heldMs,
            IsLongPress = heldMs >= 600,
            TimestampUtc = DateTimeOffset.UtcNow
        });

        if (_shell is not null && _shell.DismissSplashIfVisible())
        {
            return;
        }

        // Back key handling on Samsung Smart Remote
        if (keyName is "XF86Back" or "BackSpace" or "Escape")
        {
            if (_shell is not null && _shell.HandleBackKey())
            {
                return;
            }

            Window.Default.Dispose();
            Exit();
            return;
        }

        // Remote shortcuts when HUD is hidden (matching Android NuvioTV: OK = Play/Pause, Up/Down = Open HUD)
        if (_playerController is { IsInPlaybackMode: true })
        {
            if (keyName is "Left" or "Right")
            {
                _shell?.HandlePlaybackSeekKeyUp();
                return;
            }

            if (_shell is { HasActivePlayerOverlay: false })
            {
                if (keyName is "Return" or "KP_Enter" or "Enter" or "Select")
                {
                    if (_shell.TryTriggerVisibleSkipIntro())
                    {
                        return;
                    }
                    bool willPause = _playerController.IsPlaying;
                    _shell.HandleMediaPlayPause("toggle");
                    if (willPause)
                    {
                        _shell.ShowHudIfPlaying();
                    }
                    return;
                }
                if (keyName is "Up" or "Down")
                {
                    _shell.ShowHudIfPlaying();
                    return;
                }
            }

            switch (keyName)
            {
                case "ColorF0Red":
                    _shell?.OpenAudioShortcut();
                    break;
                case "ColorF1Green":
                case "Captions":
                case "Subtitle":
                    _shell?.OpenSubtitlesShortcut();
                    break;
                case "ColorF2Yellow":
                    _playerController.CycleDisplayMode();
                    break;
                case "Info":
                case "XF86Info":
                case "ColorF3Blue":
                    _shell?.ToggleStreamInfoOverlay();
                    break;
            }
        }
    }

    private static bool IsHardwareMediaKey(string keyName, string logical, int keyCode)
    {
        if (keyCode is 10252 or 415 or 19 or 413 or 417 or 412)
        {
            return true;
        }
        var combined = $"{keyName}|{logical}";
        return combined.Contains("Play", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("Pause", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("MediaStop", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("XF86AudioStop", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("XF86Stop", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("FastForward", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("XF86Forward", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("XF86AudioForward", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("Rewind", StringComparison.OrdinalIgnoreCase);
    }

    private bool TryHandleHardwareMediaKey(string keyName, string logical, int keyCode)
    {
        var combined = $"{keyName}|{logical}";

        // Samsung Smart Remote unified Play/Pause sends "XF86PlayBack" or "MediaPlayPause"
        if (combined.Contains("PlayBack", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("PlayPause", StringComparison.OrdinalIgnoreCase) ||
            keyCode is 10252)
        {
            _shell?.HandleMediaPlayPause("toggle");
            return true;
        }
        if (combined.Contains("Play", StringComparison.OrdinalIgnoreCase) || keyCode is 415)
        {
            _shell?.HandleMediaPlayPause("play");
            return true;
        }
        if (combined.Contains("Pause", StringComparison.OrdinalIgnoreCase) || keyCode is 19)
        {
            _shell?.HandleMediaPlayPause("pause");
            return true;
        }
        if (combined.Contains("Stop", StringComparison.OrdinalIgnoreCase) || keyCode is 413)
        {
            _ = _playerController!.StopAsync();
            return true;
        }
        if (combined.Contains("Forward", StringComparison.OrdinalIgnoreCase) || keyCode is 417)
        {
            _shell?.HandlePlaybackQuickSeek(15_000);
            return true;
        }
        if (combined.Contains("Rewind", StringComparison.OrdinalIgnoreCase) || keyCode is 412)
        {
            _shell?.HandlePlaybackQuickSeek(-15_000);
            return true;
        }
        return false;
    }

    private static void RegisterCustomFonts()
    {
        try
        {
            var fontDir = System.IO.Path.Combine(Current.DirectoryInfo.Resource, "fonts");
            if (Directory.Exists(fontDir))
            {
                FontClient.Instance.AddCustomFontDirectory(fontDir);
            }
        }
        catch
        {
            // Fall back to system default font if custom directory registration fails.
        }
    }

    internal static bool IsRunningOnEmulator()
    {
        try
        {
            var arch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture;
            if (arch is System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.X86)
            {
                return true;
            }

            if (global::Tizen.System.Information.TryGetValue<string>("http://tizen.org/system/model_name", out var model) &&
                !string.IsNullOrWhiteSpace(model) &&
                (model.Contains("emulator", StringComparison.OrdinalIgnoreCase) ||
                 model.Contains("qemu", StringComparison.OrdinalIgnoreCase) ||
                 model.Contains("sdk", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (global::Tizen.System.Information.TryGetValue<string>("http://tizen.org/system/platform.name", out var plat) &&
                !string.IsNullOrWhiteSpace(plat) &&
                plat.Contains("emulator", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch
        {
            // Assume physical Samsung TV on query error.
        }
        return false;
    }

    private static string ReadTizenPlatformVersion()
    {
        try
        {
            if (global::Tizen.System.Information.TryGetValue<string>("http://tizen.org/feature/platform.version", out var version) &&
                !string.IsNullOrWhiteSpace(version))
            {
                return version;
            }
        }
        catch
        {
            // Ignore platform query failure.
        }
        return "9.0";
    }

    private static void Main(string[] args)
    {
        var app = new Program();
        app.Run(args);
    }
}
