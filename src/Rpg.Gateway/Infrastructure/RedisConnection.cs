using StackExchange.Redis;

namespace Rpg.Gateway.Infrastructure;

/// <summary>
/// The gateway's Redis multiplexer (spec api-gateway 3.3: rate limits and presence, both hints). Connecting starts in the background
/// at startup and never blocks it; the multiplexer reconnects on its own after the initial connect (abortConnect=false). The same
/// shape as Runs' own connection, which stays with Runs' caches.
/// </summary>
public sealed class RedisConnection(IConfiguration configuration) : IHostedService, IAsyncDisposable
{
    public const string ClientName = "rpg-gateway";

    private readonly TaskCompletionSource<ConnectionMultiplexer> _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<ConnectionMultiplexer>? _connecting;

    /// <summary>The multiplexer once the initial connect call has returned, otherwise null.</summary>
    public IConnectionMultiplexer? Multiplexer =>
        _connecting is { IsCompletedSuccessfully: true } task ? task.Result : null;

    /// <summary>The database, or <see cref="NotConnectedException"/> while the first connect hasn't returned.</summary>
    public IDatabase Database() => (Multiplexer ?? throw new NotConnectedException()).GetDatabase();

    /// <summary>Errors that mean "Redis is unavailable": callers count them and carry on, never fail.</summary>
    public static bool IsError(Exception ex) =>
        ex is RedisException or NotConnectedException or TimeoutException or ObjectDisposedException;

    /// <summary>Runs <paramref name="action"/> once the initial connect call has returned; never if it fails (the Redis spans).</summary>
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
        options.ClientName = ClientName;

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

/// <summary>The multiplexer's first connect hasn't returned yet.</summary>
public sealed class NotConnectedException() : Exception("Redis has not connected yet.");
