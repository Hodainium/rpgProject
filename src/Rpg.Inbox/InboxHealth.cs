using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Rpg.Contracts.Serialization;

namespace Rpg.Inbox;

/// <summary>The Inbox's database answers (F8: readiness reports it down while the consumer holds and retries).</summary>
public sealed class InboxPostgresCheck(NpgsqlDataSource dataSource, FactConsumerHost<InboxFactsHandler> consumer,
    FactConsumerHost<InboxChallengeFactsHandler> challenges) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            command.CommandTimeout = 2;
            await command.ExecuteScalarAsync(ct);
            return consumer.Paused || challenges.Paused
                ? HealthCheckResult.Degraded("reachable, but the consumer still holds a batch from an outage")
                : HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy($"the inbox database is unreachable: {ex.Message}");
        }
    }
}

/// <summary>
/// Spec player-inbox 3.7, F8: the Inbox's database unreachable (a connect or I/O failure, not a server-side SQL error) answers 503
/// 1501 with a Retry-After, as Economy's handler: the game shows no prompts and a plain "Inbox" until the next poll.
/// </summary>
public sealed class PostgresUnavailableHandler(IProblemDetailsService problemDetails, ILogger<PostgresUnavailableHandler> logger)
    : IExceptionHandler
{
    public const string RetryAfterSeconds = "5";

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        if (exception is not NpgsqlException || exception is PostgresException)
        {
            return false;
        }

        logger.LogWarning("The inbox database is unavailable for {Path}: {Message}", context.Request.Path, exception.Message);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = RetryAfterSeconds;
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

public static class InboxHealth
{
    public const string ReadyTag = "ready";

    /// <summary>/health/live: no dependency checks. /health/ready: per-check JSON report (as the other services).</summary>
    public static void MapInboxHealth(this WebApplication app)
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
