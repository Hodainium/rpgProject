using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rpg.Contracts.Serialization;
using StackExchange.Redis;

namespace Rpg.Hosting.Redis;

/// <summary>What became of a <see cref="VersionedCache{T}.PutAsync"/>. <see cref="Error"/> may still have been written.</summary>
public enum CachePut
{
    Written,
    Refused,
    Error,
}

/// <summary>
/// Spec read-optimization 3.4, 3.5: entries that carry the version of the row they were read from, as a hash <c>{v, json}</c> with no
/// TTL. A put never replaces a newer version, so a slow reader cannot bring an old value back. Never throws for Redis or for an
/// entry it cannot read: the caller goes to Postgres.
/// </summary>
/// <param name="name">The metrics' <c>cache</c> label.</param>
public sealed class VersionedCache<T>(RedisConnection redis, CacheBreaker breaker, CacheMetrics metrics, string name, ILogger logger)
    where T : class
{
    // An entry that is no hash, or whose version is no number, is not ours to compare with: it is replaced (F9).
    private const string PutScript = """
        local cached = redis.pcall('HGET', KEYS[1], 'v')
        if type(cached) == 'table' then
          redis.call('DEL', KEYS[1])
          cached = false
        end
        local version = cached and tonumber(cached)
        if version and version > tonumber(ARGV[1]) and ARGV[3] == '0' then return 0 end
        redis.call('HSET', KEYS[1], 'v', ARGV[1], 'json', ARGV[2])
        return 1
        """;

    /// <summary>The cached value, or null: none, Redis unavailable, or an unreadable entry.</summary>
    public async Task<T?> ReadAsync(string key)
    {
        if (redis.DatabaseIfConnected is not { } db || !breaker.TryEnter())
        {
            metrics.Request(name, "error");
            return null;
        }

        try
        {
            var json = await db.HashGetAsync(key, "json");
            breaker.Succeeded();
            if (json.IsNull)
            {
                metrics.Request(name, "miss");
                return null;
            }

            var value = JsonSerializer.Deserialize<T>(json.ToString(), RpgJson.Options) ?? throw new JsonException("The entry is null.");
            metrics.Request(name, "hit");
            return value;
        }
        catch (Exception ex) when (RedisConnection.IsError(ex) || ex is JsonException)
        {
            Report(ex);
            metrics.Request(name, "error");
            logger.LogDebug("Cache read of {Key} failed: {Message}", key, ex.Message);
            return null;
        }
    }

    /// <summary>Stores <paramref name="value"/>, just read from Postgres at <paramref name="version"/>, unless a newer one is there.</summary>
    /// <param name="evenIfNewer">Replaces a newer one too: only for an entry known to be of another history (a restored database).</param>
    public async Task<CachePut> PutAsync(string key, long version, T value, bool evenIfNewer = false)
    {
        if (redis.DatabaseIfConnected is not { } db || !breaker.TryEnter())
        {
            metrics.Write(name, "error");
            return CachePut.Error;
        }

        try
        {
            var written = (long)await db.ScriptEvaluateAsync(PutScript, [key],
                [version.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(value, RpgJson.Options), evenIfNewer ? 1 : 0]) == 1;
            breaker.Succeeded();
            metrics.Write(name, written ? "written" : "refused");
            return written ? CachePut.Written : CachePut.Refused;
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            Report(ex);
            metrics.Write(name, "error");
            logger.LogDebug("Cache write of {Key} failed: {Message}", key, ex.Message);
            return CachePut.Error;
        }
    }

    /// <summary>An error Redis itself answered with, or an entry that is no JSON, means Redis is there: only silence opens the breaker.</summary>
    private void Report(Exception ex)
    {
        if (ex is RedisServerException)
        {
            breaker.Succeeded();
        }
        else if (ex is not JsonException)
        {
            breaker.Failed();
        }
    }
}
