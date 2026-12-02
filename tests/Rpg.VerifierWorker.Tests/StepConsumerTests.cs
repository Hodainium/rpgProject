using Rpg.Contracts.Battle;
using Rpg.Verification;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec kafka-jobs 6 (F9, F10, F11), run-verify 3.4: the verify.steps side with a real broker. The offset is committed only
/// after the decision was carried out (the verdict committed, or the job produced to a retry or dead-letter topic and the
/// broker's delivery report received); a retry comes back through its tier; a dead letter stays in verify.steps.dlq.
/// </summary>
[Collection(StackCollection.Name)]
public class StepConsumerTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Func<Task<bool>> StepIs(WorkerHarness worker, Guid runId, int stepNo, string status) => async () =>
        await worker.ScalarAsync<string>("SELECT status FROM run_steps WHERE run_id = $1 AND step_no = $2", runId, stepNo) == status;

    [Fact]
    public async Task AProducedStepJob_IsVerified_AndTheLagReachesZero()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        await worker.StartStepConsumerAsync(Ct);

        await kafka.PublishStepAsync(StepJobOf(run, 0));

        await kafka.WaitUntilAsync(StepIs(worker, run.RunId, 0, "Verified"), "the genesis verdict");
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the offset commit");
        Assert.Empty(kafka.Read(VerifyTopics.DeadLetter, TimeSpan.FromSeconds(1)));
        Assert.Equal(FakeStepRunner.GenesisHash, await worker.ScalarAsync<string>("SELECT genesis_hash FROM runs WHERE run_id = $1", run.RunId));
        Assert.Equal(1L, worker.Metrics.Count("rpg.step_pickup_delay.count", "attempt=first"));   // spec kafka-jobs 5.1
    }

    /// <summary>F11: a runner error goes to the tier for its attempt, is held until due and comes back on verify.steps.</summary>
    [Fact]
    public async Task ARunnerError_ComesBackThroughTheShortestRetryTopic()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        var calls = 0;
        worker.StepRunner.Handler = (request, _) => Task.FromResult(
            Interlocked.Increment(ref calls) == 1 ? FakeStepRunner.Error() : worker.StepRunner.Honest(request));
        await worker.StartStepConsumerAsync(Ct);
        var started = DateTime.UtcNow;

        await kafka.PublishStepAsync(StepJobOf(run, 0));
        await kafka.WaitUntilAsync(StepIs(worker, run.RunId, 0, "Verified"), "the retried verdict");

        Assert.Equal(2, worker.StepRunner.Calls);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(4.5), "the retry waited for the 5 s tier");
        var held = Assert.Single(kafka.Read(VerifyTopics.RetryTiers[0].Topic));
        Assert.Equal(("1", VerifyTopics.Key(run.RunId, 0)), (KafkaTools.Header(held, VerifyTopics.AttemptHeader), held.Message.Key));
        Assert.NotNull(KafkaTools.Header(held, VerifyTopics.NotBeforeHeader));
        Assert.Equal(1L, worker.Metrics.Count("rpg.step_pickup_delay.count", "attempt=retry"));
        Assert.Equal(1L, worker.Metrics.Count("rpg.retry_hold.count", "tier=5s"));
    }

    /// <summary>F10: too many runner errors: the step is marked in Postgres and the job parked with its reason.</summary>
    [Fact]
    public async Task APermanentlyFailingStep_EndsInTheDeadLetterTopic_WithItsReason()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack, new() { ["Verifier:MaxAttempts"] = "1" });
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Error());
        var run = await worker.SeedRunAsync();
        await worker.StartStepConsumerAsync(Ct);

        var produced = await kafka.PublishStepAsync(StepJobOf(run, 0));

        var dead = Assert.Single(kafka.Read(VerifyTopics.DeadLetter, TimeSpan.FromSeconds(30)));
        Assert.Equal("attempts", KafkaTools.Header(dead, VerifyTopics.ReasonHeader));
        Assert.Equal(VerifyKafka.Header(produced.Message.Headers, VerifyTopics.MessageIdHeader),
            KafkaTools.Header(dead, VerifyTopics.MessageIdHeader));   // the outbox id survives into the DLQ
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "the offset commit");
        Assert.Equal("attempts", await worker.ScalarAsync<string>(
            "SELECT dead_letter_reason FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId));
        Assert.Equal("Pending", await worker.ScalarAsync<string>("SELECT status FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId));
    }

    /// <summary>F9: an unreadable value goes to the DLQ with its original key, is committed, and the partition moves on.</summary>
    [Fact]
    public async Task APoisonMessage_IsParked_AndThePartitionMovesOn()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        await worker.StartStepConsumerAsync(Ct);

        await kafka.PublishRawStepAsync("not json"u8.ToArray(), key: "odd-key", partition: 0);
        await kafka.PublishStepAsync(StepJobOf(run, 0), partition: 0);   // behind the poison, on the same partition

        await kafka.WaitUntilAsync(StepIs(worker, run.RunId, 0, "Verified"), "the job behind the poison");
        var dead = Assert.Single(kafka.Read(VerifyTopics.DeadLetter, TimeSpan.FromSeconds(10)));
        Assert.StartsWith("poison", KafkaTools.Header(dead, VerifyTopics.ReasonHeader));
        Assert.Equal("odd-key", dead.Message.Key);
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync() == 0, "both offsets committed");
        Assert.Equal(1, worker.StepRunner.Calls);
    }

    /// <summary>Review fix: /health/ready follows the broker (a lost broker reads unready, its return ready again).</summary>
    [Fact]
    public async Task Readiness_FollowsTheBroker()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        await worker.StartStepConsumerAsync(Ct);

        await Docker("pause", stack.Redpanda.Id);
        try
        {
            await kafka.WaitUntilAsync(() => Task.FromResult(!worker.State.Ready), "unready while the broker is gone",
                TimeSpan.FromSeconds(90));
        }
        finally
        {
            await Docker("unpause", stack.Redpanda.Id);
        }

        await kafka.WaitUntilAsync(() => Task.FromResult(worker.State.Ready), "ready once it is back", TimeSpan.FromSeconds(90));
    }

    private static async Task Docker(string verb, string container)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", $"{verb} {container}")
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        await process.WaitForExitAsync(Ct);
        Assert.Equal(0, process.ExitCode);
    }
}
