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

public readonly record struct LibassFrameResult(
    bool Changed,
    bool HasImage,
    int CanvasWidth,
    int CanvasHeight,
    LibassBandResult? Band0,
    LibassBandResult? Band1,
    double RenderMs);

/// <summary>
/// Bridge P/Invoke para libnuvio_ass.so (libass + FreeType + HarfBuzz + FriBidi estáticos em ARMv7).
/// Suporta composição Premultiplied RGBA direta em C, divisão em 2 bandas (topo + base) para aberturas de anime,
/// fila lock-free para chunks MKV (nunca bloqueia o LocalStreamProxy) e redução dinâmica 1080p <-> 720p sob carga pesada.
/// </summary>
public sealed class LibassNativeRenderer : IDisposable
{
    public const int DefaultCanvasWidth = 1920;
    public const int DefaultCanvasHeight = 1080;
    public const int LightCanvasWidth = 1280;
    public const int LightCanvasHeight = 720;

    private const int BufferPoolSlots = 3;
    private const string NativeLib = "nuvio_ass";
    private const string NativeLibFileName = "libnuvio_ass.so";
    private static IntPtr _preloadedLibHandle = IntPtr.Zero;
    private static bool _resolverRegistered;

    private readonly record struct PendingAssChunk(string RawText, long StartMs, long DurationMs, bool IsRawMkv);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_version();

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nuvio_ass_create(int width, int height);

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
    private static extern int nuvio_ass_render_bands(
        IntPtr handle,
        long timeMs,
        out int outChanged,
        out int outBandCount,
        [Out] int[] outRects8);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_copy_band_rgba(IntPtr handle, int bandIndex, byte[] dst, int dstCapacity);

    private readonly object _sync = new();
    private readonly ConcurrentQueue<PendingAssChunk> _pendingChunks = new();
    private readonly List<PendingAssChunk> _deferredChunks = new();
    private long _deferredBytes;
    private const int MaxDeferredChunks = 24_000;
    private const long MaxDeferredBytes = 8L * 1024 * 1024;
    private readonly byte[][] _band0Pool = new byte[BufferPoolSlots][];
    private readonly byte[][] _band1Pool = new byte[BufferPoolSlots][];
    private readonly int[] _rectsScratch = new int[8];
    private IntPtr _handle = IntPtr.Zero;
    private int _bufferSlot;
    private int _liveReadOrder;
    private volatile bool _isLiveEmbeddedMode;
    private volatile bool _hasLoadedTrack;
    private bool _disposed;

