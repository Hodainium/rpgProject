using StackExchange.Redis;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics G9: the Redis the leaderboards live in (the API's Redis, keys under <c>Analytics:RedisKeyPrefix</c>).
/// Connecting starts in the background and never blocks startup; the multiplexer reconnects on its own. Nothing here is the
/// source of correctness: every board is rebuilt from Postgres (F4), so a caller that finds Redis unavailable counts it and
/// goes on.
/// </summary>
public sealed class AnalyticsRedis(IConfiguration configuration) : IHostedService, IAsyncDisposable
{
    private Task<ConnectionMultiplexer>? _connecting;

    /// <summary>The database while connected; null while connecting or disconnected. <c>ConnectionStrings:Redis</c> is
    /// required (as in the API): a missing one fails the start, an unreachable Redis only degrades.</summary>
    public IDatabase? Database =>
        _connecting is { IsCompletedSuccessfully: true } task && task.Result.IsConnected ? task.Result.GetDatabase() : null;

    /// <summary>Errors that mean "Redis is unavailable": counted, never a failure of the caller.</summary>
    public static bool IsError(Exception ex) =>
        ex is RedisException or TimeoutException or ObjectDisposedException;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var options = ConfigurationOptions.Parse(
            configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("ConnectionStrings:Redis is not configured."));
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 2000;
        options.ClientName = "rpg-analytics";
        _connecting = ConnectionMultiplexer.ConnectAsync(options);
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
