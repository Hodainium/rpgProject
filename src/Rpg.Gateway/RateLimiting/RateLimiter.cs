using System.Globalization;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;
using Rpg.Gateway.Infrastructure;
using Rpg.Gateway.Observability;
using StackExchange.Redis;

namespace Rpg.Gateway.RateLimiting;

/// <summary>One token bucket: <c>Capacity</c> requests at once, refilled at <c>RefillPerSecond</c>.</summary>
public sealed class BucketOptions
{
    public double Capacity { get; set; }
    public double RefillPerSecond { get; set; }
}

/// <summary>
/// Configuration section <c>RateLimit</c> (spec server-authority 3.6; moved unchanged from Runs by spec api-gateway GW4). Buckets:
/// actions, runs, floors, reads (spec read-optimization RS10: a run's summary, polled at 0.5 per s at a run's end).
/// </summary>
public sealed class RateLimitOptions
{
    public const string Section = "RateLimit";
    public const string Actions = "actions";
    public const string Runs = "runs";
    public const string Floors = "floors";
    public const string Reads = "reads";

    /// <summary>The buckets a route may name (GW2's startup check refuses any other).</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal) { Actions, Runs, Floors, Reads };

    /// <summary>Per bucket; a bucket not configured uses <see cref="Default"/>.</summary>
    public Dictionary<string, BucketOptions> Buckets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public BucketOptions For(string bucket) => Buckets.GetValueOrDefault(bucket) ?? Default(bucket);

    /// <summary>Upload requests (not actions), run starts, run reads, stairs.</summary>
    public static BucketOptions Default(string bucket) => bucket switch
    {
        Actions => new BucketOptions { Capacity = 60, RefillPerSecond = 10 },
        Runs => new BucketOptions { Capacity = 5, RefillPerSecond = 0.1 },
        Reads => new BucketOptions { Capacity = 30, RefillPerSecond = 2 },
        _ => new BucketOptions { Capacity = 20, RefillPerSecond = 1 },
    };
}

/// <summary>
/// Per-player token buckets in Redis: <c>ratelimit:{playerId}:{bucket}</c>, a hash {tokens, updatedAt}, refilled and
/// taken in one Lua script on Redis's clock (atomic across gateway instances), expiring after 10 idle minutes. The same keys and
/// script Runs used before spec api-gateway, so the cutover resets no bucket.
/// Redis down → <b>fails open</b>: the request passes and <c>rpg_cache_errors_total{operation="ratelimit"}</c> counts it.
/// </summary>
public sealed class RateLimiter(RedisConnection redis, IOptions<RateLimitOptions> options, GatewayMetrics metrics,
    ILogger<RateLimiter> logger)
{
    public static readonly TimeSpan IdleTtl = TimeSpan.FromMinutes(10);

    // KEYS[1] bucket; ARGV[1] capacity; ARGV[2] refill per ms; ARGV[3] idle ttl ms. Returns {allowed, retryAfterMs}.
    private static readonly LuaScript TakeScript = LuaScript.Prepare("""
        local t = redis.call('TIME')
        local now = tonumber(t[1]) * 1000 + math.floor(tonumber(t[2]) / 1000)
        local capacity = tonumber(@capacity)
        local rate = tonumber(@rate)
        local state = redis.call('HMGET', @key, 'tokens', 'updatedAt')
        local tokens = tonumber(state[1])
        local updated = tonumber(state[2])
        if tokens == nil or updated == nil then
          tokens = capacity
          updated = now
        end
        tokens = math.min(capacity, tokens + math.max(0, now - updated) * rate)
        local allowed = 0
        local wait = 0
        if tokens >= 1 then
          tokens = tokens - 1
          allowed = 1
        else
          wait = math.ceil((1 - tokens) / rate)
        end
        redis.call('HSET', @key, 'tokens', tostring(tokens), 'updatedAt', tostring(now))
        redis.call('PEXPIRE', @key, @ttl)
        return {allowed, wait}
        """);

    public static string Key(Guid playerId, string bucket) => $"ratelimit:{playerId:D}:{bucket}";

    /// <summary>Null when the request may pass, else how long to wait.</summary>
    public async Task<TimeSpan?> TakeAsync(Guid playerId, string bucket)
    {
        var limits = options.Value.For(bucket);
        try
        {
            var result = (RedisResult[])(await redis.Database().ScriptEvaluateAsync(TakeScript, new
            {
                key = (RedisKey)Key(playerId, bucket),
                capacity = limits.Capacity.ToString(CultureInfo.InvariantCulture),
                rate = (limits.RefillPerSecond / 1000).ToString("R", CultureInfo.InvariantCulture),
                ttl = (long)IdleTtl.TotalMilliseconds,
            }))!;
            return (int)result[0] == 1 ? null : TimeSpan.FromMilliseconds((long)result[1]);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("ratelimit");
            logger.LogDebug("Rate limit not checked (failing open): {Message}", ex.Message);
            return null;
        }
    }
}

public static class RateLimitPipeline
{
    /// <summary>The route metadata key naming a route's bucket (spec api-gateway 3.1). A route without it is not limited.</summary>
    public const string BucketKey = "RateLimitBucket";

    /// <summary>
    /// GW4: in YARP's proxy pipeline, so after routing and authentication and <b>before</b> the request is forwarded: a refused
    /// request's body is never sent on. 429 <c>errorCode</c> 1201 with <c>Retry-After</c> in whole seconds, at least 1.
    /// </summary>
    public static IReverseProxyApplicationBuilder UseRateLimits(this IReverseProxyApplicationBuilder proxy)
    {
        proxy.Use(async (context, next) =>
        {
            if (context.GetReverseProxyFeature().Route.Config.Metadata?.GetValueOrDefault(BucketKey) is not { Length: > 0 } bucket
                || context.User.PlayerIdOrNull() is not { } playerId
                || await context.RequestServices.GetRequiredService<RateLimiter>().TakeAsync(playerId, bucket) is not { } wait)
            {
                await next();
                return;
            }

            context.RequestServices.GetRequiredService<GatewayMetrics>().RateLimited(bucket);
            var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many requests",
                detail: $"Rate limit for {bucket} reached; retry in {seconds} s.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RateLimited }).ExecuteAsync(context);
        });
        return proxy;
    }
}
