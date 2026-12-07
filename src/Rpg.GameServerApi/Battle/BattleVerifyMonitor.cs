using Microsoft.Extensions.Options;
using Rpg.Contracts.Battle;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Presence;
using Rpg.GameServerApi.Runs;

namespace Rpg.GameServerApi.Battle;

/// <summary>
/// Recomputes rpg_battles_unverified, rpg_battle_oldest_unverified_age_seconds, the step gauges (Postgres) and
/// rpg_verify_dlq_messages (Postgres since the economy-split review), rpg_verify_consumer_lag and rpg_kafka_partitions (the
/// Kafka admin client, spec kafka-jobs 5.1)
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
            metrics.SetDlqMessages(await store.DeadLetteredStepsAsync(ct));
            metrics.SetRunsAwaitingFinalFact(await store.AwaitingFinalFactCountAsync(ct));   // F26: for the operator reject
            // The parked tables (the host only sets the gauges on a redrive): what VerdictsParked and EconomyPayoutsParked read.
            var (verdicts, payouts) = await store.ParkedAsync(ct);
            ((IFactConsumerMetrics)metrics).SetParked(verdicts);
            metrics.EconomyRuns.SetParked(payouts);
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

            // Every offset first (steps; retry: the three tiers; verdicts: Runs' own consumer, spec economy-split 5), then one
            // read_committed peek for the small lags.
            var read = new List<(string Label, string Topic, IReadOnlyDictionary<int, PartitionOffsets> Offsets)>();
            async Task ReadAsync(string label, string topic, string group)
            {
                if (partitions.TryGetValue(topic, out var count))
                {
                    read.Add((label, options.Topic(topic), await KafkaOffsets.ReadAsync(kafka, options.Topic(topic), count, options.Group(group))));
                }
            }

            await ReadAsync("steps", VerifyTopics.Steps, VerifyTopics.VerifierGroup);
            foreach (var tier in VerifyTopics.RetryTiers)
            {
                await ReadAsync("retry", tier.Topic, VerifyTopics.RetryGroup);
            }

            await ReadAsync("verdicts", VerifyTopics.Verdicts, VerifyTopics.VerdictsGroup);
            await ReadAsync("economy-runs", Rpg.Contracts.Facts.FactTopics.RunVerified, Rpg.Contracts.Facts.EconomyRunFacts.Group);   // the payouts (PR 3)

            // Review (user 2026-12-06): these topics are written in Kafka transactions (the workers, the retry relay), and a
            // commit marker takes an offset no consumer offset ever passes, so a partition's lag read 1 or 2 for ever once
            // its last transaction committed. A partition whose lag is 2 or less is peeked with a read_committed reader (the
            // stale-step sweeper's KafkaConnection.Drained) and counts 0 when nothing is left to read; a larger lag is
            // reported as it is (under load it can still count a marker per transaction; the alerts read Postgres).
            var small = read.SelectMany(r => r.Offsets.Where(kv => kv.Value.Work is > 0 and <= 2)
                    .Select(kv => (new Confluent.Kafka.TopicPartition(r.Topic, kv.Key), Math.Max(kv.Value.Committed, kv.Value.Earliest), kv.Value.End)))
                .ToList();
            var drained = small.Count == 0 ? [] : await Task.Run(() => kafka.Drained(small, TimeSpan.FromSeconds(2)), ct);
            foreach (var label in read.Select(r => r.Label).Distinct())
            {
                metrics.SetConsumerLag(label, read.Where(r => r.Label == label).Sum(r => r.Offsets.Sum(kv =>
                    drained.Contains(new Confluent.Kafka.TopicPartition(r.Topic, kv.Key)) ? 0 : kv.Value.Work)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Kafka lag not read: {Message}", ex.Message);
        }
    }
}
