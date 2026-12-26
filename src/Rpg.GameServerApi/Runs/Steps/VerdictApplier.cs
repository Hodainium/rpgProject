using System.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.Verification;
using Rpg.Hosting.Facts;

namespace Rpg.GameServerApi.Runs.Steps;

/// <param name="Result">The <c>rpg_verdict_apply_seconds</c> label: the aggregator's result (advanced | waiting | rolled_back |
/// rejected | won | noop), or duplicate | dead_lettered | stale | unknown_step.</param>
/// <param name="AfterCommit">The best-effort work once the transaction committed (metrics); null when nothing changed.</param>
public sealed record VerdictApplied(string Result, Func<CancellationToken, Task>? AfterCommit = null);

/// <summary>
/// Applies one worker result (spec economy-split E5, 2.1): a verdict is the guarded step update, the battles' verdicts, the
/// genesis or verified snapshot and the aggregator (and with it the run facts), in one transaction; a dead-letter result
/// marks the step. Idempotent by step: a second copy finds it decided and is a <c>duplicate</c>. After the commit, the
/// metrics; nothing is cached (spec read-optimization 2.1).
/// </summary>
public sealed class VerdictApplier(NpgsqlDataSource dataSource, MigrationRunner migrations, RpgMetrics metrics,
    IOptions<RunVerifyOptions> verify, TimeProvider clock, ILogger<VerdictApplier> logger)
{
    /// <summary>Tests: runs between the commit and the return, where the consumer could die before its offset commit.</summary>
    public Func<Task>? AfterCommitHook { get; set; }

    /// <summary>Applies <paramref name="result"/> in a transaction of its own; returns the result label.</summary>
    public async Task<string> ApplyAsync(VerifyStepResult result, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        VerdictApplied applied;
        await migrations.EnsureMigratedAsync(ct);
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        {
            using var factTally = FactTally.Begin();
            await using var transaction = await connection.BeginTransactionAsync(ct);
            applied = await ApplyInAsync(connection, transaction, result, ct);
            await transaction.CommitAsync(ct);
            factTally.Commit();   // the fact counters, now the transaction committed
        }

        if (AfterCommitHook is { } hook)
        {
            await hook();
        }

        await AfterCommitAsync(applied, result, ct);
        metrics.VerdictApply(applied.Result, Stopwatch.GetElapsedTime(started));
        return applied.Result;
    }

    /// <summary>
    /// The writes inside the caller's transaction (the consumer's, or a redrive's). The caller commits, then runs
    /// <see cref="AfterCommitAsync"/>. A duplicate wrote nothing: committing it is harmless.
    /// </summary>
    public async Task<VerdictApplied> ApplyInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        VerifyStepResult result, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (result.Kind == StepResultKind.DeadLettered)
        {
            var marked = await StepStore.DeadLetterAsync(connection, transaction, result.RunId, result.Epoch, result.StepNo,
                result.DeadLetterReason ?? "unknown", now, ct, result.RequeueGen);
            if (marked)
            {
                return new VerdictApplied("dead_lettered");
            }

            // Not marked: decided, voided or dead-lettered already (a duplicate), or Pending at a later generation: an operator
            // redrove the step after this result's job was written, and the redriven job decides it (stale).
            var current = await StepStore.LoadAsync(connection, transaction, result.RunId, result.Epoch, result.StepNo, ct);
            if (current is { Status: "Pending" } && current.RequeueGen != result.RequeueGen)
            {
                logger.LogInformation("A dead-letter result of generation {Gen} for step {Run}/{Epoch}/{Step} is stale (now {Now})",
                    result.RequeueGen, result.RunId, result.Epoch, result.StepNo, current.RequeueGen);
                return new VerdictApplied("stale");
            }

            metrics.VerdictDuplicate();
            return new VerdictApplied("duplicate");
        }

        var step = await StepStore.LoadAsync(connection, transaction, result.RunId, result.Epoch, result.StepNo, ct);
        if (step is null)
        {
            logger.LogWarning("A verdict for unknown step {Run}/{Epoch}/{Step} was dropped", result.RunId, result.Epoch, result.StepNo);
            return new VerdictApplied("unknown_step");
        }

        if (step.Status != "Pending")
        {
            metrics.VerdictDuplicate();
            return new VerdictApplied("duplicate");
        }

        // The stored verdict carries the time Runs applied it (as the worker's commit time before), and the worker's version.
        var verdict = result.Verdict! with { VerifiedAt = now };
        var commit = await StepStore.CommitInAsync(connection, transaction, step, verdict, verify.Value, now, ct);
        if (!commit.Committed)
        {
            metrics.VerdictDuplicate();
            return new VerdictApplied("duplicate");
        }

        return new VerdictApplied(commit.Aggregate?.Result ?? "noop", _ => AfterVerdict(step, commit, now));
    }

    /// <summary>The best-effort work after the caller's commit: nothing here may change the outcome.</summary>
    public async Task AfterCommitAsync(VerdictApplied applied, VerifyStepResult result, CancellationToken ct)
    {
        if (applied.AfterCommit is null)
        {
            return;
        }

        try
        {
            await applied.AfterCommit(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Post-commit work for step {Run}/{Step} failed (the verdict stands): {Message}", result.RunId,
                result.StepNo, ex.Message);
        }
    }

    private Task AfterVerdict(StepRow step, StepCommit commit, DateTimeOffset now)
    {
        metrics.StepQueueWait(now - step.CreatedAt);
        metrics.VerifyEndToEnd(step.Kind, now - step.CreatedAt);
        if (commit.Aggregate is { } aggregate)
        {
            metrics.Fanin(aggregate.Result);
            metrics.FloorsVerified(aggregate.FloorsVerified);
            if (aggregate.Result == "won")
            {
                metrics.RunVerdict("won");
            }

            if (aggregate.Result is "rolled_back" or "rejected" && aggregate.Reason is { } reason)
            {
                var terminal = aggregate.Result == "rejected";
                metrics.RunRolledBack(RunAggregator.CategoryOf(reason), terminal);
                if (terminal)
                {
                    metrics.RunVerdict("rejected");
                }
            }
        }

        return Task.CompletedTask;
    }
}
