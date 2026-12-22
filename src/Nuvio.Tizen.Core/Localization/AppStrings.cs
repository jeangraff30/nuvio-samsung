using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Nuvio.Tizen.Core.Localization;

public sealed record AppLanguageOption(string Code, string NativeName, string EnglishName);

/// <summary>
/// Lightweight, zero-dependency, AOT-friendly JSON localization engine for Nuvio TV Tizen.
/// Translations live in embedded JSON files under Localization/Strings/{code}.json so
/// contributors can add new languages without touching C# code.
/// Fallback chain: active language -> en -> pt-BR -> raw key.
/// </summary>
public static class L
{
    public const string DefaultLanguage = "pt-BR";

    public static readonly IReadOnlyList<AppLanguageOption> SupportedLanguages = new[]
    {
        new AppLanguageOption("pt-BR", "Português (Brasil)", "Portuguese (Brazil)"),
        new AppLanguageOption("en", "English", "English"),
        new AppLanguageOption("es", "Español", "Spanish")
    };

    private static readonly Assembly ResourceAssembly = typeof(L).Assembly;
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static volatile string _currentLanguage = DefaultLanguage;
    private static volatile IReadOnlyDictionary<string, string> _currentMap = LoadLanguageMap(DefaultLanguage);
    private static readonly IReadOnlyDictionary<string, string> EnglishFallback = LoadLanguageMap("en");
    private static readonly IReadOnlyDictionary<string, string> DefaultFallback = LoadLanguageMap(DefaultLanguage);

    public static string CurrentLanguage => _currentLanguage;

    public static event Action<string>? LanguageChanged;

    public static string NormalizeLanguageCode(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().Replace('_', '-').ToLowerInvariant();
        if (string.IsNullOrEmpty(s)) return DefaultLanguage;
        if (s.StartsWith("pt", StringComparison.Ordinal)) return "pt-BR";
        if (s.StartsWith("en", StringComparison.Ordinal)) return "en";
        if (s.StartsWith("es", StringComparison.Ordinal)) return "es";

        foreach (var opt in SupportedLanguages)
        {
            if (string.Equals(opt.Code, s, StringComparison.OrdinalIgnoreCase))
            {
                return opt.Code;
            }
        }
        return DefaultLanguage;
    }

    public static void SetLanguage(string? languageCode)
    {
        var normalized = NormalizeLanguageCode(languageCode);
        var map = LoadLanguageMap(normalized);
        bool changed = !string.Equals(_currentLanguage, normalized, StringComparison.OrdinalIgnoreCase);
        _currentLanguage = normalized;
        _currentMap = map;
        if (changed)
        {
            try { LanguageChanged?.Invoke(normalized); } catch { /* ignore listener errors */ }
        }
    }

    public static string GetLanguageNativeName(string? languageCode)
    {
        var norm = NormalizeLanguageCode(languageCode);
        foreach (var opt in SupportedLanguages)
        {
            if (string.Equals(opt.Code, norm, StringComparison.OrdinalIgnoreCase))
            {
                return opt.NativeName;
            }
        }
        return norm;
    }

    /// <summary>Returns the localized string for <paramref name="key"/>.</summary>
    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        if (_currentMap.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val)) return val;
        if (EnglishFallback.TryGetValue(key, out var enVal) && !string.IsNullOrEmpty(enVal)) return enVal;
        if (DefaultFallback.TryGetValue(key, out var defVal) && !string.IsNullOrEmpty(defVal)) return defVal;
        return key;
    }

    /// <summary>Returns the localized string formatted with <paramref name="args"/>.</summary>
    public static string F(string key, params object?[] args)
    {
        var template = T(key);
        if (args is null || args.Length == 0) return template;
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch
        {
            return template;
        }
    }

    public static IReadOnlyDictionary<string, string> GetDictionary(string languageCode) =>
        LoadLanguageMap(NormalizeLanguageCode(languageCode));

    private static IReadOnlyDictionary<string, string> LoadLanguageMap(string normalizedCode)
    {
        return Cache.GetOrAdd(normalizedCode, static code =>
        {
            var suffix = $".Localization.Strings.{code}.json";
            var resourceName = ResourceAssembly
                .GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

            if (resourceName is null)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            try
            {
                using var stream = ResourceAssembly.GetManifestResourceStream(resourceName);
                if (stream is null) return new Dictionary<string, string>(StringComparer.Ordinal);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
                return parsed is not null
                    ? new Dictionary<string, string>(parsed, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
            }
            catch
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }
        });
    }
}
