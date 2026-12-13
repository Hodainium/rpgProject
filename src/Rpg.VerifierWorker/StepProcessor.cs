using System.Diagnostics;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Verification;

namespace Rpg.VerifierWorker;

/// <summary>
/// One step job, start to decision (spec run-verify 2.2; stateless since spec economy-split E4). It knows nothing about Kafka
/// and nothing about Postgres: it asks Runs for the step's input (the claim check), runs Godot, and returns what the consumer
/// must do; the consumer publishes the result and commits the job's offset in one Kafka transaction (E6). Runs applies the
/// verdict (E5).
/// </summary>
public sealed class StepProcessor(IStepInputSource inputs, IStepRunner runner, WorkerState state,
    IOptions<VerifierOptions> options, WorkerMetrics metrics, TimeProvider clock, ILogger<StepProcessor> logger)
{
    /// <param name="attempt">The attempt the job arrived with (its <c>x-attempt</c> header: runner errors so far). A postponed job
    /// keeps it.</param>
    public async Task<JobDecision> ProcessAsync(VerifyStepJob job, CancellationToken ct, int attempt = 0)
    {
        var jobStarted = Stopwatch.GetTimestamp();
        var answer = await inputs.GetAsync(job, ct);
        switch (answer)
        {
            case StepInputAnswer.NotFound:
                logger.LogWarning("Step {Run}/{Epoch}/{Step} is unknown to Runs: its job is dropped", job.RunId, job.Epoch, job.StepNo);
                return Decide(new JobDecision(JobAction.Ack, "not_found"));
            case StepInputAnswer.Gone { Conflict: { Status: "DeadLettered" } conflict }:
                // Runs marked the step itself (step 1 whose genesis will never come): the job is parked beside it.
                return Decide(new JobDecision(JobAction.DeadLetter, "dead_letter", Reason: conflict.Reason, Attempt: attempt));
            case StepInputAnswer.Gone gone:
                // Decided already (duplicate), voided (superseded), or a run that no longer needs it (run_gone): nothing to do.
                return Decide(new JobDecision(JobAction.Ack, gone.Conflict.Reason));
            case StepInputAnswer.NotReady:
                // Step 1 waits for the genesis job's start snapshot. Normally seconds. A wait is not an attempt.
                return Decide(new JobDecision(JobAction.Retry, "postponed", VerifyTopics.RetryTiers[0], Attempt: attempt));
            case StepInputAnswer.Unreadable unreadable:
                // Review fix: Runs answered 200 with a body this worker cannot read; the same body would come again.
                logger.LogError("Step {Run}/{Step}: Runs' input is unreadable ({Detail}); dead-lettered", job.RunId, job.StepNo,
                    unreadable.Detail);
                return Decide(DeadLetter(job, "dead_letter", Rpg.Contracts.Internal.StepInputReasons.InputError, attempt + 1));
            case StepInputAnswer.Unavailable unavailable:
                // F17: Runs is down (or refused the token). Nothing was decided: the attempt is not counted.
                logger.LogWarning("Step {Run}/{Step} postponed: Runs did not serve its input ({Detail})", job.RunId, job.StepNo,
                    unavailable.Detail);
                return Decide(new JobDecision(JobAction.Retry, "postponed", VerifyTopics.RetryTiers[1], Attempt: attempt));
        }

        // The ruleset is checked once Runs says the step still needs a verdict: a late duplicate of a decided step is acked
        // above, not parked.
        var input = (StepInputAnswer.Ready)answer;
        var kind = input.Kind.ToString().ToLowerInvariant();
        if (!state.Accepts(job.RulesetVersion))
        {
            return Decide(DeadLetter(job, "ruleset", "ruleset", attempt), kind);
        }

        var started = Stopwatch.GetTimestamp();
        Activity.Current?.SetTag("rpg.step_kind", kind);
        StepRun run;
        // Spec observability 2.1: Godot's wall time as a child span of verify.step, apart from the worker's own work.
        using (var replay = WorkerTrace.Source.StartActivity("godot.replay"))
        {
            try
            {
                run = await runner.RunAsync(input.RequestJson, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run = new StepRun(ReplayRunStatus.RunnerError, null, ex.Message);
            }

            replay?.SetTag("rpg.replay_status", run.Status.ToString());
            if (run.Status != ReplayRunStatus.Completed)
            {
                replay?.SetStatus(ActivityStatusCode.Error, run.Status.ToString());
            }
        }

        var took = Stopwatch.GetElapsedTime(started);
        if (run.Status == ReplayRunStatus.Completed && run.Verdict is { } reported)
        {
            metrics.StepDuration(kind, took);
            metrics.GodotUsage(reported.Status == ReplayVerdict.Verified ? "verified" : "rejected", run.Usage);
            var now = clock.GetUtcNow();
            var verdict = reported with { VerifierRulesetVersion = state.RulesetVersion, VerifiedAt = now };
            if (verdict.Mismatch is { } mismatch)
            {
                metrics.StepMismatch(mismatch.Reason);
            }

            foreach (var battle in verdict.Battles.Where(b => b.Verdict == ReplayVerdict.Rejected && b.Mismatch is not null))
            {
                metrics.Rejection(battle.Mismatch!.Reason);
            }

            var malformed = verdict.Mismatch?.Reason == StepMismatchReason.MalformedRequest;
            var result = verdict.Status == ReplayVerdict.Verified ? "verified" : malformed ? "malformed" : "rejected";
            // Spec kafka-jobs 5.1: the processor's time outside Godot (the input request before; the publish is the consumer's).
            metrics.StepOutsideGodot(Stopwatch.GetElapsedTime(jobStarted) - took);
            return Decide(new JobDecision(JobAction.Ack, result,
                Publish: Result(job, StepResultKind.Verdict, attempt + 1, verdict, null)), kind);
        }

        metrics.GodotUsage("error", run.Usage);
        logger.LogWarning("Step {Run}/{Step} failed: {Status} {Detail}", job.RunId, job.StepNo, run.Status, run.Detail);
        var attempts = attempt + 1;
        if (attempts >= options.Value.MaxAttempts)
        {
            return Decide(DeadLetter(job, "dead_letter", "attempts", attempts), kind);
        }

        return Decide(new JobDecision(JobAction.Retry, "retry", VerifyKafka.TierForAttempt(attempts), Attempt: attempts), kind);
    }

    /// <summary>
    /// A job parked on the dead-letter topic, with the result that tells Runs to mark its step (spec economy-split 2.1: the
    /// worker can no longer write <c>dead_lettered_at</c> itself).
    /// </summary>
    public JobDecision DeadLetter(VerifyStepJob job, string label, string reason, int attempt) =>
        new(JobAction.DeadLetter, label, Reason: reason, Attempt: attempt,
            Publish: Result(job, StepResultKind.DeadLettered, attempt, null, reason));

    private VerifyStepResult Result(VerifyStepJob job, StepResultKind kind, int attempt, StepVerdict? verdict, string? reason) =>
        new(job.RunId, job.Epoch, job.StepNo, Math.Max(1, attempt), kind, verdict, reason, state.WorkerId, clock.GetUtcNow(),
            job.RequeueGen);

    /// <param name="kind">The step's kind once Runs served its input (spec observability O9), else unknown.</param>
    private JobDecision Decide(JobDecision decision, string kind = WorkerMetrics.UnknownKind)
    {
        // Spec observability 3: the decision on the verify.step span (a rejected step reads rpg.result=rejected).
        Activity.Current?.SetTag("rpg.result", decision.Result);
        metrics.StepJob(decision.Result, kind);
        return decision;
    }
}
