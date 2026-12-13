using System.Collections.Concurrent;
using System.Diagnostics;
using Confluent.Kafka;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Verification;

namespace Rpg.VerifierWorker;

/// <summary>
/// The Kafka side of the step pool (spec kafka-jobs K3, 2 steps 4-6): one consumer of <c>verify.steps</c> in the group
/// <c>rpg-verifier</c> (static membership, cooperative-sticky), <c>Verifier:Segment:Concurrency</c> slots, one job at a time
/// per partition. A message's partition is paused while its job runs, and the consumer keeps polling, so a 90 s replay
/// never trips <c>max.poll.interval.ms</c>. <b>One poll loop owns the consumer:</b> the slots never call it; they decide (the
/// input from Runs, the replay) and hand back what to publish, and the loop runs <b>one Kafka transaction per finished job</b>
/// (spec economy-split E6): the verdict on <c>verify.verdicts</c>, or the retry, or the dead letter and its result, plus the
/// job's offset (<c>offset + 1</c>, with the consumer's group metadata), committed together; then it seeks there and resumes.
/// A crash or a failure before the commit publishes nothing a <c>read_committed</c> reader sees and the job is read again
/// (F1); Runs' step guard still drops a second copy of a result (E5).
/// <para>Poll-loop rules (spec 2): a message from a partition that already has a job running is dropped (the seek on resume
/// fetches it again); a message that finds every slot busy is sought back and its partition stays paused until a slot
/// frees; a transaction that fails is not committed: the partition is sought back to the message and resumed after 1 s;
/// partitions assigned while every slot is busy are paused as they arrive; a job that ends on a partition this worker no
/// longer owns skips its transaction (and one that is sent anyway with an older generation is refused, F1b).</para>
/// <para>The slot watchdog (F19): a slot still busy at <c>ProcessTimeout + WatchdogMargin</c> marks the worker unready, lets
/// the other slots finish, commits their offsets and exits non-zero, so the restart takes the partitions back.</para>
/// </summary>
public sealed class StepConsumer(StepProcessor processor, IGodotProcess runner, WorkerState state, WorkerKafka kafka, IOptions<VerifierOptions> options, WorkerMetrics metrics,
    ILogger<StepConsumer> logger, IHostApplicationLifetime? lifetime = null) : BackgroundService
{
    private static readonly TimeSpan StartupRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RereadPause = TimeSpan.FromSeconds(1);

    private readonly ConcurrentQueue<Completion> _done = new();
    // Loop-thread state only (the rebalance handlers run inside Consume, on the loop thread).
    private readonly Dictionary<TopicPartition, Running> _running = [];
    private readonly HashSet<TopicPartition> _assigned = [];
    private readonly HashSet<TopicPartition> _paused = [];
    private readonly HashSet<TopicPartition> _held = [];   // paused because every slot was busy
    private readonly Dictionary<TopicPartition, DateTime> _resumeAt = [];   // paused for a reread after a failure
    private readonly List<TopicPartition> _newlyAssigned = [];
    // Paused with no seek (as they arrived, or every slot busy, or stopping): a message fetched before the pause may still be
    // returned, which moves the position past it. The first message dropped from one of them seeks the partition back to
    // itself. A partition paused after an explicit seek is not here: a later message can only be a stale one.
    private readonly HashSet<TopicPartition> _unsought = [];
    // Bumped on every revoke or loss of a partition: a job that started under an older generation never commits, even when
    // the partition has come back to this worker meanwhile (another member may have committed past it in between).
    private readonly Dictionary<TopicPartition, int> _generation = [];
    // When each free slot was freed (spec kafka-jobs 5.1, rpg.slot_idle): a job start is paired with the oldest. Slots free at
    // startup are not here, so the first jobs record no idle time.
    private readonly Queue<long> _freeSince = new();
    private volatile bool _crash;
    private bool _tripped;
    private volatile bool _stopping;

    /// <summary>Tests (F4): runs right before a job's transaction; throwing makes it fail (the job is read again).</summary>
    internal Action<TopicPartitionOffset>? BeforeCommit { get; set; }

    /// <summary>What a watchdog trip does once the other slots are done: exit non-zero (tests replace it).</summary>
    public Action OnWatchdogTrip { get; set; } = () =>
    {
        Environment.ExitCode = 3;
        lifetime?.StopApplication();
    };

    /// <summary>Tests (F7): the process dies here, with no commit, no close and no handover.</summary>
    internal void SimulateCrash() => _crash = true;

    private int FreeSlots => Math.Max(1, options.Value.Segment.Concurrency) - _running.Count;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (state.RulesetVersion.Length == 0)
            {
                try
                {
                    state.SetRulesetVersion(await runner.RulesetVersionAsync(stoppingToken));
                }
                catch (InvalidOperationException ex)
                {
                    logger.LogWarning("Ruleset version not read ({Message}); retrying in {Interval}", ex.Message, StartupRetry);
                    await Task.Delay(StartupRetry, stoppingToken);
                }
            }

            await kafka.EnsureTopicsAsync(stoppingToken);
            // Consume blocks: the loop gets a thread of its own.
            await Task.Factory.StartNew(() => Loop(stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        catch (OperationCanceledException)
        {
            // Stopped before it started consuming.
        }
    }

    private void Loop(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var config = KafkaClients.Consumer(kafka.Options, VerifyTopics.VerifierGroup, settings.EffectiveInstanceId,
            "rpg-verifier-worker");
        config.StatisticsIntervalMs = 5000;   // readiness: whether a broker is up (Kafka has no connection to watch)
        var consumer = new ConsumerBuilder<string, byte[]>(config)
            .SetPartitionsAssignedHandler((_, partitions) =>
            {
                foreach (var tp in partitions)
                {
                    _assigned.Add(tp);
                    _newlyAssigned.Add(tp);
                }

                metrics.Rebalance("assigned", partitions.Count);
            })
            .SetPartitionsRevokedHandler((_, partitions) =>
            {
                Forget(partitions.Select(p => p.TopicPartition));
                metrics.Rebalance("revoked", partitions.Count);
            })
            .SetPartitionsLostHandler((_, partitions) =>
            {
                Forget(partitions.Select(p => p.TopicPartition));
                metrics.Rebalance("lost", partitions.Count);
            })
            .SetErrorHandler((_, error) =>
            {
                logger.Log(error.IsFatal ? LogLevel.Error : LogLevel.Debug, "Kafka consumer: {Reason}", error.Reason);
                if (error.Code == ErrorCode.Local_AllBrokersDown || error.IsFatal)
                {
                    state.SetReady(false);   // review fix: readiness shows a lost broker, as the RabbitMQ connection's did
                }
            })
            .SetStatisticsHandler((_, json) =>
            {
                if (!_stopping && !_tripped && AnyBrokerUp(json))
                {
                    state.SetReady(true);
                }
            })
            .SetLogHandler((_, message) => logger.LogDebug("librdkafka {Facility}: {Message}", message.Facility, message.Message))
            .Build();
        consumer.Subscribe(kafka.Topic(VerifyTopics.Steps));
        state.SetReady(true);
        logger.LogInformation("Verifier consuming {Topic} as {Instance} with {Slots} slots", kafka.Topic(VerifyTopics.Steps),
            settings.EffectiveInstanceId, Math.Max(1, settings.Segment.Concurrency));

        var grace = settings.ShutdownGrace > settings.Segment.ProcessTimeout
            ? settings.ShutdownGrace
            : settings.Segment.ProcessTimeout + TimeSpan.FromSeconds(10);
        Stopwatch? stopping = null;
        try
        {
            while (true)
            {
                if (_crash)
                {
                    return;   // no commit, no handover: the group finds out by the session timeout (or the restart)
                }

                if (stopping is null && (stoppingToken.IsCancellationRequested || _tripped))
                {
                    stopping = Stopwatch.StartNew();
                    _stopping = true;
                    state.SetReady(false);
                    PauseIdle(consumer, held: false);   // F18: no new fetches; the running jobs finish
                }

                DrainCompletions(consumer, stopping is not null);
                CheckWatchdog(consumer);
                if (stopping is not null)
                {
                    var stuck = _running.Values.Count(r => IsPastDeadline(r));
                    if (_running.Count - stuck == 0 || stopping.Elapsed > grace)
                    {
                        break;
                    }
                }
                else
                {
                    ResumeDue(consumer);
                    ReleaseHeld(consumer);
                }

                var result = consumer.Consume(PollTimeout);
                ApplyAssignments(consumer, stopping is not null);
                if (result?.Message is not null && stopping is null)
                {
                    Handle(consumer, result);
                }
                else if (result?.Message is not null)
                {
                    Pause(consumer, result.TopicPartition);   // fetched before the pause took effect: read again later
                }

                metrics.PausedPartitions(_paused.Count);
                metrics.BusySlots(_running.Count);
            }

            DrainCompletions(consumer, true);
            consumer.Close();   // a static member does not leave the group: a restart takes its partitions back at once
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The step consumer's poll loop failed");
            state.SetReady(false);
            try
            {
                consumer.Close();
            }
            catch (Exception closeFailure)
            {
                logger.LogDebug("Consumer close failed: {Message}", closeFailure.Message);
            }

            throw;
        }
        finally
        {
            consumer.Dispose();
            metrics.PausedPartitions(0);
            metrics.BusySlots(0);
            if (_tripped)
            {
                OnWatchdogTrip();
            }
        }
    }

    private void Handle(IConsumer<string, byte[]> consumer, ConsumeResult<string, byte[]> result)
    {
        var tp = result.TopicPartition;
        if (_unsought.Remove(tp) && _assigned.Contains(tp))
        {
            consumer.Seek(new TopicPartitionOffset(tp, result.Offset));   // review fix: read it again once resumed
            return;
        }

        if (!_assigned.Contains(tp) || _running.ContainsKey(tp) || _paused.Contains(tp))
        {
            return;   // fetched before a pause or a revoke took effect: the seek on resume fetches it again
        }

        if (FreeSlots <= 0)
        {
            consumer.Seek(new TopicPartitionOffset(tp, result.Offset));
            Pause(consumer, tp);
            _held.Add(tp);
            _unsought.Remove(tp);
            return;
        }

        Pause(consumer, tp);
        if (_freeSince.TryDequeue(out var freedAt))
        {
            metrics.SlotIdle(Stopwatch.GetElapsedTime(freedAt));
        }

        var offset = result.Offset.Value;
        _running[tp] = new Running(offset, Stopwatch.StartNew(), _generation.GetValueOrDefault(tp));
        _ = Task.Run(() => SlotAsync(result));
        if (FreeSlots <= 0)
        {
            PauseIdle(consumer, held: true);   // every slot busy: no more fetches until one frees
        }
    }

    /// <summary>
    /// One job in a slot: the processor's decision, turned into the messages of its transaction. Never touches the consumer or
    /// the producer: the loop commits.
    /// </summary>
    private async Task SlotAsync(ConsumeResult<string, byte[]> result)
    {
        IReadOnlyList<OutgoingMessage>? messages = null;
        IReadOnlyList<OutgoingMessage>? fallback = null;
        try
        {
            var headers = result.Message.Headers;
            var traceParent = VerifyKafka.Header(headers, VerifyTopics.TraceParentHeader);
            ActivityContext.TryParse(traceParent, null, out var parent);
            using var activity = WorkerTrace.Source.StartActivity("verify.step", ActivityKind.Consumer, parent);
            var messageId = VerifyKafka.Header(headers, VerifyTopics.MessageIdHeader);
            var job = VerifyKafka.ParseStepJob(result.Message.Value);
            if (job is null)
            {
                logger.LogWarning("Poison step message at {Partition}@{Offset} parked in the dead-letter topic", result.Partition.Value,
                    result.Offset.Value);
                metrics.StepJob("dead_letter", WorkerMetrics.UnknownKind);
                messages = [new OutgoingMessage(VerifyTopics.DeadLetter, WorkerKafka.Message(result.Message.Key ?? "",
                    result.Message.Value ?? [], VerifyKafka.With(headers, VerifyTopics.ReasonHeader, "poison: unreadable step job")))];
                return;
            }

            activity?.SetTag("rpg.run_id", job.RunId.ToString("D"));
            activity?.SetTag("rpg.epoch", job.Epoch);
            activity?.SetTag("rpg.step_no", job.StepNo);
            var attempt = VerifyKafka.Attempt(headers);
            activity?.SetTag("rpg.attempt", attempt);
            JobDecision decision;
            try
            {
                decision = await processor.ProcessAsync(job, CancellationToken.None, attempt);
            }
            catch (Exception ex)
            {
                // Unexpected: never loop on it. The job is parked and Runs told to mark the step.
                logger.LogError(ex, "Step {Run}/{Step} failed unexpectedly", job.RunId, job.StepNo);
                metrics.StepJob("dead_letter", WorkerMetrics.UnknownKind);
                decision = processor.DeadLetter(job, "dead_letter", "error", attempt);
            }

            var built = Outgoing(job, decision, result.Message.Value!, messageId, traceParent);
            if (decision.Publish is { Kind: StepResultKind.Verdict })
            {
                // A verdict Kafka refuses for good (larger than the broker takes): the job is parked instead of run forever.
                fallback = Outgoing(job, processor.DeadLetter(job, "dead_letter", "verdict_too_large", attempt), result.Message.Value!,
                    messageId, traceParent);
            }

            messages = built;   // only once both are built: a failure above leaves nothing to commit, and the job is read again
        }
        catch (Exception ex)
        {
            // Building the messages failed: not committed, read again (F4).
            logger.LogWarning("Step message {Partition}@{Offset} not settled ({Message}); it will be read again",
                result.Partition.Value, result.Offset.Value, ex.Message);
        }
        finally
        {
            _done.Enqueue(new Completion(result.TopicPartition, result.Offset.Value, messages, fallback, Stopwatch.GetTimestamp()));
        }
    }

    /// <summary>A decision's messages: its retry or dead letter on the job topics, and its result on <c>verify.verdicts</c>.</summary>
    private static List<OutgoingMessage> Outgoing(VerifyStepJob job, JobDecision decision, byte[] value, string? messageId,
        string? traceParent)
    {
        var key = VerifyKafka.Key(job);
        var outgoing = new List<OutgoingMessage>();
        switch (decision.Action)
        {
            case JobAction.Retry:
                outgoing.Add(new OutgoingMessage(decision.Tier!.Topic, WorkerKafka.Message(key, value,
                    VerifyKafka.Headers(messageId, decision.Attempt, notBefore: DateTimeOffset.UtcNow + decision.Tier.Delay,
                        traceParent: traceParent))));
                break;
            case JobAction.DeadLetter:
                outgoing.Add(new OutgoingMessage(VerifyTopics.DeadLetter, WorkerKafka.Message(key, value,
                    VerifyKafka.Headers(messageId, decision.Attempt, decision.Reason ?? "unknown", traceParent: traceParent))));
                break;
        }

        if (decision.Publish is { } publish)
        {
            outgoing.Add(new OutgoingMessage(VerifyTopics.Verdicts, WorkerKafka.Message(VerifyKafka.ResultKey(publish),
                VerifyKafka.ResultBody(publish), VerifyKafka.ResultHeaders(publish, traceParent))));
        }

        return outgoing;
    }

    private void DrainCompletions(IConsumer<string, byte[]> consumer, bool stopping)
    {
        while (_done.TryDequeue(out var done))
        {
            if (!DrainOne(consumer, done, stopping))
            {
                continue;
            }

            // Spec kafka-jobs 5.1: the loop is done with the job (committed, or set to be read again) and the slot is free.
            metrics.SlotHandback(Stopwatch.GetElapsedTime(done.EndedAt));
            _freeSince.Enqueue(Stopwatch.GetTimestamp());
            while (_freeSince.Count > Math.Max(1, options.Value.Segment.Concurrency))
            {
                _freeSince.Dequeue();
            }
        }
    }

    /// <summary>One completion: its commit, seek and resume (or its reread). True when it freed a slot.</summary>
    private bool DrainOne(IConsumer<string, byte[]> consumer, Completion done, bool stopping)
    {
        var generation = -1;
        var freed = false;
        if (_running.TryGetValue(done.Partition, out var running) && running.Offset == done.Offset)
        {
            _running.Remove(done.Partition);
            generation = running.Generation;
            freed = true;
        }

        if (!_assigned.Contains(done.Partition) || generation != _generation.GetValueOrDefault(done.Partition))
        {
            // F6: the partition moved while the job ran. A late commit could move the group's offset backwards; the new
            // owner reads the job again and finds it decided.
            logger.LogInformation("Job at {Partition}@{Offset} finished after its partition moved: no commit",
                done.Partition.Partition.Value, done.Offset);
            // Back here again under a new assignment: it was paused for this job and now reads from the group's
            // committed offset (the job comes again and is found decided).
            if (_assigned.Contains(done.Partition) && !stopping)
            {
                if (FreeSlots > 0)
                {
                    Resume(consumer, done.Partition);
                }
                else
                {
                    _held.Add(done.Partition);
                }
            }

            return freed;
        }

        var next = new TopicPartitionOffset(done.Partition, done.Offset + 1);
        if (done.Messages is not { } messages)
        {
            Reread(consumer, done.Partition, done.Offset);
            return freed;
        }

        TransactionOutcome outcome;
        try
        {
            BeforeCommit?.Invoke(next);
            outcome = kafka.Commit(messages, [next], consumer.ConsumerGroupMetadata);
            if (outcome == TransactionOutcome.Refused && done.Fallback is { } fallback)
            {
                logger.LogError("Kafka refused the verdict of {Partition}@{Offset} for good; the job is dead-lettered instead",
                    done.Partition.Partition.Value, done.Offset);
                metrics.StepJob("dead_letter", WorkerMetrics.UnknownKind);
                outcome = kafka.Commit(fallback, [next], consumer.ConsumerGroupMetadata);
            }
        }
        catch (Exception ex) when (ex is KafkaException or InvalidOperationException)
        {
            logger.LogWarning("The transaction of {Partition}@{Offset} was not run ({Message})", done.Partition.Partition.Value,
                done.Offset, ex.Message);
            outcome = TransactionOutcome.Aborted;
        }

        if (outcome == TransactionOutcome.Abandoned)
        {
            _crash = true;   // tests (F1): the process died inside the transaction
            return freed;
        }

        if (outcome != TransactionOutcome.Committed)
        {
            // F4: nothing was published and the offset did not move: the job is read again (and run again).
            metrics.CommitFailure();
            logger.LogWarning("The transaction of {Partition}@{Offset} did not commit ({Outcome}); the job will be read again",
                done.Partition.Partition.Value, done.Offset, outcome);
            Reread(consumer, done.Partition, done.Offset);
            return freed;
        }

        // Commit, then seek, then resume: a message fetched before the pause is neither skipped nor read twice.
        consumer.Seek(next);
        _unsought.Remove(done.Partition);
        if (stopping)
        {
            return freed;   // stays paused: a stopping worker fetches nothing new
        }

        if (FreeSlots > 0)
        {
            Resume(consumer, done.Partition);
        }
        else
        {
            _held.Add(done.Partition);
        }

        return freed;
    }

    private void Reread(IConsumer<string, byte[]> consumer, TopicPartition tp, long offset)
    {
        consumer.Seek(new TopicPartitionOffset(tp, offset));
        _unsought.Remove(tp);
        _resumeAt[tp] = DateTime.UtcNow + RereadPause;
    }

    private void ResumeDue(IConsumer<string, byte[]> consumer)
    {
        if (_resumeAt.Count == 0)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var (tp, at) in _resumeAt.Where(kv => kv.Value <= now).ToList())
        {
            _resumeAt.Remove(tp);
            if (FreeSlots > 0)
            {
                Resume(consumer, tp);
            }
            else
            {
                _held.Add(tp);
            }
        }
    }

    private void ReleaseHeld(IConsumer<string, byte[]> consumer)
    {
        if (_held.Count == 0 || FreeSlots <= 0)
        {
            return;
        }

        foreach (var tp in _held.ToList())
        {
            _held.Remove(tp);
            if (!_running.ContainsKey(tp) && !_resumeAt.ContainsKey(tp))
            {
                Resume(consumer, tp);
            }
        }
    }

    /// <summary>A rebalance does not keep pause state: partitions that arrive while busy (or stopping) are paused at once.</summary>
    private void ApplyAssignments(IConsumer<string, byte[]> consumer, bool stopping)
    {
        if (_newlyAssigned.Count == 0)
        {
            return;
        }

        foreach (var tp in _newlyAssigned)
        {
            _paused.Remove(tp);
            if (_running.ContainsKey(tp) || stopping)
            {
                Pause(consumer, tp);
                _unsought.Add(tp);
            }
            else if (FreeSlots <= 0)
            {
                Pause(consumer, tp);
                _held.Add(tp);
                _unsought.Add(tp);
            }
        }

        _newlyAssigned.Clear();
    }

    private void PauseIdle(IConsumer<string, byte[]> consumer, bool held)
    {
        foreach (var tp in _assigned.Where(tp => !_paused.Contains(tp)).ToList())
        {
            Pause(consumer, tp);
            _unsought.Add(tp);
            if (held)
            {
                _held.Add(tp);
            }
        }
    }

    private void Pause(IConsumer<string, byte[]> consumer, TopicPartition tp)
    {
        if (_paused.Add(tp))
        {
            consumer.Pause([tp]);
        }
    }

    private void Resume(IConsumer<string, byte[]> consumer, TopicPartition tp)
    {
        if (_assigned.Contains(tp) && _paused.Remove(tp))
        {
            _unsought.Remove(tp);   // any early message was handled in the poll that assigned it
            consumer.Resume([tp]);
        }
    }

    private void Forget(IEnumerable<TopicPartition> partitions)
    {
        foreach (var tp in partitions)
        {
            _assigned.Remove(tp);
            _paused.Remove(tp);
            _held.Remove(tp);
            _resumeAt.Remove(tp);
            _newlyAssigned.Remove(tp);
            _unsought.Remove(tp);
            _generation[tp] = _generation.GetValueOrDefault(tp) + 1;
        }
    }

    private bool IsPastDeadline(Running running) =>
        running.Clock.Elapsed > options.Value.Segment.ProcessTimeout + options.Value.Segment.WatchdogMargin;

    private void CheckWatchdog(IConsumer<string, byte[]> consumer)
    {
        if (_tripped || !_running.Values.Any(IsPastDeadline))
        {
            return;
        }

        // F19: a slot stuck outside Godot (its own process timeout would have ended a Godot run). A hung task cannot be
        // stopped; the process restart is the clean reset, and the step guard makes the rerun harmless.
        _tripped = true;
        metrics.WatchdogTrip();
        var stuck = _running.Where(kv => IsPastDeadline(kv.Value)).Select(kv => $"{kv.Key.Partition.Value}@{kv.Value.Offset}");
        logger.LogCritical("Slot watchdog: {Stuck} past {Deadline}; finishing the other slots, then exiting", string.Join(", ", stuck),
            options.Value.Segment.ProcessTimeout + options.Value.Segment.WatchdogMargin);
        state.SetReady(false);
        PauseIdle(consumer, held: false);
    }

    /// <summary>librdkafka's statistics: a broker (not the bootstrap placeholder) in state UP.</summary>
    internal static bool AnyBrokerUp(string statistics)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(statistics);
            if (!document.RootElement.TryGetProperty("brokers", out var brokers))
            {
                return false;
            }

            foreach (var broker in brokers.EnumerateObject())
            {
                if (!broker.Name.EndsWith("/bootstrap", StringComparison.Ordinal)
                    && broker.Value.TryGetProperty("state", out var brokerState) && brokerState.GetString() == "UP")
                {
                    return true;
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Unreadable statistics: leave readiness as it is.
        }

        return false;
    }

    private sealed record Running(long Offset, Stopwatch Clock, int Generation);

    /// <param name="Messages">What the job's transaction publishes (empty: only the offset); null = not settled, read again.</param>
    private sealed record Completion(TopicPartition Partition, long Offset, IReadOnlyList<OutgoingMessage>? Messages,
        IReadOnlyList<OutgoingMessage>? Fallback, long EndedAt);
}
