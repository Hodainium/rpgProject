using System.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics G7, G20: refreshes the materialized views <c>CONCURRENTLY</c> every <c>Analytics:RefreshInterval</c>,
/// on one replica only. The one is whichever holds a session-level advisory lock on a <b>dedicated</b> connection (opened
/// outside the pool and kept for the service's life): a session lock on a pooled connection would be released or leaked
/// unpredictably when the connection went back to the pool. If that connection drops, the lock goes with it: this replica
/// stops refreshing and tries to take the lock again, and another replica may take it first.
/// </summary>
public sealed class ViewRefresher(IConfiguration configuration, IOptions<AnalyticsOptions> options, AnalyticsMigrations migrations,
    Leaderboards leaderboards, AnalyticsMetrics metrics, TimeProvider clock, ILogger<ViewRefresher> logger) : BackgroundService
{
    /// <summary>"rpg-rfsh" in ASCII.</summary>
    public const long LockKey = 0x7270672D72667368;

    /// <summary>The dedicated connection's application name, so an operator (and the G20 test) can find it.</summary>
    public const string ApplicationName = "rpg-analytics-refresher";

    /// <summary>The views of the run facts (spec game-analytics 3.5).</summary>
    public static readonly IReadOnlyList<string> RunViews =
    [
        "agg_characters", "agg_parties", "agg_moves", "agg_items", "agg_events", "agg_runs", "agg_encounters", "agg_live_hourly",
    ];

    /// <summary>The views of the economy and challenge facts (spec analytics-economy 3.3).</summary>
    public static readonly IReadOnlyList<string> EconomyViews =
    [
        "agg_packs", "agg_pulls", "agg_cards", "agg_currency", "agg_challenges", "agg_balances", "agg_gifts",
    ];

    /// <summary>Every materialized view, in refresh order (the <c>view</c> label of <c>rpg_analytics_refresh_seconds</c>).</summary>
    public static readonly IReadOnlyList<string> Views = [.. RunViews, .. EconomyViews];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private NpgsqlConnection? _connection;

    /// <summary>True while this replica holds the refresher's lock.</summary>
    public bool HoldsLock => _connection is { State: System.Data.ConnectionState.Open };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.RefreshEnabled)
        {
            logger.LogInformation("The view refresher is off (Analytics:RefreshEnabled)");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshNowAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("The views were not refreshed ({Message}); next try in {Interval}", ex.Message,
                    options.Value.RefreshInterval);
            }

            try
            {
                await Task.Delay(options.Value.RefreshInterval, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Takes the lock if it can and refreshes every view. Returns false when another replica holds the lock (nothing done).
    /// </summary>
    public async Task<bool> RefreshNowAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await migrations.EnsureMigratedAsync(ct);
            if (!await HoldLockAsync(ct))
            {
                return false;
            }

            try
            {
                foreach (var view in Views)
                {
                    var started = Stopwatch.GetTimestamp();
                    await using var refresh = new NpgsqlCommand($"REFRESH MATERIALIZED VIEW CONCURRENTLY {view}", _connection)
                    {
                        CommandTimeout = 300,
                    };
                    await refresh.ExecuteNonQueryAsync(ct);
                    metrics.Refreshed(view, Stopwatch.GetElapsedTime(started));
                }

                await using var mark = new NpgsqlCommand(
                    "UPDATE view_refreshes SET refreshed_at = now() WHERE id = 1 RETURNING refreshed_at", _connection);
                metrics.SetRefreshedAt(new DateTimeOffset((DateTime)(await mark.ExecuteScalarAsync(ct))!, TimeSpan.Zero));
            }
            catch (Exception ex) when (ex is NpgsqlException { IsTransient: true } or TimeoutException or IOException
                                           || _connection?.State != System.Data.ConnectionState.Open)
            {
                await DropConnectionAsync();   // the lock went with the connection, or may have
                throw;
            }

            // G17, F4: every board rebuilt from Postgres, which heals a lost write, a flushed Redis and a streak written out of
            // order by another replica. Under the lock too, so one replica rebuilds. A failure here never fails the refresh.
            try
            {
                await leaderboards.RebuildAllAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("The leaderboards were not rebuilt ({Message}); next try at the next refresh", ex.Message);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Opens the dedicated connection and takes the lock, unless both are already held.</summary>
    private async Task<bool> HoldLockAsync(CancellationToken ct)
    {
        if (_connection is { State: System.Data.ConnectionState.Open })
        {
            try
            {
                await using var ping = new NpgsqlCommand("SELECT 1", _connection);
                await ping.ExecuteScalarAsync(ct);
                return true;
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or TimeoutException)
            {
                logger.LogWarning("The refresher's connection dropped ({Message}): the lock is gone", ex.Message);
                await DropConnectionAsync();
            }
        }

        await DropConnectionAsync();
        var builder = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Analytics"))
        {
            Pooling = false,
            ApplicationName = ApplicationName,
            KeepAlive = 30,
        };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var take = new NpgsqlCommand($"SELECT pg_try_advisory_lock({LockKey})", connection);
            if ((bool)(await take.ExecuteScalarAsync(ct))!)
            {
                _connection = connection;
                logger.LogInformation("This replica refreshes the views (it holds the refresher's lock)");
                return true;
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();   // another replica refreshes
        return false;
    }

    private async Task DropConnectionAsync()
    {
        if (_connection is { } connection)
        {
            _connection = null;
            await connection.DisposeAsync();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await DropConnectionAsync();   // closing the session releases the lock at once
    }
}
