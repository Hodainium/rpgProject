using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec kafka-jobs 4 (F1, F2, F4 to F8, F12, F18, F19, F21) and the ordering test: the main consumer's slots, pausing,
/// commits, rebalances and crashes against a real broker. Two harnesses on one topic prefix and one database are two workers
/// of one group. The runner is a fake whose timing each test sets.
/// </summary>
[Collection(StackCollection.Name)]
public class KafkaJobTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Settings shared by every worker of one test's group: the prefix and, for the group tests, fewer partitions.</summary>
    private static Dictionary<string, string?> Group(string prefix, int partitions = 4, Dictionary<string, string?>? more = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Kafka:TopicPrefix"] = prefix,
            ["Kafka:Partitions"] = partitions.ToString(),
            ["Kafka:SessionTimeoutMs"] = "6000",   // the broker's minimum: crashes move quickly in tests
        };
        foreach (var (key, value) in more ?? [])
        {
            settings[key] = value;
        }

        return settings;
    }

    private static string NewPrefix() => $"w{Guid.NewGuid():N}.";

    private static Task<string?> StatusAsync(WorkerHarness worker, SeededRun run, int stepNo) =>
        worker.ScalarAsync<string>("SELECT status FROM run_steps WHERE run_id = $1 AND step_no = $2", run.RunId, stepNo);

    private static Func<Task<bool>> Verified(WorkerHarness worker, SeededRun run, int stepNo = 0) =>
        async () => await StatusAsync(worker, run, stepNo) == "Verified";

    /// <summary>A runner that waits on <paramref name="gate"/> before answering honestly.</summary>
    private static Func<StepRequest, CancellationToken, Task<StepRun>> Gated(WorkerHarness worker, TaskCompletionSource gate) =>
        async (request, _) =>
        {
            await gate.Task;
            return worker.StepRunner.Honest(request);
        };

    /// <summary>
    /// F1 (acceptance scenario 1): the relay produced a job twice. Depending on timing the second copy finds the step decided
    /// at Runs' input endpoint (409, the worker drops it, <c>duplicate</c>) or is replayed too and its verdict dropped by Runs'
    /// step guard (<c>rpg.verdict_duplicates</c>, spec economy-split E5): one of the two, and one verdict either way.
    /// </summary>
    [Fact]
    public async Task ADuplicateJob_IsOneVerdictAndOneSettlement()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        await worker.StartStepConsumerAsync(Ct);
        var headers = Rpg.Verification.VerifyKafka.Headers(Guid.NewGuid().ToString("D"), 0);

        await kafka.PublishStepAsync(StepJobOf(run, 0), headers: headers);
        await kafka.PublishStepAsync(StepJobOf(run, 0), headers: headers);   // same key, same message-id: same partition, in sequence

        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "both copies committed");
        await kafka.WaitUntilAsync(() => Task.FromResult(Duplicates(worker) == 1), "the second copy dropped");
        Assert.Equal("Verified", await StatusAsync(worker, run, 0));
        Assert.InRange(worker.StepRunner.Calls, 1, 2);
        Assert.Equal(1, worker.Metrics.Values("rpg.verdict_apply").Count - (int)worker.Metrics.Count("rpg.verdict_duplicates"));
    }

    /// <summary>A copy the worker dropped (Runs answered it decided) plus a verdict Runs' guard dropped.</summary>
    private static long Duplicates(WorkerHarness worker) =>
        worker.Metrics.Count("rpg.step_jobs", "result=duplicate") + worker.Metrics.Count("rpg.verdict_duplicates");

    /// <summary>
    /// Spec kafka-jobs 5.1: a slot's time per job outside Godot, in three parts. Each job that ran Godot records its processor
    /// time outside it and its handback; a job started in a slot an earlier job freed records that slot's idle time (the
    /// slots free at startup record none).
    /// </summary>
    [Fact]
    public async Task EachJob_RecordsItsTimeOutsideGodot_AndAReusedSlotItsIdleTime()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var first = await worker.SeedRunAsync();
        var second = await worker.SeedRunAsync();
        await worker.StartStepConsumerAsync(Ct);

        await kafka.PublishStepAsync(StepJobOf(first, 0));
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the first job committed");
        await kafka.WaitUntilAsync(() => Task.FromResult(worker.Metrics.Values("rpg.slot_handback").Count == 1), "the first slot freed");
        Assert.Empty(worker.Metrics.Values("rpg.slot_idle"));   // it started in a slot free since startup
        await kafka.PublishStepAsync(StepJobOf(second, 0));
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the second job committed");
        await kafka.WaitUntilAsync(() => Task.FromResult(worker.Metrics.Values("rpg.slot_handback").Count == 2), "the second slot freed");

        Assert.Equal(2, worker.Metrics.Values("rpg.step_outside_godot").Count);
        Assert.All(worker.Metrics.Values("rpg.step_outside_godot"), v => Assert.InRange(v, 0, 30));
        Assert.All(worker.Metrics.Values("rpg.slot_handback"), v => Assert.InRange(v, 0, 30));
        var idle = Assert.Single(worker.Metrics.Values("rpg.slot_idle"));   // the second job reused the first job's slot
        Assert.InRange(idle, 0, 60);
    }

    /// <summary>
    /// Spec economy-split F1: the worker dies after producing the verdict, before its transaction commits. A <c>read_committed</c>
    /// reader (Runs) never sees that verdict; the restarted worker (same instance id, so the same transactional id) fences the
    /// dead producer, aborts its open transaction, reads the job again and publishes its verdict once.
    /// </summary>
    [Fact]
    public async Task Worker_KilledMidTransaction_NoVisibleVerdict()
    {
        var settings = Group(NewPrefix(), more: new() { ["Verifier:InstanceId"] = $"worker-{Guid.NewGuid():N}" });
        await using var first = await WorkerHarness.CreateAsync(stack, settings);
        using var kafka = await KafkaTools.OpenAsync(stack, first);
        var run = await first.SeedRunAsync();
        first.Kafka.AbandonBeforeCommit = () => true;
        await first.StartStepConsumerAsync(Ct);
        await kafka.PublishStepAsync(StepJobOf(run, 0));
        await kafka.WaitUntilAsync(() => Task.FromResult(first.Metrics.Count("rpg.worker_transactions", "outcome=aborted") == 1),
            "the transaction left open");

        Assert.Empty(kafka.Read(VerifyTopics.Verdicts, TimeSpan.FromSeconds(3), atLeast: 0));
        Assert.Equal("Pending", await StatusAsync(first, run, 0));
        // (The group's offset is not read here: with a transactional offset commit pending, the coordinator answers
        // UNSTABLE_OFFSET_COMMIT until the transaction ends, and the read times out. The empty topic and the Pending step show it.)

        await using var second = await WorkerHarness.CreateAsync(stack, settings, postgres: first.Postgres);
        await second.StartStepConsumerAsync(Ct);

        await kafka.WaitUntilAsync(Verified(second, run), "the job run again by the restarted worker", TimeSpan.FromSeconds(45));
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "its offset committed");
        Assert.Equal((1, 1), (first.StepRunner.Calls, second.StepRunner.Calls));
        Assert.Single(kafka.Read(VerifyTopics.Verdicts, TimeSpan.FromSeconds(5)));   // the aborted verdict never became visible
        Assert.Equal(0L, first.Metrics.Count("rpg.verdict_duplicates") + second.Metrics.Count("rpg.verdict_duplicates"));
    }

    /// <summary>
    /// Spec economy-split F1b: a zombie (a worker whose partition moved in a rebalance) commits its job's transaction with the
    /// group metadata it read the job under. The coordinator refuses it: the worker reports <c>fenced</c>, nothing it produced
    /// becomes visible, and its producer stays usable for the next job.
    /// </summary>
    [Fact]
    public async Task Worker_Zombie_Fenced()
    {
        var prefix = NewPrefix();
        await using var worker = await WorkerHarness.CreateAsync(stack, Group(prefix, partitions: 1));
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        await kafka.PublishStepAsync(StepJobOf(run, 0));
        var config = KafkaClients.Consumer(worker.Kafka.Options, "zombie", instanceId: null, clientId: "zombie");

        using var old = new Confluent.Kafka.ConsumerBuilder<string, byte[]>(config).Build();
        old.Subscribe(worker.Kafka.Topic(VerifyTopics.Steps));
        var job = ConsumeOne(old);
        var stale = old.ConsumerGroupMetadata;
        old.Close();   // the group moves to a new generation when the next member joins
        using var next = new Confluent.Kafka.ConsumerBuilder<string, byte[]>(config).Build();
        next.Subscribe(worker.Kafka.Topic(VerifyTopics.Steps));
        Assert.Equal(job.Offset, ConsumeOne(next).Offset);   // the new owner reads the same job

        var verdict = new OutgoingMessage(VerifyTopics.Verdicts, WorkerKafka.Message("zombie", [1], new Confluent.Kafka.Headers()));
        var outcome = worker.Kafka.Commit([verdict], [new Confluent.Kafka.TopicPartitionOffset(job.TopicPartition, job.Offset + 1)], stale);

        Assert.Equal(TransactionOutcome.Fenced, outcome);
        Assert.Empty(kafka.Read(VerifyTopics.Verdicts, TimeSpan.FromSeconds(3), atLeast: 0));
        Assert.Equal(TransactionOutcome.Committed, worker.Kafka.Commit([verdict],
            [new Confluent.Kafka.TopicPartitionOffset(job.TopicPartition, job.Offset + 1)], next.ConsumerGroupMetadata));
        Assert.Single(kafka.Read(VerifyTopics.Verdicts, TimeSpan.FromSeconds(5)));
        Assert.Equal(job.Offset.Value + 1, next.Committed([job.TopicPartition], TimeSpan.FromSeconds(10)).Single().Offset.Value);
        next.Close();
    }

    /// <summary>
    /// A verdict Kafka refuses for good (larger than the producer's message.max.bytes) is <c>Refused</c>, not <c>Aborted</c>:
    /// the step loop then commits the job's dead letter instead of reading and running it again for ever. Nothing of the refused
    /// transaction is visible, and the producer stays usable.
    /// </summary>
    [Fact]
    public async Task AVerdictTooLarge_IsRefused_AndTheProducerStaysUsable()
    {
        var prefix = NewPrefix();
        await using var worker = await WorkerHarness.CreateAsync(stack, Group(prefix, partitions: 1));
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        await kafka.PublishStepAsync(StepJobOf(run, 0));
        using var consumer = new Confluent.Kafka.ConsumerBuilder<string, byte[]>(
            KafkaClients.Consumer(worker.Kafka.Options, "large", instanceId: null, clientId: "large")).Build();
        consumer.Subscribe(worker.Kafka.Topic(VerifyTopics.Steps));
        var job = ConsumeOne(consumer);
        var offsets = new[] { new Confluent.Kafka.TopicPartitionOffset(job.TopicPartition, job.Offset + 1) };

        var huge = new OutgoingMessage(VerifyTopics.Verdicts, WorkerKafka.Message("large", new byte[4 * 1024 * 1024], new Confluent.Kafka.Headers()));
        Assert.Equal(TransactionOutcome.Refused, worker.Kafka.Commit([huge], offsets, consumer.ConsumerGroupMetadata));

        var deadLetter = new OutgoingMessage(VerifyTopics.DeadLetter, WorkerKafka.Message("large", [1], new Confluent.Kafka.Headers()));
        Assert.Equal(TransactionOutcome.Committed, worker.Kafka.Commit([deadLetter], offsets, consumer.ConsumerGroupMetadata));
        Assert.Empty(kafka.Read(VerifyTopics.Verdicts, TimeSpan.FromSeconds(3), atLeast: 0));
        Assert.Single(kafka.Read(VerifyTopics.DeadLetter, TimeSpan.FromSeconds(5)));
        Assert.Equal(1L, worker.Metrics.Count("rpg.worker_transactions", "outcome=refused"));
        consumer.Close();
    }

    private static Confluent.Kafka.ConsumeResult<string, byte[]> ConsumeOne(Confluent.Kafka.IConsumer<string, byte[]> consumer)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(200)) is { Message: not null } result)
            {
                return result;
            }
        }

        throw new TimeoutException("no message within 30 s");
    }

    /// <summary>
    /// Spec economy-split F2 (acceptance scenario 2): Runs' verdict consumer dies after its Postgres commit, before its offset
    /// commit. The result is handled again; the step guard finds the step decided: <c>duplicate</c>, nothing applied twice.
    /// </summary>
    [Fact]
    public async Task VerdictConsumer_KilledAfterCommit()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        var kills = 0;
        worker.Applier.AfterCommitHook = () => Interlocked.Increment(ref kills) == 1
            ? throw new InvalidOperationException("killed after the commit")
            : Task.CompletedTask;
        await worker.StartStepConsumerAsync(Ct);

        await kafka.PublishStepAsync(StepJobOf(run, 0));

        await kafka.WaitUntilAsync(() => Task.FromResult(worker.Metrics.Count("rpg.verdict_duplicates") == 1), "the result read again");
        Assert.Equal("Verified", await StatusAsync(worker, run, 0));
        Assert.Equal(1, worker.StepRunner.Calls);
        Assert.Equal(2, kills);
        Assert.Equal(1L, await worker.ScalarAsync<long>("SELECT count(*) FROM run_steps WHERE run_id = $1 AND status = 'Verified'", run.RunId));
    }

    /// <summary>
    /// F4: the job's transaction fails (here before its commit): nothing was published and the offset did not move, so the job
    /// is read again, replayed again (the worker keeps no state) and its verdict published once.
    /// </summary>
    [Fact]
    public async Task AFailedTransaction_RereadsTheJob_AndPublishesOnce()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        var failures = 0;
        worker.StepConsumer.BeforeCommit = _ =>
        {
            if (Interlocked.Increment(ref failures) == 1)
            {
                throw new Confluent.Kafka.KafkaException(Confluent.Kafka.ErrorCode.Local_Transport);
            }
        };
        await worker.StartStepConsumerAsync(Ct);

        await kafka.PublishStepAsync(StepJobOf(run, 0));

        await kafka.WaitUntilAsync(Verified(worker, run), "the verdict");
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the second transaction");
        Assert.Equal(1L, worker.Metrics.Count("rpg.kafka_commit_failures"));
        Assert.Equal(2, worker.StepRunner.Calls);
        Assert.Single(kafka.Read(VerifyTopics.Verdicts, TimeSpan.FromSeconds(5)));
        Assert.Equal(0L, worker.Metrics.Count("rpg.verdict_duplicates"));
    }

    /// <summary>F5: a replay far longer than max.poll.interval.ms: the partition is paused and the loop keeps polling.</summary>
    [Fact]
    public async Task ALongReplay_DoesNotRebalance()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack, Group(NewPrefix(), more: new() { ["Kafka:MaxPollIntervalMs"] = "10000" }));
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        worker.StepRunner.Handler = async (request, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            return worker.StepRunner.Honest(request);
        };
        await worker.StartStepConsumerAsync(Ct);

        await kafka.PublishStepAsync(StepJobOf(run, 0));

        await kafka.WaitUntilAsync(Verified(worker, run), "the long replay", TimeSpan.FromSeconds(45));
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the commit");
        Assert.Equal(0L, worker.Metrics.Count("rpg.kafka_rebalances", "event=revoked"));
        Assert.Equal(0L, worker.Metrics.Count("rpg.kafka_rebalances", "event=lost"));
        Assert.Equal(1, worker.StepRunner.Calls);
    }

    /// <summary>F6: a worker joins while jobs run; the moved partition's job finishes, skips its commit, and is read again.</summary>
    [Fact]
    public async Task ARebalanceMidJob_RerunsItHarmlessly()
    {
        var prefix = NewPrefix();
        await using var first = await WorkerHarness.CreateAsync(stack, Group(prefix, partitions: 2));
        using var kafka = await KafkaTools.OpenAsync(stack, first);
        var gate = new TaskCompletionSource();
        first.StepRunner.Handler = Gated(first, gate);
        await first.StartStepConsumerAsync(Ct);
        var runs = new[] { await first.SeedRunAsync(), await first.SeedRunAsync() };
        await kafka.PublishStepAsync(StepJobOf(runs[0], 0), partition: 0);
        await kafka.PublishStepAsync(StepJobOf(runs[1], 0), partition: 1);
        await kafka.WaitUntilAsync(() => Task.FromResult(first.StepRunner.Calls == 2), "both slots busy");

        await using var second = await WorkerHarness.CreateAsync(stack, Group(prefix, partitions: 2), postgres: first.Postgres);
        await second.StartStepConsumerAsync(Ct);
        await kafka.WaitUntilAsync(() => Task.FromResult(first.Metrics.Count("rpg.kafka_rebalances", "event=revoked") >= 1),
            "a partition to move to the second worker", TimeSpan.FromSeconds(30));
        await kafka.WaitUntilAsync(() => Task.FromResult(second.StepRunner.Calls + second.Metrics.Count("rpg.step_jobs", "result=duplicate") >= 1),
            "the second worker to read the moved job");
        gate.SetResult();

        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "every offset committed", TimeSpan.FromSeconds(30));
        foreach (var run in runs)
        {
            await kafka.WaitUntilAsync(Verified(first, run), "each step's verdict");
        }

        // Exactly one verdict per step reaches Runs: the moved job's first run skipped its transaction (or was fenced, F1b), and
        // either its second copy found the step decided (409) or Runs' guard dropped the later verdict.
        var verdicts = kafka.Read(VerifyTopics.Verdicts, TimeSpan.FromSeconds(5), atLeast: 2);
        var duplicates = first.Metrics.Count("rpg.verdict_duplicates") + second.Metrics.Count("rpg.verdict_duplicates");
        Assert.Equal(2, verdicts.Count - (int)duplicates);
    }

    /// <summary>F7: a crashed worker that does not come back: its partitions move within the session timeout and its job runs again.</summary>
    [Fact]
    public async Task ACrashedWorker_ItsJobRunsOnAnotherMember()
    {
        var prefix = NewPrefix();
        await using var first = await WorkerHarness.CreateAsync(stack, Group(prefix, partitions: 2));
        using var kafka = await KafkaTools.OpenAsync(stack, first);
        first.StepRunner.Handler = Gated(first, new TaskCompletionSource());   // never answers
        await first.StartStepConsumerAsync(Ct);
        await using var second = await WorkerHarness.CreateAsync(stack, Group(prefix, partitions: 2), postgres: first.Postgres);
        await second.StartStepConsumerAsync(Ct);
        await kafka.WaitUntilAsync(() => Task.FromResult(second.Metrics.Count("rpg.kafka_rebalances", "event=assigned") >= 1),
            "both members assigned", TimeSpan.FromSeconds(30));
        var runs = new[] { await first.SeedRunAsync(), await first.SeedRunAsync() };
        await kafka.PublishStepAsync(StepJobOf(runs[0], 0), partition: 0);
        await kafka.PublishStepAsync(StepJobOf(runs[1], 0), partition: 1);
        await kafka.WaitUntilAsync(() => Task.FromResult(first.StepRunner.Calls >= 1 && second.Metrics.Count("rpg.step_jobs", "result=verified") >= 1),
            "each worker took its partition's job");

        first.StepConsumer.SimulateCrash();
        var crashed = DateTime.UtcNow;

        foreach (var run in runs)
        {
            await kafka.WaitUntilAsync(Verified(second, run), "the crashed worker's job on the other member", TimeSpan.FromSeconds(40));
        }

        Assert.True(DateTime.UtcNow - crashed >= TimeSpan.FromSeconds(4), "the partition waited for the session timeout");
        Assert.Equal(2L, second.Metrics.Count("rpg.step_jobs", "result=verified"));
    }

    /// <summary>F7, K7: a crashed worker restarted with the same static id takes its partitions back at once, with no rebalance.</summary>
    [Fact]
    public async Task ARestartedWorker_TakesBackItsPartitions_WithoutARebalance()
    {
        var prefix = NewPrefix();
        var instance = $"static-{Guid.NewGuid():N}";
        var settings = Group(prefix, partitions: 2, more: new() { ["Kafka:SessionTimeoutMs"] = "10000", ["Verifier:InstanceId"] = instance });
        await using var first = await WorkerHarness.CreateAsync(stack, settings);
        using var kafka = await KafkaTools.OpenAsync(stack, first);
        await first.StartStepConsumerAsync(Ct);
        await using var other = await WorkerHarness.CreateAsync(stack, Group(prefix, partitions: 2, more: new() { ["Kafka:SessionTimeoutMs"] = "10000" }),
            postgres: first.Postgres);
        await other.StartStepConsumerAsync(Ct);
        await kafka.WaitUntilAsync(() => Task.FromResult(other.Metrics.Count("rpg.kafka_rebalances", "event=assigned") >= 1
                                                         && first.Metrics.Count("rpg.kafka_rebalances", "event=assigned") >= 1),
            "both members assigned", TimeSpan.FromSeconds(30));
        await Task.Delay(2000, Ct);   // settled
        var otherEvents = other.Metrics.Count("rpg.kafka_rebalances");

        first.StepConsumer.SimulateCrash();
        await Task.Delay(300, Ct);
        await using var restarted = await WorkerHarness.CreateAsync(stack, settings, postgres: first.Postgres);
        var started = DateTime.UtcNow;
        await restarted.StartStepConsumerAsync(Ct, verdicts: false);   // two verdict consumers run already; this times the step consumer
        await kafka.WaitUntilAsync(() => Task.FromResult(restarted.Metrics.Count("rpg.kafka_rebalances", "event=assigned") >= 1),
            "the restarted member's partitions", TimeSpan.FromSeconds(30));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(8), "taken back before the 10 s session timeout");
        await Task.Delay(2000, Ct);
        Assert.Equal(otherEvents, other.Metrics.Count("rpg.kafka_rebalances"));   // the other member saw nothing move

        var run = await first.SeedRunAsync();
        await kafka.PublishStepAsync(StepJobOf(run, 0));
        await kafka.WaitUntilAsync(Verified(first, run), "a job verified after the restart");
    }

    /// <summary>F8: one slow job holds up only the jobs behind it on its own partition; the other slot keeps taking jobs.</summary>
    [Fact]
    public async Task ASlowJob_BlocksOnlyItsPartition()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack, Group(NewPrefix(), partitions: 2));
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var slow = await worker.SeedRunAsync();
        var gate = new TaskCompletionSource();
        worker.StepRunner.Handler = async (request, _) =>
        {
            if (request.RunId == slow.RunId.ToString("D"))
            {
                await gate.Task;
            }

            return worker.StepRunner.Honest(request);
        };
        await worker.StartStepConsumerAsync(Ct);
        var behind = new[] { await worker.SeedRunAsync(), await worker.SeedRunAsync() };
        var elsewhere = new[] { await worker.SeedRunAsync(), await worker.SeedRunAsync(), await worker.SeedRunAsync() };

        await kafka.PublishStepAsync(StepJobOf(slow, 0), partition: 0);
        foreach (var run in behind)
        {
            await kafka.PublishStepAsync(StepJobOf(run, 0), partition: 0);
        }

        foreach (var run in elsewhere)
        {
            await kafka.PublishStepAsync(StepJobOf(run, 0), partition: 1);
        }

        foreach (var run in elsewhere)
        {
            await kafka.WaitUntilAsync(Verified(worker, run), "the other partition's jobs");
        }

        foreach (var run in behind)
        {
            Assert.Equal("Pending", await StatusAsync(worker, run, 0));   // the head-of-line cost against RabbitMQ
        }

        gate.SetResult();
        foreach (var run in behind)
        {
            await kafka.WaitUntilAsync(Verified(worker, run), "the jobs behind the slow one");
        }
    }

    /// <summary>F12: the worker restarts while a retry waits in its tier: no loss, no early run.</summary>
    [Fact]
    public async Task ARetryWaitingAcrossARestart_RunsOnceWhenDue()
    {
        var prefix = NewPrefix();
        await using var first = await WorkerHarness.CreateAsync(stack, Group(prefix));
        using var kafka = await KafkaTools.OpenAsync(stack, first);
        var run = await first.SeedRunAsync();
        first.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Error());
        await first.StartStepConsumerAsync(Ct);
        var started = DateTime.UtcNow;
        await kafka.PublishStepAsync(StepJobOf(run, 0));
        await kafka.WaitUntilAsync(() => Task.FromResult(kafka.Read(VerifyTopics.RetryTiers[0].Topic, TimeSpan.FromSeconds(5)).Count == 1),
            "the job in the 5 s tier");
        var firstCalls = first.StepRunner.Calls;
        await first.DisposeAsync();   // graceful: the retry consumer leaves its group at once

        await using var second = await WorkerHarness.CreateAsync(stack, Group(prefix), postgres: first.Postgres);
        await second.StartStepConsumerAsync(Ct);

        await kafka.WaitUntilAsync(Verified(second, run), "the retried job on the restarted worker", TimeSpan.FromSeconds(45));
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(4.5), "never run before it was due");
        Assert.Equal((1, 1), (firstCalls, second.StepRunner.Calls));
    }

    /// <summary>F18: a graceful stop fetches nothing new, lets the running job finish and commits it.</summary>
    [Fact]
    public async Task AGracefulStop_FinishesAndCommits()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        worker.StepRunner.Handler = async (request, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            return worker.StepRunner.Honest(request);
        };
        await worker.StartStepConsumerAsync(Ct);
        var produced = await kafka.PublishStepAsync(StepJobOf(run, 0));
        await kafka.WaitUntilAsync(() => Task.FromResult(worker.StepRunner.Calls == 1), "the job running");

        await worker.StepConsumer.StopAsync(Ct);

        await kafka.WaitUntilAsync(Verified(worker, run), "the verdict applied by Runs");
        Assert.Equal(produced.Offset.Value + 1, await kafka.CommittedAsync(produced.Partition.Value));
        Assert.False(worker.State.Ready);
    }

    /// <summary>F19: a slot stuck outside Godot trips the watchdog; the worker exits; on restart the job runs again.</summary>
    [Fact]
    public async Task AStuckSlot_TripsTheWatchdog_AndTheJobRunsAgain()
    {
        var prefix = NewPrefix();
        var fast = new Dictionary<string, string?> { ["Verifier:Segment:ProcessTimeout"] = "00:00:01", ["Verifier:Segment:WatchdogMargin"] = "00:00:02" };
        await using var stuck = await WorkerHarness.CreateAsync(stack, Group(prefix, more: fast));
        using var kafka = await KafkaTools.OpenAsync(stack, stuck);
        var run = await stuck.SeedRunAsync();
        var other = await stuck.SeedRunAsync();
        stuck.StepRunner.Handler = async (request, _) =>
        {
            if (request.RunId == run.RunId.ToString("D"))
            {
                await Task.Delay(Timeout.Infinite);   // a call that never returns, outside Godot's own timeout
            }

            return stuck.StepRunner.Honest(request);
        };
        var exited = new TaskCompletionSource();
        stuck.StepConsumer.OnWatchdogTrip = () => exited.TrySetResult();
        await stuck.StartStepConsumerAsync(Ct);

        await kafka.PublishStepAsync(StepJobOf(run, 0), partition: 0);
        await kafka.PublishStepAsync(StepJobOf(other, 0), partition: 1);

        await exited.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1L, stuck.Metrics.Count("rpg.slot_watchdog_trips"));
        Assert.False(stuck.State.Ready);
        Assert.Equal("Verified", await StatusAsync(stuck, other, 0));   // the other slot finished and was committed
        Assert.Equal("Pending", await StatusAsync(stuck, run, 0));

        await using var restarted = await WorkerHarness.CreateAsync(stack, Group(prefix), postgres: stuck.Postgres);
        await restarted.StartStepConsumerAsync(Ct);
        await kafka.WaitUntilAsync(Verified(restarted, run), "the stuck job, run again", TimeSpan.FromSeconds(40));
        Assert.Equal(1, restarted.StepRunner.Calls);   // the committed job was not run again
    }

    /// <summary>F21: the broker forgot the group's offsets: earliest rereads every kept job, and each is found decided.</summary>
    [Fact]
    public async Task ExpiredGroupOffsets_RereadFromEarliest_Harmlessly()
    {
        var prefix = NewPrefix();
        await using var first = await WorkerHarness.CreateAsync(stack, Group(prefix));
        using var kafka = await KafkaTools.OpenAsync(stack, first);
        var run = await first.SeedRunAsync();
        await first.StartStepConsumerAsync(Ct);
        await kafka.PublishStepAsync(StepJobOf(run, 0));
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the job verified and committed");
        await first.DisposeAsync();

        // A static member stays in the group until its session times out: the group can be deleted once it is empty.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                await kafka.DeleteGroupAsync();
                break;
            }
            catch (Confluent.Kafka.Admin.DeleteGroupsException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, Ct);
            }
        }

        await using var second = await WorkerHarness.CreateAsync(stack, Group(prefix), postgres: first.Postgres);
        await second.StartStepConsumerAsync(Ct);

        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the reread committed");
        Assert.Equal(1L, second.Metrics.Count("rpg.step_jobs", "result=duplicate"));
        Assert.Equal(0, second.StepRunner.Calls);
    }

    /// <summary>
    /// Spec kafka-jobs 6: a run's steps are verified in parallel across partitions and joined by the aggregator. The later
    /// step finishes first; the verified prefix advances only over contiguous verified steps.
    /// </summary>
    [Fact]
    public async Task ARunsSteps_AreVerifiedInParallelAcrossPartitions_AndJoinedByTheAggregator()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack, Group(NewPrefix(), partitions: 2));
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        await worker.UploadAsync(run, 1, RunActionTypes.StartRun, snapshot: true, hash: FakeStepRunner.GenesisHash);
        Assert.Equal("verified", (await worker.Steps.ProcessAsync(StepJobOf(run, 0), Ct)).Result);
        await worker.UploadAsync(run, 2);
        await worker.UploadAsync(run, 3, RunActionTypes.Battle, snapshot: true);     // step 1: 1 to 3
        await worker.UploadAsync(run, 4);
        await worker.UploadAsync(run, 5, RunActionTypes.NextFloor, snapshot: true);  // step 2: 3 to 5
        var gate = new TaskCompletionSource();
        worker.StepRunner.Handler = async (request, _) =>
        {
            if (request.ToSeq == 3)
            {
                await gate.Task;   // step 1 is the slow one
            }

            return worker.StepRunner.Honest(request);
        };
        await worker.StartStepConsumerAsync(Ct);

        await kafka.PublishStepAsync(StepJobOf(run, 1), partition: 0);
        await kafka.PublishStepAsync(StepJobOf(run, 2), partition: 1);

        await kafka.WaitUntilAsync(Verified(worker, run, 2), "the later step, verified first");
        Assert.Equal("Pending", await StatusAsync(worker, run, 1));   // running in the other slot at the same time
        Assert.Equal(1, (await worker.RunStateAsync(run)).VerifiedSeq);
        gate.SetResult();
        await kafka.WaitUntilAsync(Verified(worker, run, 1), "the earlier step");
        await kafka.WaitUntilAsync(async () => (await worker.RunStateAsync(run)).VerifiedSeq == 5, "the prefix over both steps");
    }
}