    public bool IsAvailable { get; private set; }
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
        for (int i = 0; i < BufferPoolSlots; i++)
        {
            _band0Pool[i] = Array.Empty<byte>();
            _band1Pool[i] = Array.Empty<byte>();
        }
        TryInitialize();
    }

    private void TryInitialize()
    {
        try
        {
            TryPreloadNativeLibrary();
            int ver = nuvio_ass_version();
            _handle = nuvio_ass_create(CanvasWidth, CanvasHeight);
            if (_handle == IntPtr.Zero)
            {
                NuvioDiagnosticsLog.Write("SUB", "libnuvio_ass.so carregou mas nuvio_ass_create retornou nulo");
                return;
            }

            IsAvailable = true;
            RegisterBundledFonts();
            NuvioDiagnosticsLog.Write("SUB", $"libass nativo pronto (versão=0x{ver:X}, canvas={CanvasWidth}x{CanvasHeight})");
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
        if (!IsAvailable || _handle == IntPtr.Zero) return;
        try
        {
            int count = 0;
            string? staticDefaultFontPath = null;
            string? fallbackDefaultFontPath = null;

            // 1. Fontes empacotadas no .tpk (res/fonts)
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

            // 2. Fontes estáticas Latinas do sistema Tizen (/usr/share/fonts) — evita "Fallback*"
            // (que só contêm símbolos/CJK e geram quadrados .notdef em texto latino/PT-BR) e
            // evita pesos finos (100/200/300/Thin/Light).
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

            string? chosenDefault = staticDefaultFontPath ?? fallbackDefaultFontPath;
            if (!string.IsNullOrWhiteSpace(chosenDefault))
            {
                nuvio_ass_set_default_font(_handle, chosenDefault!);
                NuvioDiagnosticsLog.Write("SUB", $"libass registrou {count} fonte(s) padrão (default={System.IO.Path.GetFileName(chosenDefault)})");
            }
            else if (count > 0)
            {
                nuvio_ass_commit_fonts(_handle);
            }
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("SUB", $"Aviso ao registrar fontes padrão no libass: {ex.Message}");
        }
    }

    private bool TryRegisterFontFile(string path)
    {
        try
        {
            var ext = System.IO.Path.GetExtension(path);
            if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var info = new System.IO.FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > 6 * 1024 * 1024) return false;
            var bytes = System.IO.File.ReadAllBytes(path);
            if (bytes.Length == 0) return false;
            return nuvio_ass_add_font(_handle, System.IO.Path.GetFileName(path), bytes, bytes.Length) != 0;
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
        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero) return false;
            width = Math.Clamp(width, 320, MaxCanvasWidth);
            height = Math.Clamp(height, 180, MaxCanvasHeight);
            if (CanvasWidth == width && CanvasHeight == height) return true;
            try
            {
                if (nuvio_ass_set_frame_size(_handle, width, height) != 0)
                {
                    CanvasWidth = width;
                    CanvasHeight = height;
                    return true;
                }
            }
            catch { }
            return false;
        }
    }

    public bool LoadExternalAssScript(string rawAssText)
    {
        lock (_sync)
        {
            DrainPendingChunksUnsafe(discard: true);
            if (!IsAvailable || _handle == IntPtr.Zero || string.IsNullOrWhiteSpace(rawAssText))
            {
                return false;
            }

            try
            {
                ResetCanvasToDefaultUnsafe();
                var bytes = Encoding.UTF8.GetBytes(rawAssText);
                int ok = nuvio_ass_load_full_script(_handle, bytes, bytes.Length);
                _hasLoadedTrack = ok != 0;
                _isLiveEmbeddedMode = false;
                _liveReadOrder = 0;
                NuvioDiagnosticsLog.Write("SUB", $"libass script externo carregado={_hasLoadedTrack} ({bytes.Length} bytes)");
                return _hasLoadedTrack;
            }
            catch (Exception ex)
            {
                _hasLoadedTrack = false;
                NuvioDiagnosticsLog.Write("SUB", $"libass erro ao carregar script externo: {ex.Message}");
                return false;
            }
        }
    }

    public bool LoadEmbeddedAssHeader(string codecPrivate)
    {
        lock (_sync)
        {
            DrainPendingChunksUnsafe(discard: true);
            if (!IsAvailable || _handle == IntPtr.Zero || string.IsNullOrWhiteSpace(codecPrivate))
            {
                return false;
            }

            try
            {
                ResetCanvasToDefaultUnsafe();
                var bytes = Encoding.UTF8.GetBytes(codecPrivate);
                int ok = nuvio_ass_load_header(_handle, bytes, bytes.Length);
                _hasLoadedTrack = ok != 0;
                _isLiveEmbeddedMode = _hasLoadedTrack;
                _liveReadOrder = 0;
                NuvioDiagnosticsLog.Write("SUB", $"libass CodecPrivate MKV carregado={_hasLoadedTrack} ({bytes.Length} bytes)");
                return _hasLoadedTrack;
            }
            catch (Exception ex)
            {
                _hasLoadedTrack = false;
                _isLiveEmbeddedMode = false;
                NuvioDiagnosticsLog.Write("SUB", $"libass erro ao carregar CodecPrivate: {ex.Message}");
                return false;
            }
        }
    }

    private readonly HashSet<string> _loadedEmbeddedFontKeys = new(StringComparer.OrdinalIgnoreCase);

    public void SetVideoStorageSize(int videoWidth, int videoHeight)
    {
        if (videoWidth < 2 || videoHeight < 2) return;
        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero) return;
            try
            {
                nuvio_ass_set_storage_size(_handle, videoWidth, videoHeight);
            }
            catch { }
        }
    }

    public bool AddEmbeddedFont(string fileName, byte[] fontBytes, bool commitImmediately = false)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fontBytes is null || fontBytes.Length == 0 || fontBytes.Length > 8 * 1024 * 1024)
        {
            return false;
        }

        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero) return false;
            string key = $"{fileName.Trim()}:{fontBytes.Length}";
            if (!_loadedEmbeddedFontKeys.Add(key))
            {
                return false;
            }
            try
            {
                bool ok = nuvio_ass_add_font(_handle, fileName.Trim(), fontBytes, fontBytes.Length) != 0;
                if (ok && commitImmediately)
                {
                    nuvio_ass_commit_fonts(_handle);
                }
                return ok;
            }
            catch
            {
                return false;
            }
        }
    }

    public void CommitFonts()
    {
        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero) return;
            try
            {
                nuvio_ass_commit_fonts(_handle);
            }
            catch { }
        }
    }

    /// <summary>
    /// Enfileira chunk MKV S_TEXT/ASS sem lock (O(1)) para nunca travar o LocalStreamProxy
    /// durante aberturas de anime pesadas; o worker drena imediatamente antes de renderizar.
    /// </summary>
    public void ProcessRawMkvAssChunk(string rawMkvChunk, long startMs, long durationMs)
    {
        if (!IsAvailable || !_hasLoadedTrack || !_isLiveEmbeddedMode || string.IsNullOrWhiteSpace(rawMkvChunk))
        {
            return;
        }
        _pendingChunks.Enqueue(new PendingAssChunk(rawMkvChunk, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000, IsRawMkv: true));
    }

    public void ProcessLiveSubtitleChunk(string rawText, long startMs, long durationMs)
    {
        if (!IsAvailable || !_hasLoadedTrack || !_isLiveEmbeddedMode || string.IsNullOrWhiteSpace(rawText))
        {
            return;
        }
        _pendingChunks.Enqueue(new PendingAssChunk(rawText, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000, IsRawMkv: false));
    }

    public void FlushLiveEvents()
    {
        lock (_sync)
        {
            DrainPendingChunksUnsafe(discard: true);
            if (!IsAvailable || _handle == IntPtr.Zero || !_hasLoadedTrack || !_isLiveEmbeddedMode)
            {
                return;
            }
            try
            {
                nuvio_ass_flush_events(_handle);
            }
            catch { }
        }
    }

    public void ClearTrack()
    {
        lock (_sync)
        {
            DrainPendingChunksUnsafe(discard: true);
            _hasLoadedTrack = false;
            _isLiveEmbeddedMode = false;
            _liveReadOrder = 0;
            if (!IsAvailable || _handle == IntPtr.Zero) return;
            try
            {
                nuvio_ass_clear_track(_handle);
                ResetCanvasToDefaultUnsafe();
            }
            catch { }
            ReleaseScratchPoolsUnsafe();
        }
    }

    private void ReleaseScratchPoolsUnsafe()
    {
        for (int i = 0; i < BufferPoolSlots; i++)
        {
            _band0Pool[i] = Array.Empty<byte>();
            _band1Pool[i] = Array.Empty<byte>();
        }
    }

    private void ResetCanvasToDefaultUnsafe()
    {
        if (CanvasWidth == MaxCanvasWidth && CanvasHeight == MaxCanvasHeight) return;
        try
        {
            if (nuvio_ass_set_frame_size(_handle, MaxCanvasWidth, MaxCanvasHeight) != 0)
            {
                CanvasWidth = MaxCanvasWidth;
                CanvasHeight = MaxCanvasHeight;
            }
        }
        catch { }
    }

    private void DrainPendingChunksUnsafe(bool discard, long currentTimeMs = -1)
    {
        if (discard)
        {
            while (_pendingChunks.TryDequeue(out _)) { }
            _deferredChunks.Clear();
            _deferredBytes = 0;
            return;
        }

        if (!IsAvailable || _handle == IntPtr.Zero || !_hasLoadedTrack || !_isLiveEmbeddedMode)
        {
            while (_pendingChunks.TryDequeue(out _)) { }
            _deferredChunks.Clear();
            _deferredBytes = 0;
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
                    : $"{++_liveReadOrder},0,Default,,0,0,0,,{pending.RawText.Replace("\r\n", "\\N").Replace("\n", "\\N")}";
                var bytes = Encoding.UTF8.GetBytes(chunk);
                nuvio_ass_process_chunk(_handle, bytes, bytes.Length, pending.StartMs, pending.DurationMs);
            }
            catch
            {
                // Ignora chunk malformado sem interromper reprodução
            }
        }

        // 1. Alimenta chunks diferidos que agora entraram na janela ativa
        if (_deferredChunks.Count > 0)
        {
            int writeIdx = 0;
            long nextDeferredBytes = 0;
            for (int i = 0; i < _deferredChunks.Count; i++)
            {
                var d = _deferredChunks[i];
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
                    _deferredChunks[writeIdx++] = d;
                    nextDeferredBytes += d.RawText.Length * 2L + 48L;
                }
            }
            if (writeIdx < _deferredChunks.Count)
            {
                _deferredChunks.RemoveRange(writeIdx, _deferredChunks.Count - writeIdx);
            }
            _deferredBytes = nextDeferredBytes;
        }

        // 2. Drena fila lock-free do demuxer MKV: preserva até 24.000 eventos / 8 MB em janela
        // para que aberturas letra-por-letra (ex.: Blue Box OP2) nunca percam caracteres do meio/direita!
        int dequeued = 0;
        while (dequeued < 4096 && _pendingChunks.TryDequeue(out var pending))
        {
            dequeued++;
            if (expireBeforeMs >= 0 && pending.StartMs + pending.DurationMs < expireBeforeMs)
            {
                continue;
            }
            if (pending.StartMs > deferAfterMs || fedThisFrame >= maxChunksPerFrame)
            {
                long estBytes = pending.RawText.Length * 2L + 48L;
                if (_deferredChunks.Count < MaxDeferredChunks && _deferredBytes + estBytes <= MaxDeferredBytes)
                {
                    _deferredChunks.Add(pending);
                    _deferredBytes += estBytes;
                }
                continue;
            }
            FeedOne(pending);
            fedThisFrame++;
        }
    }

    public LibassFrameResult RenderFrame(long timeMs)
    {
        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero || !_hasLoadedTrack)
            {
                return default;
            }

            try
            {
                long startTicks = Stopwatch.GetTimestamp();
                long clampedTimeMs = Math.Max(0, timeMs);
                DrainPendingChunksUnsafe(discard: false, currentTimeMs: clampedTimeMs);

                int hasImg = nuvio_ass_render_bands(
                    _handle,
                    clampedTimeMs,
                    out int changed,
                    out int bandCount,
                    _rectsScratch);

                double renderMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;

                if (changed == 0)
                {
                    return new LibassFrameResult(false, hasImg != 0, CanvasWidth, CanvasHeight, null, null, renderMs);
                }

                if (hasImg == 0 || bandCount <= 0)
                {
                    return new LibassFrameResult(true, false, CanvasWidth, CanvasHeight, null, null, renderMs);
                }

                int slot = _bufferSlot;
                _bufferSlot = (_bufferSlot + 1) % BufferPoolSlots;

                LibassBandResult? band0 = CopyBandUnsafe(0, _rectsScratch[0], _rectsScratch[1], _rectsScratch[2], _rectsScratch[3], _band0Pool, slot);
                LibassBandResult? band1 = bandCount > 1
                    ? CopyBandUnsafe(1, _rectsScratch[4], _rectsScratch[5], _rectsScratch[6], _rectsScratch[7], _band1Pool, slot)
                    : null;

                if (band0 is null && band1 is null)
                {
                    return new LibassFrameResult(true, false, CanvasWidth, CanvasHeight, null, null, renderMs);
                }

                double totalMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
                return new LibassFrameResult(true, true, CanvasWidth, CanvasHeight, band0, band1, totalMs);
            }
            catch
            {
                return default;
            }
        }
    }

    private LibassBandResult? CopyBandUnsafe(int bandIndex, int x, int y, int w, int h, byte[][] pool, int slot)
    {
        if (w <= 0 || h <= 0) return null;
        int needed = w * h * 4;
        if (needed <= 0) return null;

        var buf = pool[slot];
        if (buf.Length < needed)
        {
            buf = new byte[needed];
            pool[slot] = buf;
        }

        int copied = nuvio_ass_copy_band_rgba(_handle, bandIndex, buf, buf.Length);
        if (copied <= 0) return null;
        return new LibassBandResult(x, y, w, h, buf, copied);
    }

    private static bool LooksLikeMkvAssChunk(string text)
    {
        // Verifica rapidamente se começa com número seguido de vírgula e tem >= 8 vírgulas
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
        lock (_sync)
        {
            DrainPendingChunksUnsafe(discard: true);
            if (_handle != IntPtr.Zero)
            {
                try { nuvio_ass_destroy(_handle); } catch { }
                _handle = IntPtr.Zero;
            }
            IsAvailable = false;
            _hasLoadedTrack = false;
            for (int i = 0; i < BufferPoolSlots; i++)
            {
                _band0Pool[i] = Array.Empty<byte>();
                _band1Pool[i] = Array.Empty<byte>();
            }
        }
    }
}
