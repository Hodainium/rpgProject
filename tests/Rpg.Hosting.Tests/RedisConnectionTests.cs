using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Rpg.Hosting.Redis;
using Testcontainers.Redis;

namespace Rpg.Hosting.Tests;

/// <summary>Spec read-optimization 3.5: the connection the gateway and Economy share. It never blocks a start, and a Redis that is away
/// or hung costs a caller at most the 1 s timeout.</summary>
public sealed class RedisConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RedisConnection Connection(string? address) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Redis"] = address }).Build(),
        "rpg-test");

    [Fact]
    public void Options_KeepTheAddress_AndSetTheSharedTimeouts()
    {
        var options = RedisConnection.Options("127.0.0.1:6380,defaultDatabase=3,abortConnect=true", "rpg-economy");
        Assert.Equal((1000, 1000, 2000), (options.AsyncTimeout, options.SyncTimeout, options.ConnectTimeout));
        Assert.Equal((false, 3, "rpg-economy"), (options.AbortOnConnectFail, options.DefaultDatabase, options.ClientName));
    }

    [Fact]
    public async Task NoConnectionString_FailsTheStart()
    {
        await using var redis = Connection(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => redis.StartAsync(Ct));
    }

    [Fact]
    public async Task Unreachable_TheStartReturnsAtOnce_AndNothingIsConnected()
    {
        await using var redis = Connection(StackFixture.Unreachable.Redis);
        Assert.IsType<NotConnectedException>(Record.Exception(() => redis.Database()));   // before the start
        var clock = Stopwatch.StartNew();
        await redis.StartAsync(Ct);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"the start took {clock.Elapsed}");
        Assert.Null(redis.DatabaseIfConnected);
    }

    /// <summary>F2: a Redis that accepts and never answers (a paused container) ends each call as an "unavailable" error in about
    /// 1 s; it is used again once it is back.</summary>
    [Fact]
    public async Task AHungRedis_CostsACallAboutASecond_AndIsUsedAgainAfterwards()
    {
        await using var container = new RedisBuilder(StackFixture.RedisImage).Build();
        await container.StartAsync(Ct);
        await using var redis = Connection(container.GetConnectionString());
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        redis.Connected += () => connected.TrySetResult();
        await redis.StartAsync(Ct);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.NotNull(redis.DatabaseIfConnected);
        await redis.Database().StringSetAsync("k", "v");

        await container.PauseAsync(Ct);
        var clock = Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => redis.Database().StringGetAsync("k"));
        clock.Stop();
        await container.UnpauseAsync(Ct);

        Assert.True(error is not null && RedisConnection.IsError(error), $"not an unavailable error: {error}");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"the call took {clock.Elapsed}");   // StackExchange checks timeouts once per second
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            try
            {
                Assert.Equal("v", (string?)await redis.Database().StringGetAsync("k"));
                return;
            }
            catch (Exception ex) when (RedisConnection.IsError(ex) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200, Ct);
            }
        }
    }
}
