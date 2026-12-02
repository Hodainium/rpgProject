using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using Rpg.GameServerApi.Infrastructure;

namespace Rpg.GameServerApi.Health;

/// <summary>Postgres is the source of truth: unreachable means Unhealthy.</summary>
public sealed class PostgresHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        try
        {
            await using var command = dataSource.CreateCommand("SELECT 1");
            await command.ExecuteScalarAsync(ct);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Postgres unreachable.", ex);
        }
    }
}

/// <summary>Redis is never the source of correctness: registered with failureStatus Degraded.</summary>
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

/// <summary>
/// Spec kafka-jobs 6: verification can't proceed without the broker. Kafka is pull based and has no connection to watch,
/// so the check reads the connection's last metadata answer (refreshed every 2 s) and whether the job topics were created at
/// startup. A topic deleted later is an alert (VerifyTopicMissing), not unreadiness: uploads still commit.
/// </summary>
public sealed class KafkaHealthCheck(KafkaConnection kafka) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default) =>
        Task.FromResult(kafka.IsHealthy
            ? HealthCheckResult.Healthy()
            : new HealthCheckResult(context.Registration.FailureStatus, "Kafka unreachable, or the job topics were never created."));
}
