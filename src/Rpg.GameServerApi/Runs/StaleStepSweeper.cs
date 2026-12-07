using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.Verification;

namespace Rpg.GameServerApi.Runs;

/// <summary>Configuration section <c>Verify</c>: the stale-step sweeper (spec kafka-jobs 4.1, F20).</summary>
public sealed class StaleStepOptions
{
    public const string Section = "Verify";

    /// <summary>False stops the background loop (tests drive <see cref="StaleStepSweeper.SweepOnceAsync"/> themselves).</summary>
    public bool StaleStepSweeperEnabled { get; set; } = true;

    public TimeSpan StaleStepSweepInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Longer than a full retry hop (120 s) plus a replay (90 s), with room to spare (rule 2).</summary>
    public TimeSpan StaleStepMinAge { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The wait after the first rewrite, doubling per rewrite (rule 4: a guard against a bug in rule 3).</summary>
    public TimeSpan StaleStepBackoff { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan StaleStepBackoffCap { get; set; } = TimeSpan.FromHours(6);

    /// <summary>Rewrites per pass at most.</summary>
    public int StaleStepBatch { get; set; } = 100;
}

/// <summary>
/// Spec kafka-jobs 4.1 (F20): Postgres is the record, not the topic. A Pending step whose job is provably gone from Kafka
/// (retention expired while the workers were down, the broker lost data, the RabbitMQ cutover) gets a fresh job in the
/// outbox: the step redrive, done automatically. It is not a queue: it never acts because a backlog is long. A step is
/// written again only when
/// <list type="number">
/// <item>it is Pending, not dead-lettered, in its run's current epoch, and the run is Active or Verifying;</item>
/// <item>it is older than <c>Verify:StaleStepMinAge</c> and no unpublished outbox row exists for it;</item>
/// <item>every partition that could hold a copy of its job (its key's partition in <c>verify.steps</c> and in each retry
/// topic, from the producer's partitioner) has no work for its group, on two sweeps in a row: a job waiting, running (not
/// committed) or held in a tier always leaves its partition non-quiet;</item>
/// <item>its last rewrite is older than its backoff (10 min, doubling, capped at 6 h).</item>
/// </list>
/// One sweeper at a time (a transaction-scoped advisory lock with a try); the rewrite runs under the run row lock.
/// </summary>
public sealed class StaleStepSweeper(NpgsqlDataSource dataSource, MigrationRunner migrations, KafkaConnection kafka,
    RpgMetrics metrics, IOptions<StaleStepOptions> options, TimeProvider clock, ILogger<StaleStepSweeper> logger)
    : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(Guid RunId, int Epoch, int StepNo), long> _quietSince = [];
    private long _sweep;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.StaleStepSweeperEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.Value.StaleStepSweepInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Stale-step sweep failed: {Message}", ex.Message);
            }
        }
    }

    /// <summary>One pass (tests call it directly). Returns how many steps got a fresh job.</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await SweepCoreAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> SweepCoreAsync(CancellationToken ct)
    {
        var settings = options.Value;
        var partitions = kafka.Partitions;
        if (!kafka.IsHealthy || !partitions.TryGetValue(VerifyTopics.Steps, out var stepPartitions)
            || !partitions.TryGetValue(VerifyTopics.Verdicts, out var verdictPartitions)
            || VerifyTopics.RetryTiers.Any(t => !partitions.ContainsKey(t.Topic)))
        {
            return 0;   // rule 3 cannot be checked without Kafka: never guess
        }

        await migrations.EnsureMigratedAsync(ct);
        var sweep = ++_sweep;
        var now = clock.GetUtcNow();
        // Review (user 2026-12-06): read the candidates and Kafka first, with no transaction open (the Kafka reads can take
        // seconds), then rewrite in a short transaction through the guarded update below.
        var candidates = new List<(Guid RunId, int Epoch, int StepNo, string Ruleset)>();
        await using (var reading = await dataSource.OpenConnectionAsync(ct))
        await using (var select = new NpgsqlCommand(
                         """
                         SELECT s.run_id, s.epoch, s.step_no, r.ruleset_version
                         FROM run_steps s JOIN runs r ON r.run_id = s.run_id
                         WHERE s.status = 'Pending' AND s.dead_lettered_at IS NULL AND s.epoch = r.epoch
                           AND r.status IN ('Active', 'Verifying')
                           AND s.created_at < $1
                           AND (s.requeues = 0 OR s.requeued_at IS NULL OR s.requeued_at <
                                $2 - LEAST($3 * power(2, LEAST(s.requeues - 1, 20)), $4) * interval '1 second')
                           AND NOT EXISTS (
                             SELECT 1 FROM outbox o
                             WHERE o.key = s.run_id::text || '/' || s.epoch || '/' || s.step_no AND o.published_at IS NULL)
                           -- spec economy-split E5: a result of the run Runs parked waits for the operator's redrive, not a new job
                           AND NOT EXISTS (SELECT 1 FROM parked_verdicts p WHERE p.key = s.run_id::text)
                         ORDER BY s.created_at
                         LIMIT 1000
                         """, reading))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = (now - settings.StaleStepMinAge).ToUniversalTime() });
            select.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
            select.Parameters.Add(new NpgsqlParameter { Value = settings.StaleStepBackoff.TotalSeconds });
            select.Parameters.Add(new NpgsqlParameter { Value = settings.StaleStepBackoffCap.TotalSeconds });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                candidates.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3)));
            }
        }

        if (candidates.Count == 0)
        {
            _quietSince.Clear();
            return 0;
        }

        var kafkaOptions = kafka.Options;
        var steps = await KafkaOffsets.ReadAsync(kafka, kafkaOptions.Topic(VerifyTopics.Steps), stepPartitions,
            kafkaOptions.Group(VerifyTopics.VerifierGroup));
        var tiers = new List<(int Count, IReadOnlyDictionary<int, PartitionOffsets> Offsets)>();
        foreach (var tier in VerifyTopics.RetryTiers)
        {
            var count = partitions[tier.Topic];
            tiers.Add((count, await KafkaOffsets.ReadAsync(kafka, kafkaOptions.Topic(tier.Topic), count,
                kafkaOptions.Group(VerifyTopics.RetryGroup))));
        }

        // Spec economy-split E5: a finished job's result may still wait on verify.verdicts for Runs' consumer; its step is
        // Pending until it is applied, so that partition must be quiet too.
        var verdicts = await KafkaOffsets.ReadAsync(kafka, kafkaOptions.Topic(VerifyTopics.Verdicts), verdictPartitions,
            kafkaOptions.Group(VerifyTopics.VerdictsGroup));

        // E6: the workers write these topics in transactions, and each commit marker takes an offset, so a finished partition
        // reads one (or more) behind. A partition with work left counts as quiet when nothing readable is left in it.
        var ranges = new List<(Confluent.Kafka.TopicPartition, long, long)>();
        void Check(string topic, IReadOnlyDictionary<int, PartitionOffsets> offsets, int partition)
        {
            var o = offsets[partition];
            if (o.Work > 0)
            {
                ranges.Add((new Confluent.Kafka.TopicPartition(kafkaOptions.Topic(topic), partition), Math.Max(o.Committed, o.Earliest), o.End));
            }
        }

        foreach (var step in candidates)
        {
            var key = VerifyTopics.Key(step.RunId, step.StepNo);
            Check(VerifyTopics.Steps, steps, VerifyKafka.Partition(key, stepPartitions));
            foreach (var (tier, (count, offsets)) in VerifyTopics.RetryTiers.Zip(tiers))
            {
                Check(tier.Topic, offsets, VerifyKafka.Partition(key, count));
            }

            Check(VerifyTopics.Verdicts, verdicts, VerifyKafka.Partition(step.RunId.ToString("D"), verdictPartitions));
        }

        var distinct = ranges.DistinctBy(r => r.Item1).ToList();
        var drained = await Task.Run(() => kafka.Drained(distinct, TimeSpan.FromSeconds(5)), ct);
        bool Quiet(string topic, IReadOnlyDictionary<int, PartitionOffsets> offsets, int partition) =>
            offsets[partition].Work == 0 || drained.Contains(new Confluent.Kafka.TopicPartition(kafkaOptions.Topic(topic), partition));

        var due = new List<(Guid RunId, int Epoch, int StepNo, string Ruleset)>();
        var seen = new HashSet<(Guid, int, int)>();
        foreach (var step in candidates)
        {
            var id = (step.RunId, step.Epoch, step.StepNo);
            var key = VerifyTopics.Key(step.RunId, step.StepNo);
            var quiet = Quiet(VerifyTopics.Steps, steps, VerifyKafka.Partition(key, stepPartitions))
                        && VerifyTopics.RetryTiers.Zip(tiers).All(t => Quiet(t.First.Topic, t.Second.Offsets, VerifyKafka.Partition(key, t.Second.Count)))
                        && Quiet(VerifyTopics.Verdicts, verdicts, VerifyKafka.Partition(step.RunId.ToString("D"), verdictPartitions));
            if (!quiet)
            {
                continue;
            }

            seen.Add(id);
            if (_quietSince.TryGetValue(id, out var first) && first < sweep)
            {
                due.Add(step);   // quiet on the previous sweep too (entries not quiet now are dropped below)
            }
            else
            {
                _quietSince.TryAdd(id, sweep);
            }
        }

        foreach (var stale in _quietSince.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _quietSince.Remove(stale);
        }

        if (due.Count == 0)
        {
            return 0;
        }

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var lease = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtextextended('stale-step-sweeper', 0))",
                         connection, transaction))
        {
            if (await lease.ExecuteScalarAsync(ct) is not true)
            {
                return 0;   // another API instance sweeps
            }
        }

        var rewritten = 0;
        foreach (var step in due.Take(Math.Max(1, settings.StaleStepBatch)))
        {
            await using (var lockRun = new NpgsqlCommand("SELECT 1 FROM runs WHERE run_id = $1 FOR UPDATE", connection, transaction))
            {
                lockRun.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
                await lockRun.ExecuteScalarAsync(ct);
            }

            await using (var update = new NpgsqlCommand(
                             """
                             UPDATE run_steps s SET requeued_at = $4, requeues = s.requeues + 1
                             FROM runs r
                             WHERE s.run_id = $1 AND s.epoch = $2 AND s.step_no = $3 AND r.run_id = s.run_id
                               AND s.status = 'Pending' AND s.dead_lettered_at IS NULL AND s.epoch = r.epoch
                               AND r.status IN ('Active', 'Verifying')
                               -- the select's other rules again: it ran before this transaction (and the Kafka reads)
                               AND NOT EXISTS (
                                 SELECT 1 FROM outbox o
                                 WHERE o.key = s.run_id::text || '/' || s.epoch || '/' || s.step_no AND o.published_at IS NULL)
                               AND NOT EXISTS (SELECT 1 FROM parked_verdicts p WHERE p.key = s.run_id::text)
                             RETURNING s.requeue_gen
                             """, connection, transaction))
            {
                update.Parameters.Add(new NpgsqlParameter { Value = step.RunId });
                update.Parameters.Add(new NpgsqlParameter { Value = step.Epoch });
                update.Parameters.Add(new NpgsqlParameter { Value = step.StepNo });
                update.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
                if (await update.ExecuteScalarAsync(ct) is not int gen)
                {
                    continue;   // decided, voided or ended since the select
                }

                // A lost job is written again with the step's own generation: it is the same job, not a redrive.
                await RunStore.InsertStepJobAsync(connection, transaction, step.RunId, step.Epoch, step.StepNo, step.Ruleset, now, ct,
                    gen);
            }

            _quietSince.Remove((step.RunId, step.Epoch, step.StepNo));
            rewritten++;
            logger.LogWarning("Step {Run}/{Epoch}/{Step} had no job left in Kafka: wrote it again", step.RunId, step.Epoch,
                step.StepNo);
        }

        await transaction.CommitAsync(ct);
        metrics.StaleStepsRequeued(rewritten);
        return rewritten;
    }
}
