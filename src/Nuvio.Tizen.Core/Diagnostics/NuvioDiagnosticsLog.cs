using System.Collections.Concurrent;
using System.Text;

namespace Nuvio.Tizen.Core.Diagnostics;

/// <summary>
/// Ultra-lightweight, fixed-size in-memory ring buffer + async flight-recorder log for live TV diagnostics.
/// Safe to call from any thread with negligible CPU/GC impact; exposed via LanControlServer (/logs, /api/logs, /api/logs/download).
/// </summary>
public static class NuvioDiagnosticsLog
{
    public sealed record Entry(long Seq, string Timestamp, string Tag, string Message);

    private const int Capacity = 400;
    private const int MaxFlightRecorderBytes = 96 * 1024;
    private static readonly object Gate = new();
    private static readonly Entry?[] Buffer = new Entry?[Capacity];
    private static int _head;
    private static int _count;
    private static long _nextSeq = 1;

    private static readonly ConcurrentQueue<string> DiskQueue = new();
    private static readonly object DiskWriteLock = new();
    private static Timer? _diskFlushTimer;
    private static string? _crashLogPath;
    private static string? _flightLogPath;
    private static string? _prevSessionLogPath;
    private static string _previousCrashText = string.Empty;
    private static string _previousSessionText = string.Empty;

