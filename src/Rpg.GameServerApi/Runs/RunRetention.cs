using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Ops;
using Rpg.Hosting.Retention;

namespace Rpg.GameServerApi.Runs;

/// <summary>Runs' own keys of the <c>Retention</c> section (spec data-retention 3.3; the shared keys are <c>RetentionOptions</c>).</summary>
public sealed class RunRetentionOptions
{
    /// <summary>DR2: a final run is compacted this long after it became final. At least 1 day.</summary>
    public TimeSpan RunCompactAfter { get; set; } = TimeSpan.FromDays(7);

    /// <summary>DR3: a rollback's voided tail of a final run is deleted this long after <c>voided_at</c>.</summary>
    public TimeSpan VoidedKeep { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Runs per compaction batch (one transaction). A run is about 30 checkpoint rows of some 10 KB each, so this is smaller than
    /// the row rules' <c>Retention:BatchSize</c>: the write burst of one batch stays small, also on the first pass after a deploy.
    /// </summary>
    public int RunCompactBatchRuns { get; set; } = 50;

    public static bool Valid(RunRetentionOptions o) =>
        o.RunCompactAfter >= TimeSpan.FromDays(1) && o.VoidedKeep > TimeSpan.Zero && o.RunCompactBatchRuns >= 1;

    public const string ValidMessage = "Retention: RunCompactAfter at least 1 day, VoidedKeep positive, RunCompactBatchRuns at least 1.";
}

/// <summary>
/// Runs' retention (spec data-retention DR1-DR3, 2.2), run by the shared <see cref="RetentionHost"/>. A run's inputs are its record
/// and are never touched: <c>runs</c>, <c>run_floors</c>, <c>run_actions</c> (but its two snapshot columns), <c>battle_sessions</c>,
/// <c>run_rollbacks</c>, <c>players</c>. The outbox has no rule (DR4: the relay deletes on confirm).
/// </summary>
public static class RunRetention
{
    public const string Service = "runs";

    public const string CompactionRule = "run_compaction";
    public const string VoidedActionsRule = "voided_actions";
    public const string VoidedBattlesRule = "voided_battles";

    /// <summary>The tables of spec 1.1 whose size Runs reports (<c>rpg_db_table_bytes</c>).</summary>
    public static readonly IReadOnlyList<string> MeasuredTables =
    [
        "runs", "run_floors", "run_actions", "battle_sessions", "run_rollbacks", "run_steps", "run_actions_voided",
        "battle_sessions_voided", "outbox", "parked_verdicts",
    ];

    /// <summary>The rules, in the order a pass runs them. Each window is read at the pass, so a configuration reload applies.</summary>
    public static IReadOnlyList<RetentionRule> Rules(Func<RunRetentionOptions> runs, Func<TimeSpan> cutoverMargin) =>
    [
        Compaction(() => runs().RunCompactAfter, cutoverMargin, () => runs().RunCompactBatchRuns),
        RetentionRules.DeleteOlderThan(VoidedActionsRule, "run_actions_voided", "voided_at", () => runs().VoidedKeep, FinalRun("run_actions_voided")),
        RetentionRules.DeleteOlderThan(VoidedBattlesRule, "battle_sessions_voided", "voided_at", () => runs().VoidedKeep, FinalRun("battle_sessions_voided")),
    ];

    /// <summary>DR3: only a final run's voided rows (a run still in play may roll back again; its trail stays until it ends).</summary>
    private static string FinalRun(string table) =>
        $"EXISTS (SELECT 1 FROM runs r WHERE r.run_id = {table}.run_id AND r.final_fact IS NOT NULL)";

    /// <summary>
    /// A run due for compaction (DR2): final (its one final fact written: never verified again) for <c>RunCompactAfter</c> (from
    /// <c>final_at</c>; a run final before migration 0025 has none and counts from its end), not compacted yet. $1 the age limit.
    /// Every due run is on the backlog, also one the backfill gate below still holds.
    /// </summary>
    private const string Due =
        "r.final_fact IS NOT NULL AND r.compacted_at IS NULL AND COALESCE(r.final_at, r.ended_at, r.started_at) < $1";

    /// <summary>
    /// While the one-time fact backfill (game-analytics G12) has not finished, a run it will still read is not compacted: one
    /// started before the cutover plus its margin (it reads those runs' step verdicts). $2 the cutover margin.
    /// </summary>
    private const string BackfillGate =
        """
        (EXISTS (SELECT 1 FROM fact_backfill WHERE id = 1 AND state = 'done')
         OR r.started_at >= (SELECT enabled_at FROM fact_cutover WHERE id = 1) + $2)
        """;

