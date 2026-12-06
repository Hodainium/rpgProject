using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Rpg.Contracts.Serialization;

namespace Rpg.Analytics;

/// <summary>The analytics database answers (F7: readiness reports it down while the consumer holds and retries).</summary>
public sealed class AnalyticsPostgresCheck(NpgsqlDataSource dataSource, FactConsumerHost<FactProjector> consumer) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            command.CommandTimeout = 2;
            await command.ExecuteScalarAsync(ct);
            return consumer.Paused
                ? HealthCheckResult.Degraded("reachable, but the consumer still holds a batch from an outage")
                : HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            return HealthCheckResult.Unhealthy($"the analytics database is unreachable: {ex.Message}");
        }
    }
}

/// <summary>The broker answered the monitor recently.</summary>
public sealed class AnalyticsKafkaCheck(AnalyticsMonitor monitor, TimeProvider clock) : IHealthCheck
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(monitor.KafkaSeenAt is { } seen && clock.GetUtcNow() - seen < Fresh
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("the broker has not answered within a minute"));
}

/// <summary>Redis answers (G9): only the leaderboards use it, and they fall back to Postgres, so this degrades readiness.</summary>
public sealed class AnalyticsRedisCheck(AnalyticsRedis redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (redis.Database is not { } db)
        {
            return HealthCheckResult.Degraded("Redis is not connected: leaderboards are served from Postgres");
        }

        try
        {
            await db.PingAsync();
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (AnalyticsRedis.IsError(ex))
        {
            return HealthCheckResult.Degraded($"Redis does not answer: {ex.Message}");
        }
    }
}

public static class AnalyticsHealth
{
    public const string ReadyTag = "ready";

    /// <summary>/health/live: no dependency checks. /health/ready: per-check JSON report (as the API).</summary>
    public static void MapAnalyticsHealth(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).DisableHttpMetrics();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(ReadyTag),
            ResponseWriter = (context, report) =>
            {
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    status = report.Status,
                    totalDurationMs = (int)report.TotalDuration.TotalMilliseconds,
                    checks = report.Entries.Select(e => new
                    {
                        name = e.Key,
                        status = e.Value.Status,
                        description = e.Value.Description,
                        durationMs = (int)e.Value.Duration.TotalMilliseconds,
                    }),
                }, RpgJson.Options));
            },
        }).DisableHttpMetrics();
    }
}
