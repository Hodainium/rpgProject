using System.Diagnostics.Metrics;

namespace Rpg.Hosting.Redis;

/// <summary>
/// Spec read-optimization 5: what a service's caches did, on the service's own meter. <c>cache</c> is a fixed name, never an id; every
/// series exists at 0 once <see cref="PrecreateSeries"/> ran, so a rate sees the first error.
/// </summary>
public sealed class CacheMetrics
{
    private readonly string[] _caches;
    private readonly Counter<long> _requests;
    private readonly Counter<long> _writes;

    /// <param name="caches">Every cache name the service uses.</param>
    public CacheMetrics(Meter meter, params string[] caches)
    {
        _requests = meter.CreateCounter<long>("rpg.cache_requests",
            description: "Cache reads, by cache and result (hit | miss | error: Redis unavailable or skipped, or an unreadable entry).");
        _writes = meter.CreateCounter<long>("rpg.cache_writes",
            description: "Cache writes, by cache and result (written | refused: Redis holds a newer version | error).");
        _caches = caches;
    }

    /// <summary>Every series at 0. Call it once the host has started: OpenTelemetry drops what is measured before its listener is there.</summary>
    public void PrecreateSeries()
    {
        foreach (var cache in _caches)
        {
            foreach (var result in new[] { "hit", "miss", "error" })
            {
                _requests.Add(0, Tags(cache, result));
            }

            foreach (var result in new[] { "written", "refused", "error" })
            {
                _writes.Add(0, Tags(cache, result));
            }
        }
    }

    internal void Request(string cache, string result) => _requests.Add(1, Tags(cache, result));

    internal void Write(string cache, string result) => _writes.Add(1, Tags(cache, result));

    private static KeyValuePair<string, object?>[] Tags(string cache, string result) => [new("cache", cache), new("result", result)];
}
