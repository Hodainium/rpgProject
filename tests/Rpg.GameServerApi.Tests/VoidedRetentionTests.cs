using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Retention;
using static Rpg.GameServerApi.Tests.RunCompactionTests;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec data-retention DR3, 6.2: a rollback's voided tail (<c>run_actions_voided</c>, <c>battle_sessions_voided</c>) is deleted
/// <c>Retention:VoidedKeep</c> (30 days) after <c>voided_at</c>, only for a final run; <c>run_rollbacks</c> stays for ever.
/// </summary>
[Collection(StackCollection.Name)]
public class VoidedRetentionTests(StackFixture stack)
{
    private static readonly Dictionary<string, string?> Quiet = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
        ["Verdicts:Enabled"] = "false",
        // The test database's cutover is its creation: with no margin, a run started after it is not the fact backfill's input.
        ["Backfill:CutoverMargin"] = "00:00:00",
    };

    [Fact]
    public async Task VoidedRows_Of_AFinalRun_GoAfter30Days_YoungerOnesAndOpenRunsStay()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var final = await FinalRunAsync(factory, "alice", TimeSpan.FromDays(1));   // too young to compact: only DR3 acts
        var open = await FinalRunAsync(factory, "bob", TimeSpan.FromDays(1));
        await ExecuteAsync(factory, $"UPDATE runs SET final_fact = NULL WHERE run_id = '{open}'");
        foreach (var run in new[] { final, open })
        {
            await ExecuteAsync(factory,
                $"""
                 INSERT INTO run_actions_voided (run_id, seq, floor, type, action, state_hash, played_at, received_at, epoch, voided_at)
                 VALUES ('{run}', 10, 0, 'battle', '{"{}"}', 'old', now(), now(), 0, now() - interval '31 days'),
                        ('{run}', 11, 0, 'enter_room', '{"{}"}', 'young', now(), now(), 0, now() - interval '29 days');
                 INSERT INTO battle_sessions_voided (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status,
                   submitted_at, attempts, epoch, voided_at)
                 VALUES ('{run}/old', '{run}', 10, 1, 'r', '{"{}"}', '{"{}"}', 'Submitted', now(), 0, 0, now() - interval '31 days'),
                        ('{run}/young', '{run}', 11, 1, 'r', '{"{}"}', '{"{}"}', 'Submitted', now(), 0, 0, now() - interval '29 days');
                 INSERT INTO run_rollbacks (run_id, epoch, rollback_to_seq, rejected_step_no, reason, voided_actions, voided_battles,
                   terminal, mismatch_seq, rolled_back_at)
                 VALUES ('{run}', 0, 9, 3, 'StateHashMismatch', 2, 2, false, 10, now() - interval '31 days');
                 """);
        }

        var report = await PassAsync(factory);

        Assert.Equal(1L, report.Count(RunRetention.VoidedActionsRule, RetentionResults.Deleted));
        Assert.Equal(1L, report.Count(RunRetention.VoidedBattlesRule, RetentionResults.Deleted));
        Assert.Equal([$"{final}:young", $"{open}:old", $"{open}:young"], await ListAsync(factory,
            "SELECT run_id || ':' || state_hash FROM run_actions_voided ORDER BY run_id = '" + final + "' DESC, run_id, seq"));
        Assert.Equal([$"{final}/young", $"{open}/old", $"{open}/young"], await ListAsync(factory,
            "SELECT battle_id FROM battle_sessions_voided ORDER BY run_id = '" + final + "' DESC, battle_id"));
        Assert.Equal(2L, await ScalarAsync(factory, "SELECT count(*) FROM run_rollbacks"));   // the trail stays
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM runs WHERE compacted_at IS NOT NULL"));
    }
}
