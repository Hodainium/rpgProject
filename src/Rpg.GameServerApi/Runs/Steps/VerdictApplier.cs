using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.Verification;

namespace Rpg.GameServerApi.Runs.Steps;

/// <param name="Result">The <c>rpg_verdict_apply_seconds</c> label: the aggregator's result (advanced | waiting | rolled_back |
/// rejected | won | noop), or duplicate | dead_lettered | stale | unknown_step.</param>
/// <param name="AfterCommit">The best-effort work once the transaction committed (metrics, Redis); null when nothing changed.</param>
public sealed record VerdictApplied(string Result, Func<CancellationToken, Task>? AfterCommit = null);

/// <summary>
/// Applies one worker result (spec economy-split E5, 2.1): a verdict is the guarded step update, the battles' verdicts and
/// their pending settlement, the genesis or verified snapshot and the aggregator, in one transaction; a dead-letter result
/// marks the step. Idempotent by step: a second copy finds it decided and is a <c>duplicate</c>. After the commit, the
/// metrics and the Redis invalidations (fail open), as the worker did them before.
/// </summary>
public sealed class VerdictApplier(NpgsqlDataSource dataSource, MigrationRunner migrations, VerdictCache cache, RpgMetrics metrics,
    IOptions<SettlementOptions> settlement, IOptions<RunVerifyOptions> verify, TimeProvider clock, ILogger<VerdictApplier> logger)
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
            await using var transaction = await connection.BeginTransactionAsync(ct);
            applied = await ApplyInAsync(connection, transaction, result, ct);
            await transaction.CommitAsync(ct);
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
        var commit = await StepStore.CommitInAsync(connection, transaction, step, verdict, settlement.Value, verify.Value, now, ct);
        if (!commit.Committed)
        {
            metrics.VerdictDuplicate();
            return new VerdictApplied("duplicate");
        }

        return new VerdictApplied(commit.Aggregate?.Result ?? "noop", innerCt => AfterVerdictAsync(step, verdict, commit, now, innerCt));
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

    private async Task AfterVerdictAsync(StepRow step, StepVerdict verdict, StepCommit commit, DateTimeOffset now, CancellationToken ct)
    {
        metrics.StepQueueWait(now - step.CreatedAt);
        metrics.VerifyEndToEnd(step.Kind, now - step.CreatedAt);
        foreach (var settled in commit.Settlements)
        {
            metrics.Settlement(settled.Result switch
            {
                SettlementResult.Granted => "granted",
                SettlementResult.AlreadyMarked => "already_marked",
                SettlementResult.Rejected => "rejected",
                SettlementResult.NoRule => "no_rule",
                SettlementResult.BadId => "bad_id",
                SettlementResult.IgnoredFact => "ignored_fact",
                _ => "no_reward",
            });
            if (settled.Settlement is { } summary)
            {
                metrics.RewardRuleLookups("found", summary.Found);
                metrics.RewardRuleLookups("missing", summary.Missing);
                metrics.RewardRuleLookups("retired", summary.Retired);
                metrics.RewardRuleLookups("expired", summary.Expired);
                metrics.CompletionMarks("existing", summary.MarksExisting);   // marks already held at settlement; new ones are claimed at release
            }

            metrics.LedgerTransition("pending", settled.Grants.Sum(g => g.Gems));
        }

        if (commit.Aggregate is { } aggregate)
        {
            metrics.Fanin(aggregate.Result);
            metrics.FloorsVerified(aggregate.FloorsVerified);
            metrics.LedgerTransition("released", aggregate.GemsReleased);
            metrics.CompletionMarks("new", aggregate.MarksClaimed);
            metrics.CompletionMarks("existing", aggregate.AlreadyPaid);
            metrics.LedgerTransition("voided", aggregate.GemsVoided);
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

            if (aggregate.Changed || commit.Settlements.Count > 0 || step.Kind == "genesis")
            {
                if (!await cache.InvalidateRunAsync(step.RunId, step.PlayerId, floors: aggregate.Result is "rolled_back" or "rejected"
                        || aggregate.FloorsVerified > 0))
                {
                    metrics.CacheError("delete");
                }
            }
        }

        // A rollback in this commit voided every battle past its checkpoint (spec run-verify 2.4), including battles of this very
        // step: never cache a verdict for one, and drop what is cached for the voided seqs.
        var rolledBackTo = commit.Aggregate is { Result: "rolled_back" or "rejected" } rolled ? rolled.VerifiedSeq : int.MaxValue;
        if (commit.Aggregate?.VoidedBattleSeqs is { Count: > 0 } voided && !await cache.InvalidateBattlesAsync(step.RunId, voided))
        {
            metrics.CacheError("delete");
        }

        foreach (var row in commit.Battles.Where(b => b.RunSeq <= rolledBackTo))
        {
            var session = verdict.Battles.First(b => b.BattleId == row.BattleId);
            var rejected = session.Verdict == ReplayVerdict.Rejected;
            var response = new BattleSessionResponse(row.BattleId, row.RunId.ToString("D"), row.RunSeq,
                JsonSerializer.Deserialize<BattleSnapshot>(row.ConditionsJson, RpgJson.Options)!,
                JsonSerializer.Deserialize<ActionLog>(row.ActionLogJson, RpgJson.Options)!,
                row.Ruleset, rejected ? BattleSessionStatus.Rejected : BattleSessionStatus.Verified, row.SubmittedAt,
                new BattleVerdict(session.Verdict, session.ErrorCode, session.Error, session.Mismatch, session.Outcome,
                    session.Turns, session.FinalStateHash, verdict.VerifierRulesetVersion, session.EngineVersion, now, session.Facts));
            if (!await cache.PublishVerdictAsync(new StoredBattle(row.PlayerId, response)))
            {
                metrics.CacheError("set");
            }
        }

    }
}
