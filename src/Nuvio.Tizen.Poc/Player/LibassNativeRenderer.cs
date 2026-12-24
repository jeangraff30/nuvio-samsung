using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Nuvio.Tizen.Core.Diagnostics;
using Tizen.Applications;

namespace Nuvio.Tizen.Poc.Player;

public readonly record struct LibassBandResult(
    int X,
    int Y,
    int Width,
    int Height,
    byte[] RgbaBytes,
    int ByteCount);

public readonly record struct LibassTimingWindow(
    long MaxActiveEndMs,
    long MinActiveEndMs,
    long NextStartMs,
    int ActiveCount);

public readonly record struct LibassFrameResult(
    bool Changed,
    bool HasImage,
    int CanvasWidth,
    int CanvasHeight,
    LibassBandResult? Band0,
    LibassBandResult? Band1,
    double RenderMs,
    long TargetPtsMs = 0,
    long MaxActiveEndMs = -1,
    long MinActiveEndMs = -1,
    long NextEventStartMs = -1,
    double AssMs = 0,
    double BlendMs = 0)
{
    public bool IsLargeTypesetting =>
        HasImage &&
        Band1 is null &&
        Band0 is { } b &&
        CanvasHeight > 0 &&
        b.Height >= (CanvasHeight * 28 / 100);

    public int TotalByteCount => (Band0?.ByteCount ?? 0) + (Band1?.ByteCount ?? 0);
}

/// <summary>
/// Bridge P/Invoke para libnuvio_ass.so (libass + FreeType + HarfBuzz + FriBidi estáticos em ARMv7 + NEON).
/// Mantém 2 contextos nativos independentes (Primário + Auxiliar com RGBA sob demanda) para renderização
/// paralela em 2 núcleos ARM durante cenas pesadas de rolagem/typesetting, fila lock-free de chunks MKV,
/// pool limitado de buffers RGBA (zero GC / zero aliasing) e janela exata de eventos para descarte em cortes de cena.
/// </summary>
public sealed class LibassNativeRenderer : IDisposable
{
    public const int DefaultCanvasWidth = 1920;
    public const int DefaultCanvasHeight = 1080;
    public const int LightCanvasWidth = 1280;
    public const int LightCanvasHeight = 720;

    private const int MaxBandBufferBytes = DefaultCanvasWidth * DefaultCanvasHeight * 4;
    private const string NativeLib = "nuvio_ass";
    private const string NativeLibFileName = "libnuvio_ass.so";
    private static IntPtr _preloadedLibHandle = IntPtr.Zero;
    private static bool _resolverRegistered;

    private readonly record struct PendingAssChunk(string RawText, long StartMs, long DurationMs, bool IsRawMkv);

