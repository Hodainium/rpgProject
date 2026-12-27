using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Redis;

namespace Rpg.EconomyApi;

/// <summary>Economy's database answers: without it no account call, payout or run start can be served (F21).</summary>
public sealed class EconomyPostgresCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            command.CommandTimeout = 2;
            await command.ExecuteScalarAsync(ct);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy($"the economy database is unreachable: {ex.Message}");
        }
    }
}

/// <summary>The card seeder's first pass is done: until then the run start answers 503 1501, so the instance is not ready.</summary>
public sealed class CatalogSeededCheck(CardSeedState state) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(state.Ready
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("the card catalog is not seeded yet: run starts are refused"));
}

/// <summary>Redis answers. Only caches live there (E17, F22), so this degrades readiness and never fails it.</summary>
public sealed class EconomyRedisCheck(RedisConnection redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (redis.DatabaseIfConnected is not { } db)
        {
            return HealthCheckResult.Degraded("Redis is not connected: the catalogs are read from Postgres");
        }

        try
        {
            await db.PingAsync();
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            return HealthCheckResult.Degraded($"Redis does not answer: {ex.Message}");
        }
    }
}

/// <summary>Publishes each check's status to <c>rpg_dependency_health</c>.</summary>
public sealed class EconomyHealthPublisher(EconomyMetrics metrics) : IHealthCheckPublisher
{
    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        foreach (var (name, entry) in report.Entries)
        {
            metrics.SetDependencyHealth(name, entry.Status);
        }

        return Task.CompletedTask;
    }
}

public static class EconomyHealth
{
    public const string ReadyTag = "ready";

    /// <summary>/health/live: no dependency checks. /health/ready: per-check JSON report (as the API).</summary>
    public static void MapEconomyHealth(this WebApplication app)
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

/// <summary>
/// Spec economy-split F21: Economy's database unreachable (a connect or I/O failure, not a server-side SQL error) answers 503
/// 1501 with a Retry-After, as the API's handler (spec server-authority 4) with Economy's code. Readiness already reports it.
/// </summary>
public sealed class PostgresUnavailableHandler(IProblemDetailsService problemDetails,
    ILogger<PostgresUnavailableHandler> logger) : Microsoft.AspNetCore.Diagnostics.IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (exception is not NpgsqlException || exception is PostgresException)
        {
            return false;
        }

        logger.LogWarning("Economy's database unavailable for {Path}: {Message}", context.Request.Path, exception.Message);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = EconomyResults.RetryAfterSeconds;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            Exception = exception,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable, Title = "Database unavailable",
                Extensions = { ["errorCode"] = Rpg.Contracts.Api.V1.ApiErrors.ServiceUnavailable },
            },
        });
    }
}
