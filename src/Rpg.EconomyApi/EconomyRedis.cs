using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Serialization;
using StackExchange.Redis;

namespace Rpg.EconomyApi;

/// <summary>
/// Spec economy-split E17: Economy's caches, in the shared Redis container under the prefix <c>economy:</c>. Connecting starts in
/// the background and never blocks startup; every key can be rebuilt from Postgres, so a caller that finds Redis unavailable
/// counts a cache error and goes on (F22). Short timeouts (1 s): a hung Redis costs a request or a payout batch at most that.
/// </summary>
public sealed class EconomyRedis(IConfiguration configuration) : IHostedService, IAsyncDisposable
{
    private Task<ConnectionMultiplexer>? _connecting;

    /// <summary>The database while connected; null while connecting or disconnected.</summary>
    public IDatabase? Database =>
        _connecting is { IsCompletedSuccessfully: true } task && task.Result.IsConnected ? task.Result.GetDatabase() : null;

    /// <summary>Errors that mean "Redis is unavailable": counted, never a failure of the caller.</summary>
    public static bool IsError(Exception ex) =>
        ex is RedisException or TimeoutException or ObjectDisposedException;

    /// <summary>
    /// Raised once connected, and again on every reconnect: a write lost while Redis was out of reach (an invalidation) is made
    /// good here (the catalog cache bumps its generation).
    /// </summary>
    public event Action? Connected;

    /// <summary>
    /// For an invalidation, which must not be dropped only because the connection is still being made: waits for the first
    /// connect (at most its 2 s timeout) and returns the database even while reconnecting (the command queues, then times out
    /// at 1 s). Null when Redis was never reached.
    /// </summary>
    public async Task<IDatabase?> DatabaseForWriteAsync()
    {
        if (_connecting is not { } connecting)
        {
            return null;
        }

        try
        {
            return (await connecting).GetDatabase();
        }
        catch (Exception ex) when (IsError(ex) || ex is OperationCanceledException)
        {
            return null;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var options = ConfigurationOptions.Parse(
            configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("ConnectionStrings:Redis is not configured."));
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 2000;
        options.SyncTimeout = 1000;
        options.AsyncTimeout = 1000;
        options.ClientName = "rpg-economy";
        _connecting = ConnectionMultiplexer.ConnectAsync(options);
        _ = _connecting.ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully)
            {
                return;
            }

            task.Result.ConnectionRestored += (_, _) => Connected?.Invoke();
            if (task.Result.IsConnected)
            {
                Connected?.Invoke();
            }
        }, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_connecting is { IsCompletedSuccessfully: true } task)
        {
            await task.Result.DisposeAsync();
        }
    }
}

/// <summary>Economy's Redis keys (spec economy-split 3.8). Never ownership or currency as the source of an answer that charges.</summary>
public static class EconomyKeys
{
    /// <summary>The wallet read model, 60 s; deleted after a payout or a card action.</summary>
    public static string Wallet(Guid playerId) => $"economy:wallet:{playerId:D}";
}

/// <summary>Cache-aside for <c>economy:wallet:{playerId}</c>, 60 s (spec settlement-outbox 3.5). Any Redis error is a counted miss.</summary>
public sealed class WalletCache(EconomyRedis redis, EconomyMetrics metrics, ILogger<WalletCache> logger)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);

    public async Task<WalletResponse?> GetAsync(Guid playerId)
    {
        if (redis.Database is not { } db)
        {
            return null;
        }

        try
        {
            var value = await db.StringGetAsync(EconomyKeys.Wallet(playerId));
            return value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<WalletResponse>(value.ToString(), RpgJson.Options);
        }
        catch (Exception ex) when (EconomyRedis.IsError(ex) || ex is JsonException)
        {
            metrics.CacheError("get");
            logger.LogDebug("Redis get of a wallet failed: {Message}", ex.Message);
            return null;
        }
    }

    public async Task SetAsync(Guid playerId, WalletResponse wallet)
    {
        if (redis.Database is not { } db)
        {
            return;
        }

        try
        {
            await db.StringSetAsync(EconomyKeys.Wallet(playerId), JsonSerializer.Serialize(wallet, RpgJson.Options), Ttl);
        }
        catch (Exception ex) when (EconomyRedis.IsError(ex))
        {
            metrics.CacheError("set");
            logger.LogDebug("Redis set of a wallet failed: {Message}", ex.Message);
        }
    }

    /// <summary>Deletes wallets' cached copies after a commit (fail open: a copy left behind expires with its TTL).</summary>
    public async Task InvalidateAsync(params Guid[] playerIds)
    {
        if (playerIds.Length == 0)
        {
            return;
        }

        if (await redis.DatabaseForWriteAsync() is not { } db)
        {
            metrics.CacheError("delete");
            return;
        }

        try
        {
            await db.KeyDeleteAsync([.. playerIds.Distinct().Select(p => (RedisKey)EconomyKeys.Wallet(p))]);
        }
        catch (Exception ex) when (EconomyRedis.IsError(ex))
        {
            metrics.CacheError("delete");
            logger.LogDebug("Redis delete of wallets failed (60 s TTL): {Message}", ex.Message);
        }
    }
}

/// <summary>
/// Cache-aside for the two catalog reads (spec card-collection 3.3): <c>economy:catalog:cards:{scope}</c> and
/// <c>economy:catalog:packs:{scope}</c>, 1 h. Writers bump <c>economy:catalog:gen:{scope}</c> and delete; a reader takes the
/// generation before it reads Postgres and caches only while it is unchanged, so a refill never brings back a replaced catalog.
/// Keys are scoped by the database they cache (two databases sharing one Redis, as the tests do, never serve each other's).
/// </summary>
public sealed class CatalogCache(EconomyRedis redis, NpgsqlDataSource dataSource, EconomyMetrics metrics, ILogger<CatalogCache> logger)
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
        if (redis.Database is not { } db)
        {
            return null;
        }

        try
        {
            var value = await db.StringGetAsync(Scoped(key));
            return value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<T>(value.ToString(), RpgJson.Options);
        }
        catch (Exception ex) when (EconomyRedis.IsError(ex) || ex is JsonException)
        {
            metrics.CacheError("get");
            logger.LogDebug("Redis get of {Key} failed: {Message}", key, ex.Message);
            return null;
        }
    }

    /// <summary>The catalog generation now (take it before reading Postgres), or null on a Redis error (then nothing is cached).</summary>
    public async Task<string?> GenerationAsync()
    {
        if (redis.Database is not { } db)
        {
            return null;
        }

        try
        {
            var value = await db.StringGetAsync(GenerationKey);
            return value.IsNullOrEmpty ? "0" : value.ToString();
        }
        catch (Exception ex) when (EconomyRedis.IsError(ex))
        {
            metrics.CacheError("get");
            logger.LogDebug("Redis get of the catalog generation failed: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>Caches the value if the catalog generation is still <paramref name="generation"/> (no writer since the read).</summary>
    public async Task SetAsync<T>(string key, T value, string? generation)
    {
        if (generation is null || redis.Database is not { } db)
        {
            return;
        }

        try
        {
            await db.ScriptEvaluateAsync(SetIfGenerationScript, [Scoped(key), GenerationKey],
                [JsonSerializer.Serialize(value, RpgJson.Options), (long)Ttl.TotalMilliseconds, generation]);
        }
        catch (Exception ex) when (EconomyRedis.IsError(ex))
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
        catch (Exception ex) when (EconomyRedis.IsError(ex))
        {
            metrics.CacheError("delete");
            logger.LogDebug("Redis delete of catalog keys failed: {Message}", ex.Message);
        }
    }
}