    private const string BusyKey = "busy";

    /// <summary>
    /// DR2, 2.2: a batch of final runs, longest final first, each locked (<c>FOR UPDATE SKIP LOCKED</c> on <c>runs</c>: the row lock the
    /// aggregator, the upload, the operator reject and the stale-step sweeper take). Under that lock, a run with a <c>Pending</c> step
    /// (waiting, or dead-lettered and undecided) or a parked verdict is left (<c>busy</c>; remembered for the rest of the pass, its
    /// age stays on the backlog). The others lose their checkpoints (<c>snapshot</c>, <c>verified_snapshot</c> set to NULL) and their
    /// steps but the <c>Rejected</c> ones (a 2002's evidence), and get <c>compacted_at</c>. All in the batch's one transaction.
    /// </summary>
    public static RetentionRule Compaction(Func<TimeSpan> after, Func<TimeSpan> cutoverMargin, Func<int> batchRuns) => new(CompactionRule,
        async (context, ct) =>
        {
            var busy = context.PassState.TryGetValue(BusyKey, out var held) && held is List<Guid> list ? list : [];
            context.PassState[BusyKey] = busy;
            var candidates = new List<Guid>();
            await using (var select = context.Command(
                             $"""
                              SELECT r.run_id FROM runs r
                              WHERE {Due} AND {BackfillGate} AND r.run_id <> ALL($3)
                              ORDER BY COALESCE(r.final_at, r.ended_at, r.started_at) LIMIT $4
                              FOR UPDATE OF r SKIP LOCKED
                              """, (context.Now - after()).ToUniversalTime(), cutoverMargin(), busy.ToArray(), context.BatchSize))
            await using (var reader = await select.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    candidates.Add(reader.GetGuid(0));
                }
            }

            if (candidates.Count == 0)
            {
                return 0;
            }

            var open = new HashSet<Guid>();
            await using (var check = context.Command(
                             """
                             SELECT c FROM unnest($1::uuid[]) AS c
                             WHERE EXISTS (SELECT 1 FROM run_steps s WHERE s.run_id = c AND s.status = 'Pending')
                                OR EXISTS (SELECT 1 FROM parked_verdicts p WHERE p.key = c::text)
                             """, candidates.ToArray()))
            await using (var reader = await check.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    open.Add(reader.GetGuid(0));
                }
            }

            busy.AddRange(open);
            context.Count(RetentionResults.Busy, open.Count);
            var ready = candidates.Where(c => !open.Contains(c)).ToArray();
            if (ready.Length == 0)
            {
                return 0;
            }

            await context.ExecuteAsync(
                """
                UPDATE run_actions SET snapshot = NULL, verified_snapshot = NULL
                WHERE run_id = ANY($1) AND (snapshot IS NOT NULL OR verified_snapshot IS NOT NULL)
                """, ct, ready);
            await context.ExecuteAsync("DELETE FROM run_steps WHERE run_id = ANY($1) AND status <> 'Rejected'", ct, ready);
            await context.ExecuteAsync("UPDATE runs SET compacted_at = $2 WHERE run_id = ANY($1)", ct, ready,
                context.Now.ToUniversalTime());
            return ready.Length;
        },
        (context, ct) => context.CountAsync(
            $"SELECT count(*) FROM (SELECT 1 FROM runs r WHERE {Due} LIMIT $2) AS due", ct,
            (context.Now - after()).ToUniversalTime(), context.BacklogCap))
    {
        Tables = ["run_actions.snapshot", "run_actions.verified_snapshot", "run_steps"],
        Result = RetentionResults.Compacted,
        BatchSize = batchRuns,
    };

    /// <summary>Registers the host with Runs' rules and options.</summary>
    public static IServiceCollection AddRunRetention(this IServiceCollection services)
    {
        services.AddOptions<RunRetentionOptions>().BindConfiguration(RetentionOptions.Section)
            .Validate(RunRetentionOptions.Valid, RunRetentionOptions.ValidMessage)
            .ValidateOnStart();
        return services.AddRetention(sp =>
        {
            var runs = sp.GetRequiredService<IOptionsMonitor<RunRetentionOptions>>();
            var backfill = sp.GetRequiredService<IOptionsMonitor<BackfillOptions>>();
            return new RetentionSettings
            {
                Service = Service,
                DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
                Migrations = sp.GetRequiredService<MigrationRunner>(),
                Rules = Rules(() => runs.CurrentValue, () => backfill.CurrentValue.CutoverMargin),
                MeasuredTables = MeasuredTables,
            };
        });
    }
}