    private static readonly System.Text.RegularExpressions.Regex SensitiveParamRegex = new(
        @"((?:[?&]|%3[fF]|%26)(?:api_?key|tmdb_?key|access_?token|refresh_?token|token|sig|signature|secret|auth|password|pass|session|cookie)(?:=|%3[dD]))([^&\s%]+(?:%[0-9a-fA-F]{2}[^&\s%]*)*)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex UserInfoRegex = new(
        @"(https?://)([^/\s@]+)@",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex BearerRegex = new(
        @"(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string RedactSensitiveData(string message)
    {
        if (string.IsNullOrEmpty(message)) return message;
        var clean = SensitiveParamRegex.Replace(message, "$1***");
        clean = UserInfoRegex.Replace(clean, "$1***@");
        clean = BearerRegex.Replace(clean, "$1***");
        return clean;
    }

    public static void Write(string tag, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var ts = DateTime.Now.ToString("HH:mm:ss.fff");
        var cleanTag = string.IsNullOrWhiteSpace(tag) ? "APP" : tag.Trim().ToUpperInvariant();
        var safeMessage = RedactSensitiveData(message);

        lock (Gate)
        {
            var entry = new Entry(_nextSeq++, ts, cleanTag, safeMessage);
            Buffer[_head] = entry;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;
        }

        // Persiste eventos críticos (SUB, PLAYER, CRASH, MEM, LAN) em segundo plano para sobreviver a SIGSEGV/OOM
        if (_flightLogPath is not null && ShouldPersistToFlightRecorder(cleanTag))
        {
            DiskQueue.Enqueue($"{ts} [{cleanTag}] {safeMessage}");
            if (cleanTag == "CRASH")
            {
                FlushFlightRecorderToDisk();
            }
        }
    }

    private static bool ShouldPersistToFlightRecorder(string tag) =>
        tag is "SUB" or "PLAYER" or "CRASH" or "MEM" or "LAN" or "APP";

    public static List<Entry> GetSnapshot(int limit = 250, string? tagFilter = null)
    {
        int max = Math.Clamp(limit, 1, Capacity);
        var result = new List<Entry>(Math.Min(max, Capacity));

        lock (Gate)
        {
            if (_count == 0) return result;
            int start = (_head - _count + Capacity) % Capacity;
            for (int i = 0; i < _count; i++)
            {
                var item = Buffer[(start + i) % Capacity];
                if (item is null) continue;
                if (!string.IsNullOrWhiteSpace(tagFilter) &&
                    !item.Tag.Equals(tagFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                result.Add(item);
            }
        }

        if (result.Count > max)
        {
            result.RemoveRange(0, result.Count - max);
        }
        return result;
    }

    public static void InitializeCrashPersistence(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return;
        try
        {
            Directory.CreateDirectory(dataDir);
            _crashLogPath = Path.Combine(dataDir, "last_crash.log");
            _flightLogPath = Path.Combine(dataDir, "flight_recorder.log");
            _prevSessionLogPath = Path.Combine(dataDir, "prev_session.log");

            if (File.Exists(_crashLogPath))
            {
                _previousCrashText = File.ReadAllText(_crashLogPath, Encoding.UTF8);
                foreach (var line in _previousCrashText.Split('\n'))
                {
                    var trimmed = line.Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        Write("CRASH", trimmed);
                    }
                }
                try { File.Delete(_crashLogPath); } catch { }
            }

            // Preserva o flight recorder da sessão anterior (fundamental quando Tizen mata por SIGSEGV/OOM sem C# exception)
            if (File.Exists(_flightLogPath))
            {
                try
                {
                    _previousSessionText = File.ReadAllText(_flightLogPath, Encoding.UTF8);
                    File.Copy(_flightLogPath, _prevSessionLogPath, overwrite: true);
                }
                catch { }
            }
            else if (File.Exists(_prevSessionLogPath))
            {
                try { _previousSessionText = File.ReadAllText(_prevSessionLogPath, Encoding.UTF8); } catch { }
            }

            try
            {
                File.WriteAllText(
                    _flightLogPath,
                    $"=== SESSAO INICIADA {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({GetProcessMemorySummary()}) ===\n",
                    Encoding.UTF8);
            }
            catch { }

            _diskFlushTimer?.Dispose();
            _diskFlushTimer = new Timer(_ => FlushFlightRecorderToDisk(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
        catch { }
    }

    public static void FlushFlightRecorderToDisk()
    {
        var path = _flightLogPath;
        if (string.IsNullOrWhiteSpace(path) || DiskQueue.IsEmpty) return;

        lock (DiskWriteLock)
        {
            if (DiskQueue.IsEmpty) return;
            var sb = new StringBuilder();
            int count = 0;
            while (count < 200 && DiskQueue.TryDequeue(out var line))
            {
                sb.AppendLine(line);
                count++;
            }
            if (sb.Length == 0) return;

            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxFlightRecorderBytes)
                {
                    // Mantém a metade final do arquivo para não crescer indefinidamente na flash da TV
                    var existing = File.ReadAllText(path, Encoding.UTF8);
                    int cut = existing.Length / 2;
                    int nl = existing.IndexOf('\n', cut);
                    var tail = nl >= 0 ? existing[(nl + 1)..] : existing[cut..];
                    File.WriteAllText(path, tail + sb.ToString(), Encoding.UTF8);
                }
                else
                {
                    File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    public static void RecordUnhandledCrash(string source, Exception? ex)
    {
        var summary = ex is null
            ? $"[{source}] Unhandled crash (no exception object)"
            : $"[{source}] {ex.GetType().Name}: {ex.Message}";
        Write("CRASH", summary);

        if (string.IsNullOrWhiteSpace(_crashLogPath)) return;
        try
        {
            var lines = new List<string>
            {
                $"=== CRASH {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({source}) ===",
                GetProcessMemorySummary(),
                ex?.ToString() ?? "(null exception)",
                "--- Ultimos eventos ---"
            };
            foreach (var e in GetSnapshot(40))
            {
                lines.Add($"{e.Timestamp} [{e.Tag}] {e.Message}");
            }
            File.WriteAllLines(_crashLogPath, lines, Encoding.UTF8);
            FlushFlightRecorderToDisk();
        }
        catch { }
    }

    public static string GetProcessMemorySummary()
    {
        try
        {
            long gcMb = GC.GetTotalMemory(false) / (1024 * 1024);
            if (File.Exists("/proc/self/statm"))
            {
                var parts = File.ReadAllText("/proc/self/statm").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    long.TryParse(parts[0], out long vmPages) &&
                    long.TryParse(parts[1], out long rssPages))
                {
                    long pageSize = Math.Max(4096, Environment.SystemPageSize);
                    long rssMb = (rssPages * pageSize) / (1024 * 1024);
                    long vmMb = (vmPages * pageSize) / (1024 * 1024);
                    return $"RSS={rssMb}MB, VM={vmMb}MB, GC={gcMb}MB";
                }
            }
            return $"GC={gcMb}MB";
        }
        catch
        {
            return "MEM=n/a";
        }
    }

    public static string BuildDownloadableLogText()
    {
        FlushFlightRecorderToDisk();
        var sb = new StringBuilder(8192);
        sb.AppendLine($"# Nuvio TV Diagnostics Export — {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# Memoria atual: {GetProcessMemorySummary()}");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(_previousCrashText))
        {
            sb.AppendLine("============================================================");
            sb.AppendLine("ULTIMO CRASH GERENCIADO (last_crash.log)");
            sb.AppendLine("============================================================");
            sb.AppendLine(_previousCrashText.TrimEnd());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(_previousSessionText))
        {
            sb.AppendLine("============================================================");
            sb.AppendLine("SESSAO ANTERIOR — FLIGHT RECORDER (antes do fechamento)");
            sb.AppendLine("============================================================");
            sb.AppendLine(_previousSessionText.TrimEnd());
            sb.AppendLine();
        }

        sb.AppendLine("============================================================");
        sb.AppendLine("LOG AO VIVO — SESSAO ATUAL");
        sb.AppendLine("============================================================");
        foreach (var e in GetSnapshot(Capacity))
        {
            sb.AppendLine($"{e.Timestamp} [{e.Tag}] {e.Message}");
        }

        return sb.ToString();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Array.Clear(Buffer, 0, Capacity);
            _head = 0;
            _count = 0;
        }
    }
}
