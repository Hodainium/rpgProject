using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.GameServerApi.Tests.Infrastructure;
using StackExchange.Redis;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec economy-split (review, user 2026-12-06): the verdict consumer's Redis work. Its own connection has 1 s timeouts, and a
/// per-batch breaker skips the rest of a batch's cache work after the first Redis error, so a hung or lost Redis costs a batch
/// one timeout instead of one per call; the next batch tries again.
/// </summary>
[Collection(StackCollection.Name)]
public class VerdictCacheTests(StackFixture stack)
{
    private static async Task<(VerdictCache Cache, VerdictRedisConnection Redis)> CacheAsync(string connectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Redis"] = connectionString }).Build();
        var redis = new VerdictRedisConnection(configuration);
        await redis.StartAsync(CancellationToken.None);
        return (new VerdictCache(redis, NullLogger<VerdictCache>.Instance), redis);
    }

    [Fact]
    public async Task TheConsumersConnection_HasOneSecondTimeouts_AndItsOwnName()
    {
        var (_, redis) = await CacheAsync(stack.RedisConnectionString);
        await using var _ = redis;
        var connected = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        redis.WhenConnected(m => connected.TrySetResult(m));
        var multiplexer = await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var options = ConfigurationOptions.Parse(multiplexer.Configuration);
        Assert.Equal((1000, 1000, 1000), (options.ConnectTimeout, options.SyncTimeout, options.AsyncTimeout));
        Assert.Equal("rpg-game-server-api-verdicts", options.ClientName);
    }

    [Fact]
    public async Task AFailure_SkipsTheRestOfTheBatch_AndTheNextBatchTriesAgain()
    {
        var (cache, redis) = await CacheAsync(StackFixture.Unreachable.Redis);
        await using var _ = redis;
        cache.BeginBatch();

        Assert.False(await cache.InvalidateRunAsync(Guid.NewGuid(), Guid.NewGuid(), floors: true));
        Assert.True(cache.Tripped);
        Assert.False(await cache.InvalidateBattlesAsync(Guid.NewGuid(), [2, 3]));   // skipped: not tried again in this batch
        Assert.True(cache.Tripped);

        cache.BeginBatch();
        Assert.False(cache.Tripped);
        Assert.True(await cache.InvalidateBattlesAsync(Guid.NewGuid(), []));        // nothing to do needs no Redis
    }
}