    private sealed class WorkerSlot
    {
        public readonly object Sync = new();
        public readonly ConcurrentQueue<PendingAssChunk> PendingChunks = new();
        public readonly List<PendingAssChunk> DeferredChunks = new();
        public readonly int[] RectsScratch = new int[8];
        public IntPtr Handle = IntPtr.Zero;
        public long DeferredBytes;
        public int LiveReadOrder;
        public int CanvasWidth;
        public int CanvasHeight;
    }

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_version();

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nuvio_ass_create(int width, int height);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nuvio_ass_create_ex(int width, int height, int glyphCache, int bitmapCacheMb, int lazyRgba);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_destroy(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_set_frame_size(IntPtr handle, int width, int height);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_set_storage_size(IntPtr handle, int videoW, int videoH);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_set_default_font(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string fontPath);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_add_font(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name,
        byte[] data,
        int dataSize);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_commit_fonts(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_clear_track(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_load_full_script(IntPtr handle, byte[] data, int dataSize);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_load_header(IntPtr handle, byte[] codecPrivate, int dataSize);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_process_chunk(
        IntPtr handle,
        byte[] chunk,
        int chunkSize,
        long startMs,
        long durationMs);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_flush_events(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_get_timing_window(
        IntPtr handle,
        long timeMs,
        out long outMaxActiveEndMs,
        out long outMinActiveEndMs,
        out long outNextStartMs,
        out int outActiveCount);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_get_last_render_us(
        IntPtr handle,
        out int outAssUs,
        out int outBlendUs);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_render_bands(
        IntPtr handle,
        long timeMs,
        out int outChanged,
        out int outBandCount,
        [Out] int[] outRects8);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_copy_band_rgba(IntPtr handle, int bandIndex, byte[] dst, int dstCapacity);

    private const int MaxDeferredChunks = 24_000;
    private const long MaxDeferredBytes = 8L * 1024 * 1024;

    private readonly WorkerSlot _primary = new();
    private readonly WorkerSlot _aux = new();
    private readonly object _fontKeyLock = new();
    private readonly HashSet<string> _loadedEmbeddedFontKeys = new(StringComparer.OrdinalIgnoreCase);
    private volatile ArrayPool<byte> _rgbaPool = CreateRgbaPool();
    private volatile bool _isLiveEmbeddedMode;
    private volatile bool _hasLoadedTrack;
    private volatile bool _disposed;

    public bool IsAvailable { get; private set; }
    public bool IsDualWorkerAvailable => IsAvailable && _aux.Handle != IntPtr.Zero;
    public bool IsActiveTrackLoaded => IsAvailable && _hasLoadedTrack;
    public bool IsLiveEmbeddedMode => _isLiveEmbeddedMode;
    public int MaxCanvasWidth { get; }
    public int MaxCanvasHeight { get; }
    public int CanvasWidth { get; private set; }
    public int CanvasHeight { get; private set; }

    public LibassNativeRenderer(int canvasWidth = DefaultCanvasWidth, int canvasHeight = DefaultCanvasHeight)
    {
        MaxCanvasWidth = canvasWidth;
        MaxCanvasHeight = canvasHeight;
        CanvasWidth = canvasWidth;
        CanvasHeight = canvasHeight;
        _primary.CanvasWidth = canvasWidth;
        _primary.CanvasHeight = canvasHeight;
        _aux.CanvasWidth = canvasWidth;
        _aux.CanvasHeight = canvasHeight;
        TryInitialize();
    }

    private static ArrayPool<byte> CreateRgbaPool() =>
        ArrayPool<byte>.Create(maxArrayLength: MaxBandBufferBytes, maxArraysPerBucket: 6);

    private void TryInitialize()
    {
        try
        {
            TryPreloadNativeLibrary();
            int ver = nuvio_ass_version();
            _primary.Handle = nuvio_ass_create_ex(CanvasWidth, CanvasHeight, glyphCache: 4096, bitmapCacheMb: 32, lazyRgba: 0);
            if (_primary.Handle == IntPtr.Zero)
            {
                NuvioDiagnosticsLog.Write("SUB", "libnuvio_ass.so carregou mas nuvio_ass_create_ex retornou nulo");
                return;
            }

            // Contexto auxiliar (2º núcleo ARM): RGBA alocado sob demanda e liberado no ClearTrack
            _aux.Handle = nuvio_ass_create_ex(CanvasWidth, CanvasHeight, glyphCache: 2048, bitmapCacheMb: 16, lazyRgba: 1);

            IsAvailable = true;
            RegisterBundledFonts();
            NuvioDiagnosticsLog.Write("SUB", $"libass nativo pronto (versão=0x{ver:X}, canvas={CanvasWidth}x{CanvasHeight}, dual={_aux.Handle != IntPtr.Zero})");
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            NuvioDiagnosticsLog.Write("SUB", $"libass nativo indisponível ({ex.GetType().Name}: {ex.Message}) — fallback TextLabel NUI");
        }
    }

    private static void TryPreloadNativeLibrary()
    {
        try
        {
            if (!_resolverRegistered)
            {
                _resolverRegistered = true;
                NativeLibrary.SetDllImportResolver(typeof(LibassNativeRenderer).Assembly, (name, _, _) =>
                {
                    if ((name == NativeLib || name == NativeLibFileName) && _preloadedLibHandle != IntPtr.Zero)
                    {
                        return _preloadedLibHandle;
                    }
                    return IntPtr.Zero;
                });
            }

            if (_preloadedLibHandle != IntPtr.Zero) return;

            var exeDir = AppContext.BaseDirectory;
            var candidates = new List<string>
            {
                System.IO.Path.Combine(exeDir, NativeLibFileName),
                System.IO.Path.Combine(exeDir, "lib", NativeLibFileName),
                System.IO.Path.GetFullPath(System.IO.Path.Combine(exeDir, "..", "lib", NativeLibFileName))
            };

            var resDir = Application.Current?.DirectoryInfo?.Resource;
            if (!string.IsNullOrWhiteSpace(resDir))
            {
                candidates.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(resDir, "..", "lib", NativeLibFileName)));
                candidates.Add(System.IO.Path.GetFullPath(System.IO.Path.Combine(resDir, "..", "bin", NativeLibFileName)));
            }

            foreach (var path in candidates.Distinct(StringComparer.Ordinal))
            {
                if (!System.IO.File.Exists(path)) continue;
                try
                {
                    _preloadedLibHandle = NativeLibrary.Load(path);
                    NuvioDiagnosticsLog.Write("SUB", $"libnuvio_ass.so carregada de: {path}");
                    return;
                }
                catch (Exception ex)
                {
                    NuvioDiagnosticsLog.Write("SUB", $"Falha ao carregar {path}: {ex.Message}");
                }
            }
        }
        catch { }
    }

    private void RegisterBundledFonts()
    {
        if (!IsAvailable || _primary.Handle == IntPtr.Zero) return;
        try
        {
            int count = 0;
            string? staticDefaultFontPath = null;
            string? fallbackDefaultFontPath = null;

            var resDir = Application.Current?.DirectoryInfo?.Resource;
            if (!string.IsNullOrWhiteSpace(resDir))
            {
                var fontDir = System.IO.Path.Combine(resDir, "fonts");
                if (System.IO.Directory.Exists(fontDir))
                {
                    foreach (var path in System.IO.Directory.EnumerateFiles(fontDir))
                    {
                        if (!TryRegisterFontFile(path)) continue;
                        count++;
                        var fn = System.IO.Path.GetFileName(path);
                        if (!fn.Contains("variable", StringComparison.OrdinalIgnoreCase))
                        {
                            staticDefaultFontPath ??= path;
                        }
                        fallbackDefaultFontPath ??= path;
                    }
                }
            }

            var sysFontDirs = new[] { "/usr/share/fonts", "/usr/share/fallback_fonts" };
            var preferredExactPrefixes = new[]
            {
                "SamsungOne-500", "SamsungOne-600", "SamsungOne-400", "SamsungOne-700",
                "SamsungOneUI-500", "SamsungOneUI-600", "SamsungOneUI-400", "SamsungOneUI-700",
                "SamsungOneLatin", "SamsungSharpSans",
                "Roboto-Medium", "Roboto-Regular", "Roboto-Bold",
                "NotoSans-Medium", "NotoSans-Regular", "NotoSans-Bold",
                "DejaVuSans.ttf", "DejaVuSans-Bold.ttf",
                "LiberationSans-Regular", "LiberationSans-Bold"
            };
            var blockedTokens = new[]
            {
                "fallback", "variable", "emoji", "symbol", "icon", "dingbat",
                "cjk", "arabic", "hebrew", "thai", "indic", "devanagari",
                "bengali", "tamil", "telugu", "myanmar", "khmer", "lao",
                "georgian", "armenian", "ethiopic", "mono", "italic", "oblique",
                "thin", "light", "-100", "-200", "-300"
            };

            var foundSystemFonts = new List<(int Priority, string Path)>();
            foreach (var dir in sysFontDirs)
            {
                if (!System.IO.Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try
                {
                    files = System.IO.Directory.EnumerateFiles(dir, "*.*", System.IO.SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var path in files)
                {
                    var fn = System.IO.Path.GetFileName(path);
                    bool blocked = false;
                    foreach (var bad in blockedTokens)
                    {
                        if (fn.Contains(bad, StringComparison.OrdinalIgnoreCase))
                        {
                            blocked = true;
                            break;
                        }
                    }
                    if (blocked) continue;

                    for (int p = 0; p < preferredExactPrefixes.Length; p++)
                    {
                        if (fn.StartsWith(preferredExactPrefixes[p], StringComparison.OrdinalIgnoreCase))
                        {
                            foundSystemFonts.Add((p, path));
                            break;
                        }
                    }
                }
            }

            foundSystemFonts.Sort((a, b) => a.Priority.CompareTo(b.Priority));
            int sysCount = 0;
            foreach (var (_, path) in foundSystemFonts)
            {
                if (sysCount >= 12) break;
                if (!TryRegisterFontFile(path)) continue;
                count++;
                sysCount++;
                staticDefaultFontPath ??= path;
            }

            // 3. Fontes suplementares de fallback (símbolos ♪ ♥ ★, pontuação/CJK) registradas DEPOIS
            // das fontes Latinas — NUNCA viram default_font, apenas impedem "quadradinhos" (.notdef)!
            var fallbackTokens = new[]
            {
                "notosanssymbols", "symbols", "samsungonecjk", "notosanscjk",
                "droidsansfallback", "fallback", "dejavusans"
            };
            var fallbackBlocked = new[] { "variable", "color", "emoji" };
            int extraFallbackCount = 0;
            var addedFallbackPaths = new HashSet<string>(foundSystemFonts.Select(x => x.Path), StringComparer.OrdinalIgnoreCase);

            foreach (var dir in sysFontDirs)
            {
                if (extraFallbackCount >= 6 || !System.IO.Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try
                {
                    files = System.IO.Directory.EnumerateFiles(dir, "*.*", System.IO.SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var path in files)
                {
                    if (extraFallbackCount >= 6) break;
                    if (!addedFallbackPaths.Add(path)) continue;
                    var fn = System.IO.Path.GetFileName(path);

                    bool isBlocked = false;
                    foreach (var bad in fallbackBlocked)
                    {
                        if (fn.Contains(bad, StringComparison.OrdinalIgnoreCase))
                        {
                            isBlocked = true;
                            break;
                        }
                    }
                    if (isBlocked) continue;

                    bool matchesFallback = false;
                    foreach (var tok in fallbackTokens)
                    {
                        if (fn.Contains(tok, StringComparison.OrdinalIgnoreCase))
                        {
                            matchesFallback = true;
                            break;
                        }
                    }
                    if (!matchesFallback) continue;

                    if (TryRegisterFontFile(path, maxBytes: 18 * 1024 * 1024))
                    {
                        count++;
                        extraFallbackCount++;
                    }
                }
            }

            string? chosenDefault = staticDefaultFontPath ?? fallbackDefaultFontPath;
            if (!string.IsNullOrWhiteSpace(chosenDefault))
            {
                nuvio_ass_set_default_font(_primary.Handle, chosenDefault!);
                if (_aux.Handle != IntPtr.Zero)
                {
                    nuvio_ass_set_default_font(_aux.Handle, chosenDefault!);
                }
                NuvioDiagnosticsLog.Write("SUB", $"libass registrou {count} fonte(s) padrão ({extraFallbackCount} fallback símbolos/CJK, default={System.IO.Path.GetFileName(chosenDefault)})");
            }
            else if (count > 0)
            {
                nuvio_ass_commit_fonts(_primary.Handle);
                if (_aux.Handle != IntPtr.Zero)
                {
                    nuvio_ass_commit_fonts(_aux.Handle);
                }
            }
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SUB", $"Aviso ao registrar fontes padrão no libass: {ex.Message}");
        }
    }

    private bool TryRegisterFontFile(string path, int maxBytes = 6 * 1024 * 1024)
    {
        try
        {
            var ext = System.IO.Path.GetExtension(path);
            if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var info = new System.IO.FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > maxBytes) return false;
            var bytes = System.IO.File.ReadAllBytes(path);
            if (bytes.Length == 0) return false;
            var name = System.IO.Path.GetFileName(path);
            bool ok = nuvio_ass_add_font(_primary.Handle, name, bytes, bytes.Length) != 0;
            if (ok && _aux.Handle != IntPtr.Zero)
            {
                nuvio_ass_add_font(_aux.Handle, name, bytes, bytes.Length);
            }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public static bool LooksLikeAssOrSsaScript(string? content, string? urlOrCodec = null)
    {
        if (!string.IsNullOrWhiteSpace(urlOrCodec))
        {
            if (urlOrCodec.Contains(".ass", StringComparison.OrdinalIgnoreCase) ||
                urlOrCodec.Contains(".ssa", StringComparison.OrdinalIgnoreCase) ||
                urlOrCodec.Contains("S_TEXT/ASS", StringComparison.OrdinalIgnoreCase) ||
                urlOrCodec.Contains("S_TEXT/SSA", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(content)) return false;
        return content.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
               content.Contains("[V4+ Styles]", StringComparison.OrdinalIgnoreCase) ||
               content.Contains("[V4 Styles]", StringComparison.OrdinalIgnoreCase);
    }

    public bool SetActiveCanvasSize(int width, int height)
    {
        if (!IsAvailable) return false;
        width = Math.Clamp(width, 320, MaxCanvasWidth);
        height = Math.Clamp(height, 180, MaxCanvasHeight);

        bool ok0 = false;
        lock (_primary.Sync)
        {
            if (_primary.Handle != IntPtr.Zero)
            {
                if (_primary.CanvasWidth == width && _primary.CanvasHeight == height)
                {
                    ok0 = true;
                }
                else
                {
                    try
                    {
                        if (nuvio_ass_set_frame_size(_primary.Handle, width, height) != 0)
                        {
                            _primary.CanvasWidth = width;
                            _primary.CanvasHeight = height;
                            ok0 = true;
                        }
                    }
                    catch { }
                }
            }
        }

        if (_aux.Handle != IntPtr.Zero)
        {
            lock (_aux.Sync)
            {
                if (_aux.Handle != IntPtr.Zero && (_aux.CanvasWidth != width || _aux.CanvasHeight != height))
                {
                    try
                    {
                        if (nuvio_ass_set_frame_size(_aux.Handle, width, height) != 0)
                        {
                            _aux.CanvasWidth = width;
                            _aux.CanvasHeight = height;
                        }
                    }
                    catch { }
                }
            }
        }

        if (ok0)
        {
            CanvasWidth = width;
            CanvasHeight = height;
        }
        return ok0;
    }

    public bool LoadExternalAssScript(string rawAssText)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(rawAssText)) return false;
        var bytes = Encoding.UTF8.GetBytes(rawAssText);

        bool ok;
        lock (_primary.Sync)
        {
            DrainPendingChunksUnsafe(_primary, discard: true);
            if (_primary.Handle == IntPtr.Zero) return false;
            try
            {
                ResetSlotCanvasUnsafe(_primary);
                ok = nuvio_ass_load_full_script(_primary.Handle, bytes, bytes.Length) != 0;
                _primary.LiveReadOrder = 0;
            }
            catch (Exception ex)
            {
                _hasLoadedTrack = false;
                NuvioDiagnosticsLog.Write("SUB", $"libass erro ao carregar script externo: {ex.Message}");
                return false;
            }
        }

        if (_aux.Handle != IntPtr.Zero)
        {
            lock (_aux.Sync)
            {
                DrainPendingChunksUnsafe(_aux, discard: true);
                if (_aux.Handle != IntPtr.Zero)
                {
                    try
                    {
                        ResetSlotCanvasUnsafe(_aux);
                        if (ok) nuvio_ass_load_full_script(_aux.Handle, bytes, bytes.Length);
                        else nuvio_ass_clear_track(_aux.Handle);
                        _aux.LiveReadOrder = 0;
                    }
                    catch { }
                }
            }
        }

        CanvasWidth = MaxCanvasWidth;
        CanvasHeight = MaxCanvasHeight;
        _hasLoadedTrack = ok;
        _isLiveEmbeddedMode = false;
        NuvioDiagnosticsLog.Write("SUB", $"libass script externo carregado={_hasLoadedTrack} ({bytes.Length} bytes)");
        return ok;
    }

    public bool LoadEmbeddedAssHeader(string codecPrivate)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(codecPrivate)) return false;
        var bytes = Encoding.UTF8.GetBytes(codecPrivate);

        bool ok;
        lock (_primary.Sync)
        {
            DrainPendingChunksUnsafe(_primary, discard: true);
            if (_primary.Handle == IntPtr.Zero) return false;
            try
            {
                ResetSlotCanvasUnsafe(_primary);
                ok = nuvio_ass_load_header(_primary.Handle, bytes, bytes.Length) != 0;
                _primary.LiveReadOrder = 0;
            }
            catch (Exception ex)
            {
                _hasLoadedTrack = false;
                _isLiveEmbeddedMode = false;
                NuvioDiagnosticsLog.Write("SUB", $"libass erro ao carregar CodecPrivate: {ex.Message}");
                return false;
            }
        }

        if (_aux.Handle != IntPtr.Zero)
        {
            lock (_aux.Sync)
            {
                DrainPendingChunksUnsafe(_aux, discard: true);
                if (_aux.Handle != IntPtr.Zero)
                {
                    try
                    {
                        ResetSlotCanvasUnsafe(_aux);
                        if (ok) nuvio_ass_load_header(_aux.Handle, bytes, bytes.Length);
                        else nuvio_ass_clear_track(_aux.Handle);
                        _aux.LiveReadOrder = 0;
                    }
                    catch { }
                }
            }
        }

        CanvasWidth = MaxCanvasWidth;
        CanvasHeight = MaxCanvasHeight;
        _hasLoadedTrack = ok;
        _isLiveEmbeddedMode = ok;
        NuvioDiagnosticsLog.Write("SUB", $"libass CodecPrivate MKV carregado={_hasLoadedTrack} ({bytes.Length} bytes)");
        return ok;
    }

    public void SetVideoStorageSize(int videoWidth, int videoHeight)
    {
        if (videoWidth < 2 || videoHeight < 2 || !IsAvailable) return;
        lock (_primary.Sync)
        {
            if (_primary.Handle != IntPtr.Zero)
            {
                try { nuvio_ass_set_storage_size(_primary.Handle, videoWidth, videoHeight); } catch { }
            }
        }
        if (_aux.Handle != IntPtr.Zero)
        {
            lock (_aux.Sync)
            {
                if (_aux.Handle != IntPtr.Zero)
                {
                    try { nuvio_ass_set_storage_size(_aux.Handle, videoWidth, videoHeight); } catch { }
                }
            }
        }
    }

    public bool AddEmbeddedFont(string fileName, byte[] fontBytes, bool commitImmediately = false)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(fileName) || fontBytes is null || fontBytes.Length == 0 || fontBytes.Length > 8 * 1024 * 1024)
        {
            return false;
        }

        var trimmed = fileName.Trim();
        lock (_fontKeyLock)
        {
            string key = $"{trimmed}:{fontBytes.Length}";
            if (!_loadedEmbeddedFontKeys.Add(key))
            {
                return false;
            }
        }

        bool ok = false;
        lock (_primary.Sync)
        {
            if (_primary.Handle != IntPtr.Zero)
            {
                try
                {
                    ok = nuvio_ass_add_font(_primary.Handle, trimmed, fontBytes, fontBytes.Length) != 0;
                    if (ok && commitImmediately) nuvio_ass_commit_fonts(_primary.Handle);
                }
                catch { }
            }
        }

        if (ok && _aux.Handle != IntPtr.Zero)
        {
            lock (_aux.Sync)
            {
                if (_aux.Handle != IntPtr.Zero)
                {
                    try
                    {
                        nuvio_ass_add_font(_aux.Handle, trimmed, fontBytes, fontBytes.Length);
                        if (commitImmediately) nuvio_ass_commit_fonts(_aux.Handle);
                    }
                    catch { }
                }
            }
        }

        return ok;
    }

    public void CommitFonts()
    {
        if (!IsAvailable) return;
        lock (_primary.Sync)
        {
            if (_primary.Handle != IntPtr.Zero)
            {
                try { nuvio_ass_commit_fonts(_primary.Handle); } catch { }
            }
        }
        if (_aux.Handle != IntPtr.Zero)
        {
            lock (_aux.Sync)
            {
                if (_aux.Handle != IntPtr.Zero)
                {
                    try { nuvio_ass_commit_fonts(_aux.Handle); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Enfileira chunk MKV S_TEXT/ASS sem lock (O(1)) nos dois contextos paralelos para nunca travar o LocalStreamProxy.
    /// </summary>
    public void ProcessRawMkvAssChunk(string rawMkvChunk, long startMs, long durationMs)
    {
        if (!IsAvailable || !_hasLoadedTrack || !_isLiveEmbeddedMode || string.IsNullOrWhiteSpace(rawMkvChunk))
        {
            return;
        }
        var item = new PendingAssChunk(rawMkvChunk, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000, IsRawMkv: true);
        _primary.PendingChunks.Enqueue(item);
        if (_aux.Handle != IntPtr.Zero)
        {
            _aux.PendingChunks.Enqueue(item);
        }
    }

    public void ProcessLiveSubtitleChunk(string rawText, long startMs, long durationMs)
    {
        if (!IsAvailable || !_hasLoadedTrack || !_isLiveEmbeddedMode || string.IsNullOrWhiteSpace(rawText))
        {
            return;
        }
        var item = new PendingAssChunk(rawText, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000, IsRawMkv: false);
        _primary.PendingChunks.Enqueue(item);
        if (_aux.Handle != IntPtr.Zero)
        {
            _aux.PendingChunks.Enqueue(item);
        }
    }

    public void FlushLiveEvents()
    {
        FlushSlotLiveEvents(_primary);
        if (_aux.Handle != IntPtr.Zero)
        {
            FlushSlotLiveEvents(_aux);
        }
    }

    private void FlushSlotLiveEvents(WorkerSlot slot)
    {
        lock (slot.Sync)
        {
            DrainPendingChunksUnsafe(slot, discard: true);
            if (!IsAvailable || slot.Handle == IntPtr.Zero || !_hasLoadedTrack || !_isLiveEmbeddedMode)
            {
                return;
            }
            try { nuvio_ass_flush_events(slot.Handle); } catch { }
        }
    }

    public void ClearTrack()
    {
        _hasLoadedTrack = false;
        _isLiveEmbeddedMode = false;
        ClearSlotTrack(_primary);
        if (_aux.Handle != IntPtr.Zero)
        {
            ClearSlotTrack(_aux);
        }
        CanvasWidth = MaxCanvasWidth;
        CanvasHeight = MaxCanvasHeight;
        // Recria pool para liberar arrays grandes de cenas full-screen assim que sair do player/faixa
        _rgbaPool = CreateRgbaPool();
    }

    private void ClearSlotTrack(WorkerSlot slot)
    {
        lock (slot.Sync)
        {
            DrainPendingChunksUnsafe(slot, discard: true);
            slot.LiveReadOrder = 0;
            if (!IsAvailable || slot.Handle == IntPtr.Zero) return;
            try
            {
                nuvio_ass_clear_track(slot.Handle);
                ResetSlotCanvasUnsafe(slot);
            }
            catch { }
        }
    }

    private void ResetSlotCanvasUnsafe(WorkerSlot slot)
    {
        if (slot.CanvasWidth == MaxCanvasWidth && slot.CanvasHeight == MaxCanvasHeight) return;
        try
        {
            if (nuvio_ass_set_frame_size(slot.Handle, MaxCanvasWidth, MaxCanvasHeight) != 0)
            {
                slot.CanvasWidth = MaxCanvasWidth;
                slot.CanvasHeight = MaxCanvasHeight;
            }
        }
        catch { }
    }

    /// <summary>
    /// Consulta rápida (&lt;0,05 ms, sem rasterizar) dos limites de eventos ativos e do próximo evento futuro.
    /// Usada pelo agendador de lookahead para pré-renderizar cortes de cena antes de acontecerem.
    /// </summary>
    public LibassTimingWindow PeekTimingWindow(long timeMs)
    {
        if (!IsAvailable || !_hasLoadedTrack) return new LibassTimingWindow(-1, -1, -1, 0);
        // Usa TryEnter no _primary; se _primary estiver ocupado rasterizando, consulta _aux sem bloquear!
        if (Monitor.TryEnter(_primary.Sync))
        {
            try
            {
                return QuerySlotTimingUnsafe(_primary, timeMs);
            }
            finally
            {
                Monitor.Exit(_primary.Sync);
            }
        }
        if (_aux.Handle != IntPtr.Zero && Monitor.TryEnter(_aux.Sync))
        {
            try
            {
                return QuerySlotTimingUnsafe(_aux, timeMs);
            }
            finally
            {
                Monitor.Exit(_aux.Sync);
            }
        }
        return new LibassTimingWindow(-1, -1, -1, 0);
    }

    private LibassTimingWindow QuerySlotTimingUnsafe(WorkerSlot slot, long timeMs)
    {
        if (slot.Handle == IntPtr.Zero || !_hasLoadedTrack) return new LibassTimingWindow(-1, -1, -1, 0);
        long clamped = Math.Max(0, timeMs);
        DrainPendingChunksUnsafe(slot, discard: false, currentTimeMs: clamped);
        nuvio_ass_get_timing_window(slot.Handle, clamped, out long maxEnd, out long minEnd, out long nextStart, out int activeCount);
        return new LibassTimingWindow(maxEnd, minEnd, nextStart, activeCount);
    }

    private void DrainPendingChunksUnsafe(WorkerSlot slot, bool discard, long currentTimeMs = -1)
    {
        if (discard)
        {
            while (slot.PendingChunks.TryDequeue(out _)) { }
            slot.DeferredChunks.Clear();
            slot.DeferredBytes = 0;
            return;
        }

        if (!IsAvailable || slot.Handle == IntPtr.Zero || !_hasLoadedTrack || !_isLiveEmbeddedMode)
        {
            while (slot.PendingChunks.TryDequeue(out _)) { }
            slot.DeferredChunks.Clear();
            slot.DeferredBytes = 0;
            return;
        }

        long expireBeforeMs = currentTimeMs > 5000 ? currentTimeMs - 5000 : -1;
        long deferAfterMs = currentTimeMs >= 0 ? currentTimeMs + 12_000 : long.MaxValue;
        int fedThisFrame = 0;
        const int maxChunksPerFrame = 1024;

        void FeedOne(PendingAssChunk pending)
        {
            try
            {
                string chunk = pending.IsRawMkv || LooksLikeMkvAssChunk(pending.RawText)
                    ? pending.RawText
                    : $"{++slot.LiveReadOrder},0,Default,,0,0,0,,{pending.RawText.Replace("\r\n", "\\N").Replace("\n", "\\N")}";
                var bytes = Encoding.UTF8.GetBytes(chunk);
                nuvio_ass_process_chunk(slot.Handle, bytes, bytes.Length, pending.StartMs, pending.DurationMs);
            }
            catch
            {
                // Ignora chunk malformado sem interromper reprodução
            }
        }

        if (slot.DeferredChunks.Count > 0)
        {
            int writeIdx = 0;
            long nextDeferredBytes = 0;
            for (int i = 0; i < slot.DeferredChunks.Count; i++)
            {
                var d = slot.DeferredChunks[i];
                if (expireBeforeMs >= 0 && d.StartMs + d.DurationMs < expireBeforeMs)
                {
                    continue;
                }
                if (d.StartMs <= deferAfterMs && fedThisFrame < maxChunksPerFrame)
                {
                    FeedOne(d);
                    fedThisFrame++;
                }
                else
                {
                    slot.DeferredChunks[writeIdx++] = d;
                    nextDeferredBytes += d.RawText.Length * 2L + 48L;
                }
            }
            if (writeIdx < slot.DeferredChunks.Count)
            {
                slot.DeferredChunks.RemoveRange(writeIdx, slot.DeferredChunks.Count - writeIdx);
            }
            slot.DeferredBytes = nextDeferredBytes;
        }

        int dequeued = 0;
        while (dequeued < 4096 && slot.PendingChunks.TryDequeue(out var pending))
        {
            dequeued++;
            if (expireBeforeMs >= 0 && pending.StartMs + pending.DurationMs < expireBeforeMs)
            {
                continue;
            }
            if (pending.StartMs > deferAfterMs || fedThisFrame >= maxChunksPerFrame)
            {
                long estBytes = pending.RawText.Length * 2L + 48L;
                if (slot.DeferredChunks.Count < MaxDeferredChunks && slot.DeferredBytes + estBytes <= MaxDeferredBytes)
                {
                    slot.DeferredChunks.Add(pending);
                    slot.DeferredBytes += estBytes;
                }
                continue;
            }
            FeedOne(pending);
            fedThisFrame++;
        }
    }

    public LibassFrameResult RenderFrame(long timeMs, bool useAuxWorker = false)
    {
        var slot = (useAuxWorker && _aux.Handle != IntPtr.Zero) ? _aux : _primary;
        lock (slot.Sync)
        {
            if (!IsAvailable || slot.Handle == IntPtr.Zero || !_hasLoadedTrack)
            {
                return default;
            }

            try
            {
                long startTicks = Stopwatch.GetTimestamp();
                long clampedTimeMs = Math.Max(0, timeMs);
                DrainPendingChunksUnsafe(slot, discard: false, currentTimeMs: clampedTimeMs);

                int hasImg = nuvio_ass_render_bands(
                    slot.Handle,
                    clampedTimeMs,
                    out int changed,
                    out int bandCount,
                    slot.RectsScratch);

                nuvio_ass_get_timing_window(
                    slot.Handle,
                    clampedTimeMs,
                    out long maxEndMs,
                    out long minEndMs,
                    out long nextStartMs,
                    out _);

                nuvio_ass_get_last_render_us(slot.Handle, out int assUs, out int blendUs);
                double assMs = assUs / 1000.0;
                double blendMs = blendUs / 1000.0;

                if (changed == 0)
                {
                    double ms = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                    return new LibassFrameResult(
                        Changed: false,
                        HasImage: hasImg != 0,
                        CanvasWidth: slot.CanvasWidth,
                        CanvasHeight: slot.CanvasHeight,
                        Band0: null,
                        Band1: null,
                        RenderMs: ms,
                        TargetPtsMs: clampedTimeMs,
                        MaxActiveEndMs: maxEndMs,
                        MinActiveEndMs: minEndMs,
                        NextEventStartMs: nextStartMs,
                        AssMs: assMs,
                        BlendMs: blendMs);
                }

                if (hasImg == 0 || bandCount <= 0)
                {
                    double ms = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                    return new LibassFrameResult(
                        Changed: true,
                        HasImage: false,
                        CanvasWidth: slot.CanvasWidth,
                        CanvasHeight: slot.CanvasHeight,
                        Band0: null,
                        Band1: null,
                        RenderMs: ms,
                        TargetPtsMs: clampedTimeMs,
                        MaxActiveEndMs: maxEndMs,
                        MinActiveEndMs: minEndMs,
                        NextEventStartMs: nextStartMs,
                        AssMs: assMs,
                        BlendMs: blendMs);
                }

                var pool = _rgbaPool;
                LibassBandResult? band0 = CopyBandUnsafe(slot, 0, slot.RectsScratch[0], slot.RectsScratch[1], slot.RectsScratch[2], slot.RectsScratch[3], pool);
                LibassBandResult? band1 = bandCount > 1
                    ? CopyBandUnsafe(slot, 1, slot.RectsScratch[4], slot.RectsScratch[5], slot.RectsScratch[6], slot.RectsScratch[7], pool)
                    : null;

                double totalMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                if (band0 is null && band1 is null)
                {
                    return new LibassFrameResult(
                        Changed: true,
                        HasImage: false,
                        CanvasWidth: slot.CanvasWidth,
                        CanvasHeight: slot.CanvasHeight,
                        Band0: null,
                        Band1: null,
                        RenderMs: totalMs,
                        TargetPtsMs: clampedTimeMs,
                        MaxActiveEndMs: maxEndMs,
                        MinActiveEndMs: minEndMs,
                        NextEventStartMs: nextStartMs,
                        AssMs: assMs,
                        BlendMs: blendMs);
                }

                return new LibassFrameResult(
                    Changed: true,
                    HasImage: true,
                    CanvasWidth: slot.CanvasWidth,
                    CanvasHeight: slot.CanvasHeight,
                    Band0: band0,
                    Band1: band1,
                    RenderMs: totalMs,
                    TargetPtsMs: clampedTimeMs,
                    MaxActiveEndMs: maxEndMs,
                    MinActiveEndMs: minEndMs,
                    NextEventStartMs: nextStartMs,
                    AssMs: assMs,
                    BlendMs: blendMs);
            }
            catch
            {
                return default;
            }
        }
    }

    public void ReturnFrameBuffers(in LibassFrameResult frame)
    {
        var pool = _rgbaPool;
        if (frame.Band0 is { RgbaBytes: { Length: > 0 } b0 })
        {
            try { pool.Return(b0, clearArray: false); } catch { }
        }
        if (frame.Band1 is { RgbaBytes: { Length: > 0 } b1 })
        {
            try { pool.Return(b1, clearArray: false); } catch { }
        }
    }

    private static LibassBandResult? CopyBandUnsafe(WorkerSlot slot, int bandIndex, int x, int y, int w, int h, ArrayPool<byte> pool)
    {
        if (w <= 0 || h <= 0) return null;
        int needed = w * h * 4;
        if (needed <= 0 || needed > MaxBandBufferBytes) return null;

        var buf = pool.Rent(needed);
        int copied = nuvio_ass_copy_band_rgba(slot.Handle, bandIndex, buf, buf.Length);
        if (copied <= 0)
        {
            try { pool.Return(buf, clearArray: false); } catch { }
            return null;
        }
        return new LibassBandResult(x, y, w, h, buf, copied);
    }

    private static bool LooksLikeMkvAssChunk(string text)
    {
        if (text.Length < 10 || !char.IsDigit(text[0])) return false;
        int commas = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == ',')
            {
                commas++;
                if (commas >= 8) return true;
            }
            else if (commas == 0 && !char.IsDigit(text[i]))
            {
                return false;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeSlot(_primary);
        DisposeSlot(_aux);
        IsAvailable = false;
        _hasLoadedTrack = false;
    }

    private void DisposeSlot(WorkerSlot slot)
    {
        lock (slot.Sync)
        {
            DrainPendingChunksUnsafe(slot, discard: true);
            if (slot.Handle != IntPtr.Zero)
            {
                try { nuvio_ass_destroy(slot.Handle); } catch { }
                slot.Handle = IntPtr.Zero;
            }
        }
    }
}
