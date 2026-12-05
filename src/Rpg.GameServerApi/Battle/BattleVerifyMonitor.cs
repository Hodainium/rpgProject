using Microsoft.Extensions.Options;
using Rpg.Contracts.Battle;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Presence;
using Rpg.GameServerApi.Runs;

namespace Rpg.GameServerApi.Battle;

/// <summary>
/// Recomputes rpg_battles_unverified, rpg_battle_oldest_unverified_age_seconds, the step gauges (Postgres) and
/// rpg_verify_consumer_lag, rpg_verify_dlq_messages and rpg_kafka_partitions (the Kafka admin client, spec kafka-jobs 5.1)
/// every <c>Monitors:Interval</c> (spec battle-verify 5). A dependency that is down keeps its last value.
/// </summary>
public sealed class BattleVerifyMonitor(RunStore store, KafkaConnection kafka, RpgMetrics metrics,
    IOptions<MonitorOptions> options, TimeProvider clock, ILogger<BattleVerifyMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.Interval);
        do
        {
            await CountOnceAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task CountOnceAsync(CancellationToken ct)
    {
        try
        {
            var (count, oldest) = await store.UnverifiedAsync(ct);
            metrics.SetBattlesUnverified(count, oldest is null ? 0 : (clock.GetUtcNow() - oldest.Value).TotalSeconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Unverified battles not counted: {Message}", ex.Message);
        }

        try
        {
            var (steps, oldestStep) = await store.PendingStepsAsync(ct);
            metrics.SetStepsPending(steps, oldestStep is null ? 0 : (clock.GetUtcNow() - oldestStep.Value).TotalSeconds);
            metrics.SetGemsPending(await store.PendingGemsAsync(ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Pending steps not counted: {Message}", ex.Message);
        }

        try
        {
            // Spec kafka-jobs K9: the lag from the admin client (end offsets minus the group's committed offsets), no exporter.
            if (!kafka.IsHealthy)
            {
                return;
            }

            var options = kafka.Options;
            var partitions = kafka.Partitions;
            foreach (var topic in Rpg.Verification.VerifyKafka.AllTopics(options))   // game-analytics: the fact topics too
            {
                metrics.SetKafkaPartitions(topic.Name, partitions.GetValueOrDefault(topic.Name));   // 0: the topic is missing (F15)
            }

            long Sum(IReadOnlyDictionary<int, PartitionOffsets> offsets) => offsets.Values.Sum(o => o.Work);
            if (partitions.TryGetValue(VerifyTopics.Steps, out var steps))
            {
                metrics.SetConsumerLag("steps", Sum(await KafkaOffsets.ReadAsync(kafka, options.Topic(VerifyTopics.Steps),
                    steps, options.Group(VerifyTopics.VerifierGroup))));
            }

            long retry = 0;
            foreach (var tier in VerifyTopics.RetryTiers)
            {
                if (partitions.TryGetValue(tier.Topic, out var count))
                {
                    retry += Sum(await KafkaOffsets.ReadAsync(kafka, options.Topic(tier.Topic), count,
                        options.Group(VerifyTopics.RetryGroup)));
                }
            }

            metrics.SetConsumerLag("retry", retry);
            if (partitions.TryGetValue(VerifyTopics.DeadLetter, out var dlq))
            {
                // Nobody consumes the DLQ: everything kept is "in" it.
                var offsets = await KafkaOffsets.ReadAsync(kafka, options.Topic(VerifyTopics.DeadLetter), dlq, null);
                metrics.SetDlqMessages(offsets.Values.Sum(o => Math.Max(0, o.End - o.Earliest)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Kafka lag not read: {Message}", ex.Message);
        }
    }
}
