using Rpg.Contracts.Internal;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;

namespace Rpg.GameServerApi.Runs.Steps;

/// <summary>What Runs answers a worker that asks for a step's input (spec economy-split E4, 2.1).</summary>
public abstract record StepInputOutcome
{
    /// <summary>200: the <c>StepRequest</c> JSON, exactly as <see cref="StepStore.BuildAsync"/> built it.</summary>
    public sealed record Ready(string RequestJson, string Kind) : StepInputOutcome;

    /// <summary>425: step 1 waits for the genesis job's start snapshot.</summary>
    public sealed record NotReady : StepInputOutcome;

    /// <summary>409: decided, voided, or dead-lettered by Runs (the job goes to the dead-letter topic).</summary>
    public sealed record Gone(StepInputConflict Conflict) : StepInputOutcome;

    /// <summary>404: no such step.</summary>
    public sealed record NotFound : StepInputOutcome;
}

/// <summary>
/// Serves a step's input to a worker (spec economy-split E4): the checks the worker made before it ran Godot (decided, voided,
/// a run that no longer needs the step, step 1 before its genesis snapshot), then the <c>StepRequest</c>, built by the code that
/// built it in the worker (spec run-verify 3.3). Each served input counts one attempt on the step.
/// </summary>
public sealed class StepInputs(StepStore store, MigrationRunner migrations, RpgMetrics metrics, TimeProvider clock,
    ILogger<StepInputs> logger)
{
    /// <param name="requeueGen">The job's requeue generation: a job older than the step's last redrive is answered
    /// <c>requeued</c> (its replacement is on its way), so it never runs Godot or dead-letters the redriven step.</param>
    public async Task<StepInputOutcome> GetAsync(Guid runId, int epoch, int stepNo, CancellationToken ct, int requeueGen = 0)
    {
        await migrations.EnsureMigratedAsync(ct);   // a worker may ask before this instance's first request migrated the schema
        var outcome = await DecideAsync(runId, epoch, stepNo, requeueGen, ct);
        metrics.StepInputRequest(outcome switch
        {
            StepInputOutcome.Ready => "ok",
            StepInputOutcome.NotReady => "not_ready",
            StepInputOutcome.Gone => "gone",
            _ => "not_found",
        });
        return outcome;
    }

    private async Task<StepInputOutcome> DecideAsync(Guid runId, int epoch, int stepNo, int requeueGen, CancellationToken ct)
    {
        var step = await store.LoadAsync(runId, epoch, stepNo, ct);
        if (step is null)
        {
            // Spec data-retention DR2: a compacted run's steps are deleted (but its Rejected ones). A late or redelivered job for
            // one is expected and answered like any job its run no longer needs, not as an unknown step (VerifyJobsForUnknownSteps).
            return await store.RunCompactedAsync(runId, ct)
                ? Gone("Voided", StepInputReasons.RunGone)
                : new StepInputOutcome.NotFound();
        }

        if (step.Status == "Voided")
        {
            return Gone("Voided", StepInputReasons.Superseded);
        }

        if (step.Status != "Pending")
        {
            return Gone(step.Status, StepInputReasons.Duplicate);
        }

        if (requeueGen < step.RequeueGen)
        {
            return Gone(step.Status, StepInputReasons.Requeued);
        }

        // F19: a rollback moved the run to a later epoch; this epoch's steps are no longer the run's.
        if (step.Epoch < step.RunEpoch)
        {
            await store.VoidAsync(step.RunId, step.Epoch, step.StepNo, ct);
            return Gone("Voided", StepInputReasons.Superseded);
        }

        // A run the verifier ended needs no more steps; a run abandoned before it uploaded anything needs no anchor.
        var finished = step.RunStatus == "Rejected"
                       || (step.Kind == "genesis" && step.RunStatus is not ("Active" or "Verifying") && step.LastSeq == 0);
        if (finished)
        {
            await store.VoidAsync(step.RunId, step.Epoch, step.StepNo, ct);
            return Gone("Voided", step.Kind == "genesis" ? StepInputReasons.RunGone : StepInputReasons.Superseded);
        }

        StepInput? input;
        try
        {
            input = await store.BuildAsync(step, ct);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or System.Data.Common.DbException or TimeoutException))
        {
            // What Runs stored cannot be built into a request (a bug or a broken row, not an outage): asking again cannot help.
            // The step is dead-lettered like a runner error past its attempts, and the operator redrives it once fixed.
            logger.LogError(ex, "Step {Run}/{Epoch}/{Step}: its input could not be built; dead-lettered", step.RunId, step.Epoch,
                step.StepNo);
            await store.DeadLetterAsync(step.RunId, step.Epoch, step.StepNo, StepInputReasons.InputError, clock.GetUtcNow(), ct);
            return Gone("DeadLettered", StepInputReasons.InputError);
        }

        if (input is null)
        {
            // Step 1 waits for the genesis job's start snapshot. Normally seconds. A wait is not an attempt. Once genesis is
            // dead-lettered (or finished without writing a snapshot) nothing will come: step 1 is dead-lettered beside it.
            if (await store.GenesisCanStillCompleteAsync(step.RunId, ct))
            {
                return new StepInputOutcome.NotReady();
            }

            await store.DeadLetterAsync(step.RunId, step.Epoch, step.StepNo, StepInputReasons.GenesisMissing, clock.GetUtcNow(), ct);
            logger.LogWarning("Step {Run}/{Step} dead-lettered: its genesis step will never write the start snapshot", step.RunId,
                step.StepNo);
            return Gone("DeadLettered", StepInputReasons.GenesisMissing);
        }

        // Spec kafka-jobs 5.1, measured here since the worker no longer reads the step: from the job's latest write (requeued_at
        // when the sweeper or a redrive wrote it again, else the step's creation) to the input being served. A step served
        // before counts as a retry.
        metrics.StepPickupDelay(clock.GetUtcNow() - (step.RequeuedAt ?? step.CreatedAt), retry: step.Attempts > 0);
        await store.RecordAttemptAsync(step.RunId, step.Epoch, step.StepNo, ct);
        return new StepInputOutcome.Ready(input.RequestJson, step.Kind);
    }

    private static StepInputOutcome.Gone Gone(string status, string reason) => new(new StepInputConflict(status, reason));
}
