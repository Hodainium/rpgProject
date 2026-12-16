using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Rpg.Contracts.Serialization;
using Rpg.Gateway.Infrastructure;

namespace Rpg.Gateway.Health;

/// <summary>
/// Spec api-gateway GW10: the gateway is ready once it started (it starts only with a valid route table). Redis is <c>Degraded</c>
/// at worst (limits fail open, presence is skipped), and no upstream is part of readiness: one service down must never take the
/// whole edge out of a load balancer's rotation.
/// </summary>
public static class GatewayHealth
{
    public const string ReadyTag = "ready";

    public static void MapGatewayHealth(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
            .DisableHttpMetrics();

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains(ReadyTag),
                ResponseWriter = WriteReportAsync,
                ResultStatusCodes =
                {
                    [HealthStatus.Healthy] = StatusCodes.Status200OK,
                    [HealthStatus.Degraded] = StatusCodes.Status200OK,
                    [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
                },
            })
            .DisableHttpMetrics();
    }

    private static Task WriteReportAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        var body = new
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
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(body, RpgJson.Options));
    }
}

/// <summary>Redis is a hint here: registered with failureStatus Degraded, never Unhealthy.</summary>
public sealed class RedisHealthCheck(RedisConnection redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        if (redis.Multiplexer is not { IsConnected: true } multiplexer)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Redis not connected.");
        }

        try
        {
            await multiplexer.GetDatabase().PingAsync().WaitAsync(ct);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Redis PING failed.", ex);
        }
    }
}
