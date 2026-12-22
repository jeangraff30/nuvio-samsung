namespace Nuvio.Tizen.Core.Diagnostics;

/// <summary>
/// Ultra-lightweight, zero-disk-I/O, fixed-size in-memory ring buffer for live TV diagnostics.
/// Safe to call from any thread with negligible CPU/GC impact; exposed via LanControlServer (/logs, /api/logs).
/// </summary>
public static class NuvioDiagnosticsLog
{
    public sealed record Entry(long Seq, string Timestamp, string Tag, string Message);

    private const int Capacity = 400;
    private static readonly object Gate = new();
    private static readonly Entry?[] Buffer = new Entry?[Capacity];
    private static int _head;
    private static int _count;
    private static long _nextSeq = 1;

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
    }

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

    private static string? _crashLogPath;

    public static void InitializeCrashPersistence(string dataDir)
    {
        if (string.IsNullOrWhiteSpace(dataDir)) return;
        try
        {
            Directory.CreateDirectory(dataDir);
            _crashLogPath = Path.Combine(dataDir, "last_crash.log");
            if (File.Exists(_crashLogPath))
            {
                var lines = File.ReadAllLines(_crashLogPath);
                foreach (var line in lines)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        Write("CRASH", line.Trim());
                    }
                }
                try { File.Delete(_crashLogPath); } catch { }
            }
        }
        catch { }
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
                ex?.ToString() ?? "(null exception)",
                "--- Ultimos eventos ---"
            };
            foreach (var e in GetSnapshot(25))
            {
                lines.Add($"{e.Timestamp} [{e.Tag}] {e.Message}");
            }
            File.WriteAllLines(_crashLogPath, lines);
        }
        catch { }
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
