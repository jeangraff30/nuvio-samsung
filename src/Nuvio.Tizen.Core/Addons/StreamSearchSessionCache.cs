using System.Collections.Concurrent;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Addons;

/// <summary>
/// Cache de sessão em memória para buscas de fontes por chave (type + videoId + fingerprint dos addons/debrid),
/// inspirado no StreamSearchSessionCache do Nuvio Android.
/// Evita reconsultar addons ao voltar e reabrir um episódio ou ao abrir o seletor de fontes no player.
/// </summary>
public sealed class StreamSearchSessionCache
{
    private sealed record CacheEntry(DateTimeOffset FetchedAtUtc, List<AddonStreamItem> Streams);

    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _order = new();
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;

    public StreamSearchSessionCache(TimeSpan? ttl = null, int maxEntries = 32)
    {
        _ttl = ttl ?? TimeSpan.FromMinutes(10);
        _maxEntries = Math.Max(4, maxEntries);
    }

    public static string BuildKey(
        string type,
        string videoId,
        IEnumerable<AddonManifest> manifests,
        DebridKeys debridKeys)
    {
        var addonPart = string.Join("|", manifests
            .Where(m => m.SupportsStream(type))
            .Select(m => m.BaseUrl.Trim().ToLowerInvariant())
            .OrderBy(u => u, StringComparer.Ordinal));
        var debridPart = $"{(string.IsNullOrWhiteSpace(debridKeys.RealDebridApiKey) ? 0 : 1)}" +
                         $"{(string.IsNullOrWhiteSpace(debridKeys.TorboxApiKey) ? 0 : 1)}" +
                         $"{(string.IsNullOrWhiteSpace(debridKeys.PremiumizeApiKey) ? 0 : 1)}";
        return $"{type.Trim().ToLowerInvariant()}::{videoId.Trim()}::{debridPart}::{addonPart}";
    }

    public bool TryGet(string key, out List<AddonStreamItem> streams)
    {
        streams = new List<AddonStreamItem>();
        if (!_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow - entry.FetchedAtUtc > _ttl)
        {
            _entries.TryRemove(key, out _);
            return false;
        }

        if (entry.Streams.Count == 0)
        {
            return false;
        }

        streams = entry.Streams.ToList();
        return true;
    }

    public void Set(string key, IEnumerable<AddonStreamItem> streams)
    {
        var list = streams.ToList();
        if (list.Count == 0)
        {
            return;
        }

        bool isNew = !_entries.ContainsKey(key);
        _entries[key] = new CacheEntry(DateTimeOffset.UtcNow, list);
        if (isNew)
        {
            _order.Enqueue(key);
            while (_entries.Count > _maxEntries && _order.TryDequeue(out var oldest))
            {
                _entries.TryRemove(oldest, out _);
            }
        }
    }

    public void InvalidateAll()
    {
        _entries.Clear();
        while (_order.TryDequeue(out _)) { }
    }
}
