using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.Verification;
using PayoutResult = Rpg.EconomyApi.PayoutResult;
using RunFactsHandler = Rpg.EconomyApi.RunFactsHandler;
using SettlementOptions = Rpg.EconomyApi.SettlementOptions;

namespace Rpg.VerifierWorker.Tests.Infrastructure;

public sealed record ReplayRun(ReplayRunStatus Status, ReplayResult? Result, string Detail, ReplayUsage? Usage = null);

/// <summary>
/// Settles one seeded battle the way the system does since spec economy-split E3: the guarded verdict in Runs' transaction,
/// then, as if the run's verified prefix reached the battle and its <c>ActionVerified</c> (with the verdict's facts and outcome,
/// received at the battle's <c>submitted_at</c>) were consumed at once, its payout by Economy in a transaction of Economy's own
/// database (PR 4b: two databases, never one transaction). The code under test is production's
/// (<see cref="BattleVerdicts.CommitInTransactionAsync"/>, Economy's <see cref="RunFactsHandler"/>); only the replay (a
/// <see cref="FakeReplayRunner"/>) and the loop around it belong to the test. The settlement tests (settlement-outbox 2.2,
/// economy-rewards, economy-challenges) were written against the per-battle worker, which is gone.
/// </summary>
public sealed class BattleSettler(IServiceProvider services, IServiceProvider economy, FakeReplayRunner runner)
{
    /// <summary>Runs after both commits and before the return, where a worker could die before the ack.</summary>
    public Func<Task>? AfterCommit { get; set; }

    private readonly List<(Guid Id, BattleRow Row, ActionVerified Fact)> _waiting = [];

    /// <summary>
    /// Settlement switched off pauses the payout consumer (user 2026-12-07): the verified battles' facts wait on
    /// run.verified. Hands each one that waited to the consumer, in a transaction of its own; a second call delivers them again
    /// (a redelivery). Returns what each paid.
    /// </summary>
    public async Task<IReadOnlyList<PayoutResult>> PayWaitingAsync(CancellationToken ct)
    {
        var now = economy.GetRequiredService<TimeProvider>().GetUtcNow();
        var results = new List<PayoutResult>();
        List<(Guid Id, BattleRow Row, ActionVerified Fact)> waiting;
        lock (_waiting)
        {
            waiting = [.. _waiting];
        }

        foreach (var (id, row, fact) in waiting)
        {
            results.Add(await PayAsync(id, row, fact, now, ct));
        }

        return results;
    }

    /// <summary>One fact through Economy's payout handler, in a transaction of Economy's database, then its after-commit work.</summary>
    private async Task<PayoutResult> PayAsync(Guid id, BattleRow row, ActionVerified fact, DateTimeOffset now, CancellationToken ct)
    {
        var payouts = economy.GetRequiredService<RunFactsHandler>();
        PayoutResult paid;
        await using (var connection = await economy.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            paid = await payouts.PayBattleAsync(connection, transaction, id, row.PlayerId, row.RunId, row.BattleId, fact, now, ct);
            await transaction.CommitAsync(ct);
        }

        await payouts.AfterCommitAsync([paid]);
        return paid;
    }

    public async Task<JobDecision> ProcessAsync(VerifyBattleJob job, CancellationToken ct)
    {
        var data = services.GetRequiredService<NpgsqlDataSource>();
        var clock = services.GetRequiredService<TimeProvider>();
        var state = services.GetRequiredService<WorkerState>();

        var row = await LoadAsync(data, job.BattleId, ct);
        if (row is null)
        {
            return new JobDecision(JobAction.DeadLetter, "dead_lettered", Reason: "poison: unknown battle");
        }

        if (row.Status != nameof(BattleSessionStatus.Submitted))
        {
            return new JobDecision(JobAction.Ack, "duplicate");
        }

        using var activity = WorkerTrace.Source.StartActivity("godot.replay");
        var run = await runner.ReplayAsync($$"""{"snapshot":{{row.ConditionsJson}},"actionLog":{{row.ActionLogJson}}}""", ct);
        if (run.Status != ReplayRunStatus.Completed || run.Result is not { } result)
        {
            return new JobDecision(JobAction.Retry, "retry", VerifyKafka.TierForAttempt(1), Attempt: 1);
        }

        var now = clock.GetUtcNow();
        var verdict = new BattleVerdict(result.Verdict, result.ErrorCode, result.Error, result.Mismatch, result.Outcome,
            result.Turns, result.FinalStateHash, state.RulesetVersion, result.EngineVersion, now, result.Facts);
        await using (var connection = await data.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            if (!(await BattleVerdicts.CommitInTransactionAsync(connection, transaction, row, verdict, now, ct)).Committed)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new JobDecision(JobAction.Ack, "duplicate");
            }

            await transaction.CommitAsync(ct);
        }

