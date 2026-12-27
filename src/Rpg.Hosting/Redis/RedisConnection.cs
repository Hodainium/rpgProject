using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StackExchange.Redis;

namespace Rpg.Hosting.Redis;

/// <summary>
/// Spec read-optimization 3.5: a service's connection to its own Redis (<c>ConnectionStrings:Redis</c>; one instance per service, RS1).
/// Connecting starts in the background and never blocks startup; the multiplexer reconnects on its own. Nothing in Redis decides
/// anything, so a caller that finds it unavailable (<see cref="IsError"/>) counts it and goes on. Every call times out after 1 s: a
/// hung Redis costs a request at most that.
/// </summary>
public sealed class RedisConnection(IConfiguration configuration, string clientName) : IHostedService, IAsyncDisposable
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    private readonly TaskCompletionSource<ConnectionMultiplexer> _connected =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<ConnectionMultiplexer>? _connecting;

    /// <summary>The multiplexer once the initial connect call has returned (connected or not), otherwise null.</summary>
    public IConnectionMultiplexer? Multiplexer =>
        _connecting is { IsCompletedSuccessfully: true } task ? task.Result : null;

    /// <summary>The database while connected; null while connecting or disconnected.</summary>
    public IDatabase? DatabaseIfConnected => Multiplexer is { IsConnected: true } multiplexer ? multiplexer.GetDatabase() : null;

    /// <summary>The database, or <see cref="NotConnectedException"/> while the first connect hasn't returned.</summary>
    public IDatabase Database() => (Multiplexer ?? throw new NotConnectedException()).GetDatabase();

    /// <summary>
    /// For an invalidation, which must not be dropped only because the connection is still being made: waits for the first
    /// connect (at most its 2 s timeout) and returns the database even while reconnecting (the command queues, then times out
    /// at 1 s). Null when Redis was never reached. Only Economy's <c>CatalogCache</c> uses it; both go with spec read-optimization
    /// PR 4.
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

    /// <summary>Errors that mean "Redis is unavailable": counted, never a failure of the caller.</summary>
    public static bool IsError(Exception ex) =>
        ex is RedisException or NotConnectedException or TimeoutException or ObjectDisposedException;

    /// <summary>Raised once connected, and again on every reconnect: what was lost while Redis was out of reach is made good here.</summary>
    public event Action? Connected;

    /// <summary>Runs <paramref name="action"/> once the initial connect call has returned; never if it fails (the Redis spans).</summary>
    public void WhenConnected(Action<IConnectionMultiplexer> action) =>
        _connected.Task.ContinueWith(task => action(task.Result), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _connecting = ConnectionMultiplexer.ConnectAsync(Options(configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("ConnectionStrings:Redis is not configured."), clientName));
        _ = _connecting.ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully)
            {
                return;
            }

            _connected.TrySetResult(task.Result);
            task.Result.ConnectionRestored += (_, _) => Connected?.Invoke();
            if (task.Result.IsConnected)
            {
                Connected?.Invoke();
            }
        }, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    /// <summary>The connection string's options with the shared rules on top.</summary>
    internal static ConfigurationOptions Options(string connectionString, string clientName)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = (int)ConnectTimeout.TotalMilliseconds;
        options.SyncTimeout = (int)CallTimeout.TotalMilliseconds;
        options.AsyncTimeout = (int)CallTimeout.TotalMilliseconds;
        options.ClientName = clientName;
        return options;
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

public static class RedisConnectionServices
{
    /// <param name="clientName">The name the connection carries in Redis' <c>CLIENT LIST</c>.</param>
    public static IServiceCollection AddRedisConnection(this IServiceCollection services, string clientName)
    {
        services.AddSingleton(sp => new RedisConnection(sp.GetRequiredService<IConfiguration>(), clientName));
        services.AddHostedService(sp => sp.GetRequiredService<RedisConnection>());
        return services;
    }
}
