using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Redis;
using StackExchange.Redis;

namespace Rpg.EconomyApi;

/// <summary>
/// Cache-aside for the two catalog reads (spec card-collection 3.3): <c>economy:catalog:cards:{scope}</c> and
/// <c>economy:catalog:packs:{scope}</c>, 1 h. Writers bump <c>economy:catalog:gen:{scope}</c> and delete; a reader takes the
/// generation before it reads Postgres and caches only while it is unchanged, so a refill never brings back a replaced catalog.
/// Economy's own Redis (spec read-optimization RS1); every key can be rebuilt from Postgres, so an unavailable Redis is a counted miss.
/// Keys are scoped by the database they cache (two databases sharing one Redis, as the tests do, never serve each other's).
/// </summary>
public sealed class CatalogCache(RedisConnection redis, NpgsqlDataSource dataSource, EconomyMetrics metrics, ILogger<CatalogCache> logger)
{
    public const string CardsKey = "economy:catalog:cards";
    public const string PacksKey = "economy:catalog:packs";

    /// <summary>Subscribes to (re)connects: an invalidation lost while Redis was out of reach is made good then (review, 4a).</summary>
    public void Start() => redis.Connected += () => _ = InvalidateAsync(CardsKey, PacksKey);
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    private const string SetIfGenerationScript = """
        local current = redis.call('GET', KEYS[2]) or '0'
        if current ~= ARGV[3] then return 0 end
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
        return 1
        """;

    private readonly string _scope = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database ?? "";

    /// <summary>The Redis key for a catalog key name, scoped by database.</summary>
    public string Scoped(string key) => $"{key}:{_scope}";

    private string GenerationKey => $"economy:catalog:gen:{_scope}";

    public async Task<T?> GetAsync<T>(string key) where T : class
    {
        if (redis.DatabaseIfConnected is not { } db)
        {
            return null;
        }

        try
        {
            var value = await db.StringGetAsync(Scoped(key));
            return value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<T>(value.ToString(), RpgJson.Options);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex) || ex is JsonException)
        {
            metrics.CacheError("get");
            logger.LogDebug("Redis get of {Key} failed: {Message}", key, ex.Message);
            return null;
        }
    }

    /// <summary>The catalog generation now (take it before reading Postgres), or null on a Redis error (then nothing is cached).</summary>
    public async Task<string?> GenerationAsync()
    {
        if (redis.DatabaseIfConnected is not { } db)
        {
            return null;
        }

        try
        {
            var value = await db.StringGetAsync(GenerationKey);
            return value.IsNullOrEmpty ? "0" : value.ToString();
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("get");
            logger.LogDebug("Redis get of the catalog generation failed: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>Caches the value if the catalog generation is still <paramref name="generation"/> (no writer since the read).</summary>
    public async Task SetAsync<T>(string key, T value, string? generation)
    {
        if (generation is null || redis.DatabaseIfConnected is not { } db)
        {
            return;
        }

        try
        {
            await db.ScriptEvaluateAsync(SetIfGenerationScript, [Scoped(key), GenerationKey],
                [JsonSerializer.Serialize(value, RpgJson.Options), (long)Ttl.TotalMilliseconds, generation]);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("set");
            logger.LogDebug("Redis set of {Key} failed: {Message}", key, ex.Message);
        }
    }

    /// <summary>After a catalog write committed: bumps the generation, then deletes the keys.</summary>
    public async Task InvalidateAsync(params string[] keys)
    {
        if (await redis.DatabaseForWriteAsync() is not { } db)
        {
            metrics.CacheError("delete");
            return;
        }

        try
        {
            await db.StringIncrementAsync(GenerationKey);
            await db.KeyDeleteAsync([.. keys.Select(k => (RedisKey)Scoped(k))]);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("delete");
            logger.LogDebug("Redis delete of catalog keys failed: {Message}", ex.Message);
        }
    }
}
