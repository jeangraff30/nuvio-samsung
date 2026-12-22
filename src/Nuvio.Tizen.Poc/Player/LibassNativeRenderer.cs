using System.Runtime.InteropServices;
using System.Text;
using Nuvio.Tizen.Core.Diagnostics;
using Tizen.Applications;

namespace Nuvio.Tizen.Poc.Player;

public readonly record struct LibassFrameResult(
    bool Changed,
    bool HasImage,
    int X,
    int Y,
    int Width,
    int Height,
    int CanvasWidth,
    int CanvasHeight,
    byte[]? RgbaBytes,
    int ByteCount);

/// <summary>
/// Bridge P/Invoke para libnuvio_ass.so (libass + FreeType + HarfBuzz + FriBidi estáticos em ARMv7).
/// Faz fallback silencioso para TextLabel caso a biblioteca nativa ainda não esteja empacotada no .tpk.
/// </summary>
public sealed class LibassNativeRenderer : IDisposable
{
    public const int DefaultCanvasWidth = 1920;
    public const int DefaultCanvasHeight = 1080;

    private const string NativeLib = "nuvio_ass";
    private const string NativeLibFileName = "libnuvio_ass.so";
    private static IntPtr _preloadedLibHandle = IntPtr.Zero;
    private static bool _resolverRegistered;

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_version();

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nuvio_ass_create(int width, int height);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_destroy(IntPtr handle);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_set_default_font(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string fontPath);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void nuvio_ass_add_font(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name,
        byte[] data,
        int dataSize);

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
    private static extern int nuvio_ass_render(
        IntPtr handle,
        long timeMs,
        out int outChanged,
        out int outX,
        out int outY,
        out int outW,
        out int outH);

    [DllImport(NativeLib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int nuvio_ass_copy_dirty_rgba(IntPtr handle, byte[] dst, int dstCapacity);

    private readonly object _sync = new();
    private IntPtr _handle = IntPtr.Zero;
    private byte[] _rgbaScratch = Array.Empty<byte>();
    private int _liveReadOrder;
    private bool _isLiveEmbeddedMode;
    private bool _hasLoadedTrack;
    private bool _disposed;

    public bool IsAvailable { get; private set; }
    public bool IsActiveTrackLoaded => IsAvailable && _hasLoadedTrack;
    public bool IsLiveEmbeddedMode => _isLiveEmbeddedMode;
    public int CanvasWidth { get; }
    public int CanvasHeight { get; }

    public LibassNativeRenderer(int canvasWidth = DefaultCanvasWidth, int canvasHeight = DefaultCanvasHeight)
    {
        CanvasWidth = canvasWidth;
        CanvasHeight = canvasHeight;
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
            nuvio_ass_add_font(_handle, System.IO.Path.GetFileName(path), bytes, bytes.Length);
            return true;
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

    public bool LoadExternalAssScript(string rawAssText)
    {
        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero || string.IsNullOrWhiteSpace(rawAssText))
            {
                return false;
            }

            try
            {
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
            if (!IsAvailable || _handle == IntPtr.Zero || string.IsNullOrWhiteSpace(codecPrivate))
            {
                return false;
            }

            try
            {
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

    public bool AddEmbeddedFont(string fileName, byte[] fontBytes)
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
                nuvio_ass_add_font(_handle, fileName.Trim(), fontBytes, fontBytes.Length);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public void ProcessRawMkvAssChunk(string rawMkvChunk, long startMs, long durationMs)
    {
        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero || !_hasLoadedTrack || !_isLiveEmbeddedMode)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(rawMkvChunk)) return;

            try
            {
                var bytes = Encoding.UTF8.GetBytes(rawMkvChunk);
                nuvio_ass_process_chunk(_handle, bytes, bytes.Length, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000);
            }
            catch
            {
                // Ignora chunk malformado sem interromper reprodução
            }
        }
    }

    public void ProcessLiveSubtitleChunk(string rawText, long startMs, long durationMs)
    {
        lock (_sync)
        {
            if (!IsAvailable || _handle == IntPtr.Zero || !_hasLoadedTrack || !_isLiveEmbeddedMode)
            {
                return;
            }
            if (string.IsNullOrWhiteSpace(rawText)) return;

            try
            {
                // Formato MKV S_TEXT/ASS: ReadOrder,Layer,Style,Name,MarginL,MarginR,MarginV,Effect,Text (8 vírgulas)
                // Se o SubtitleUpdated da Samsung entregar apenas o texto (ou com tags {...} sem os 8 campos),
                // encapsulamos no estilo Default do CodecPrivate carregado.
                string chunk = LooksLikeMkvAssChunk(rawText)
                    ? rawText
                    : $"{++_liveReadOrder},0,Default,,0,0,0,,{rawText.Replace("\r\n", "\\N").Replace("\n", "\\N")}";

                var bytes = Encoding.UTF8.GetBytes(chunk);
                nuvio_ass_process_chunk(_handle, bytes, bytes.Length, Math.Max(0, startMs), durationMs > 0 ? durationMs : 4000);
            }
            catch
            {
                // Ignora chunk malformado sem interromper reprodução
            }
        }
    }

    public void FlushLiveEvents()
    {
        lock (_sync)
        {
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
            _hasLoadedTrack = false;
            _isLiveEmbeddedMode = false;
            _liveReadOrder = 0;
            if (!IsAvailable || _handle == IntPtr.Zero) return;
            try
            {
                nuvio_ass_clear_track(_handle);
            }
            catch { }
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
                int hasImg = nuvio_ass_render(
                    _handle,
                    Math.Max(0, timeMs),
                    out int changed,
                    out int x,
                    out int y,
                    out int w,
                    out int h);

                if (changed == 0)
                {
                    return new LibassFrameResult(false, hasImg != 0, x, y, w, h, CanvasWidth, CanvasHeight, null, 0);
                }

                if (hasImg == 0 || w <= 0 || h <= 0)
                {
                    return new LibassFrameResult(true, false, 0, 0, 0, 0, CanvasWidth, CanvasHeight, null, 0);
                }

                int needed = w * h * 4;
                if (_rgbaScratch.Length < needed)
                {
                    _rgbaScratch = new byte[needed];
                }

                int copied = nuvio_ass_copy_dirty_rgba(_handle, _rgbaScratch, _rgbaScratch.Length);
                if (copied <= 0)
                {
                    return new LibassFrameResult(true, false, 0, 0, 0, 0, CanvasWidth, CanvasHeight, null, 0);
                }

                return new LibassFrameResult(true, true, x, y, w, h, CanvasWidth, CanvasHeight, _rgbaScratch, copied);
            }
            catch
            {
                return default;
            }
        }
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
            if (_handle != IntPtr.Zero)
            {
                try { nuvio_ass_destroy(_handle); } catch { }
                _handle = IntPtr.Zero;
            }
            IsAvailable = false;
            _hasLoadedTrack = false;
            _rgbaScratch = Array.Empty<byte>();
        }
    }
}
