using StackExchange.Redis;

namespace Rpg.GameServerApi.Infrastructure;

/// <summary>
/// Owns the Redis multiplexer. Connecting starts in the background at startup and never blocks it;
/// the multiplexer reconnects on its own after the initial connect (abortConnect=false).
/// </summary>
/// <param name="clientName">The name Redis shows for the connection (CLIENT LIST).</param>
/// <param name="commandTimeoutMs">Above 0: the connect, sync and async timeouts (the client's own default is 5 s).</param>
public class RedisConnection(IConfiguration configuration, string clientName = "rpg-game-server-api", int commandTimeoutMs = 0)
    : IHostedService, IAsyncDisposable
{
    private readonly TaskCompletionSource<ConnectionMultiplexer> _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<ConnectionMultiplexer>? _connecting;

    /// <summary>The multiplexer once the initial connect call has returned, otherwise null.</summary>
    public IConnectionMultiplexer? Multiplexer =>
        _connecting is { IsCompletedSuccessfully: true } task ? task.Result : null;

    /// <summary>The database, or <see cref="NotConnectedException"/> while the first connect hasn't returned.</summary>
    public IDatabase Database() => (Multiplexer ?? throw new NotConnectedException()).GetDatabase();

    /// <summary>Errors that mean "Redis is unavailable": callers count them and fall back, never fail.</summary>
    public static bool IsError(Exception ex) =>
        ex is RedisException or NotConnectedException or TimeoutException or ObjectDisposedException;

    /// <summary>
    /// Runs <paramref name="action"/> once the initial connect call has returned (at once if it already has); never if
    /// it fails. For things that attach to the multiplexer, such as the Redis trace instrumentation.
    /// </summary>
    public void WhenConnected(Action<IConnectionMultiplexer> action) =>
        _connected.Task.ContinueWith(task => action(task.Result), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var options = ConfigurationOptions.Parse(
            configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("ConnectionStrings:Redis is not configured."));
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 2000;
        options.ClientName = clientName;
        if (commandTimeoutMs > 0)
        {
            options.ConnectTimeout = options.SyncTimeout = options.AsyncTimeout = commandTimeoutMs;
        }

        _connecting = ConnectionMultiplexer.ConnectAsync(options);
        _connecting.ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully)
            {
                _connected.TrySetResult(task.Result);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (Multiplexer is { } multiplexer)
        {
            await multiplexer.DisposeAsync();
        }
    }
}

/// <summary>
/// Spec economy-split (review, user 2026-12-06): the verdict consumer's own multiplexer, with 1 s timeouts (as the worker had
/// before the move). The consumer applies verdicts one after another; on the API's shared client a Redis that is connected but
/// hung would cost 5 s a call and stall the consumer past its poll interval, and its slow calls would queue behind the
/// requests' (and theirs behind its).
/// </summary>
public sealed class VerdictRedisConnection(IConfiguration configuration)
    : RedisConnection(configuration, "rpg-game-server-api-verdicts", 1000);

/// <summary>The multiplexer's first connect hasn't returned yet.</summary>
public sealed class NotConnectedException() : Exception("Redis has not connected yet.");