        if (verdict.Status == ReplayVerdict.Verified)
        {
            // What run.verified carries for it (spec economy-split 3.1): ReceivedAt is the battle's submitted_at. Once Runs has
            // committed, the fact is on its way (the outbox): a payout that fails, or waits while settlement is off, is delivered
            // again by PayWaitingAsync.
            var id = FactIds.Verified(row.RunId, row.RunSeq);
            var fact = new ActionVerified(0, row.RunSeq, 0, new RunAction(RunActionTypes.Battle, 0), row.SubmittedAt,
                row.SubmittedAt, now, verdict.Facts, verdict.Outcome);
            if (!economy.GetRequiredService<Microsoft.Extensions.Options.IOptions<SettlementOptions>>().Value.Enabled)
            {
                Wait(id, row, fact);   // the consumer is paused
            }
            else
            {
                try
                {
                    await PayAsync(id, row, fact, now, ct);
                }
                catch
                {
                    Wait(id, row, fact);
                    throw;
                }
            }
        }

        if (AfterCommit is { } hook)
        {
            await hook();
        }

        return new JobDecision(JobAction.Ack, result.Verdict == ReplayVerdict.Verified ? "verified" : "rejected");
    }

    private void Wait(Guid id, BattleRow row, ActionVerified fact)
    {
        lock (_waiting)
        {
            _waiting.Add((id, row, fact));
        }
    }

    private static async Task<BattleRow?> LoadAsync(NpgsqlDataSource data, string battleId, CancellationToken ct)
    {
        await using var command = data.CreateCommand(
            """
            SELECT b.run_id, b.run_seq, r.player_id, b.status, b.ruleset_version, b.conditions::text, b.action_log::text,
                   b.submitted_at, b.attempts
            FROM battle_sessions b JOIN runs r ON r.run_id = b.run_id
            WHERE b.battle_id = $1
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = battleId });
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new BattleRow(battleId, reader.GetGuid(0), reader.GetInt32(1), reader.GetGuid(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7),
                reader.GetInt32(8))
            : null;
    }
}

/// <summary>A canned replay of one battle: what the removed per-battle worker got from Godot, for <see cref="BattleSettler"/>.</summary>
public sealed class FakeReplayRunner
{
    private readonly List<string> _requests = [];
    private int _calls;

    public const string Version = "4.7.2.stable.mono+aaaaaaaaaaaaaaaa";

    /// <summary>What a replay returns; the default verifies the battle in the request.</summary>
    public Func<string, CancellationToken, Task<ReplayRun>>? Handler { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public Task<ReplayRun> ReplayAsync(string requestJson, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        lock (_requests)
        {
            _requests.Add(requestJson);
        }

        return (Handler ?? ((request, _) => Task.FromResult(Verified(BattleIdOf(request)))))(requestJson, ct);
    }


    public static string BattleIdOf(string requestJson)
    {
        using var document = JsonDocument.Parse(requestJson);
        return document.RootElement.GetProperty("snapshot").GetProperty("battleId").GetString()!;
    }

    public static ReplayRun Verified(string battleId, BattleFacts? facts = null, BattleOutcome outcome = BattleOutcome.Victory) =>
        new(ReplayRunStatus.Completed,
            new ReplayResult(1, battleId, ReplayVerdict.Verified, null, null, null, outcome, 12,
                new string('c', 64), "fake-engine", facts), "");

    public static ReplayRun Rejected(string battleId, MismatchReason reason = MismatchReason.FinalHashMismatch) => new(
        ReplayRunStatus.Completed,
        new ReplayResult(1, battleId, ReplayVerdict.Rejected, ReplayErrors.ReplayMismatchCode,
            ReplayErrors.ReplayMismatchName, new ReplayMismatch(reason, 4, "tampered"), BattleOutcome.Victory, 12,
            new string('d', 64), "fake-engine"), "");

    public static ReplayRun Error(string detail = "boom") => new(ReplayRunStatus.RunnerError, null, detail);
}

