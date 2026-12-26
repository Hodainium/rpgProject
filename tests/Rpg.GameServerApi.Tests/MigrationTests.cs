using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.GameServerApi.Tests;

/// <summary>Spec server-authority 3.4 and 6: the SQL migration runner.</summary>
[Collection(StackCollection.Name)]
public class MigrationTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrations_CreateSchema_ThenAreANoOp()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());

        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);
        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);

        Assert.Equal(MigrationRunner.Scripts.Select(s => s.Name), await AppliedAsync(dataSource));
        // Spec economy-split E13: Runs' own tables only; the economy tables live in Economy's database since 0023.
        Assert.Equal(["battle_sessions", "battle_sessions_voided", "outbox",
                "parked_verdicts", "players", "run_actions", "run_actions_voided", "run_floors", "run_rollbacks", "run_steps", "runs",
                "schema_migrations"],
            await TablesAsync(dataSource));
        Assert.Equal(["created_at", "display_name", "player_id"], await ListAsync(dataSource,
            "SELECT column_name::text FROM information_schema.columns WHERE table_name = 'players' ORDER BY 1"));
    }

    [Fact]
    public async Task Migration0006_MovesSlice4cData_ToChallengesAndCycles_AndASecondApplyIsANoOp()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var player = Guid.NewGuid();
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            // The schema as slice 4c left it: scripts 0001..0005, recorded as applied.
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0006") < 0))
            {
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            // Slice 4c rows; the foreign keys are off for this session so the fixture needs no run or battle.
            await ExecuteAsync(connection, "SET session_replication_role = replica");
            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            await ExecuteAsync(connection,
                """
                INSERT INTO reward_rules (source_kind, source_id, currency, amount, version, created_by) VALUES
                  ('boss', 'demo.enemy.lich', 'gems', 25, 1, 'seed'), ('boss', 'demo.enemy.lich', 'gems', 30, 2, 'designer'),
                  ('boss', 'demo.enemy.golem', 'gems', 0, 1, 'designer')
                """);
            await ExecuteAsync(connection,
                $"INSERT INTO completion_marks (player_id, character_id, boss_id, battle_id) VALUES ('{player}', 'warrior', 'demo.enemy.lich', 'b1')");
            await ExecuteAsync(connection,
                $"""
                INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key, source_kind, source_id, rule_version) VALUES
                  ('{player}', 'gems', 30, 'completion_mark', 'b1', 'mark:b1:warrior:demo.enemy.lich', 'boss', 'demo.enemy.lich', 2),
                  ('{player}', 'gems', 10, 'completion_mark', 'b0', 'mark:b0:warrior:old', NULL, NULL, NULL)
                """);
            await ExecuteAsync(connection, "RESET session_replication_role");  // the connection goes back to the pool
        }

        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);   // its tables are dropped by the contract step
        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);

        Assert.Equal(["boss/demo.enemy.golem:1:0:once", "boss/demo.enemy.lich:1:25:once", "boss/demo.enemy.lich:2:30:once"],
            await ListAsync(dataSource,
                "SELECT challenge_id || ':' || version || ':' || amount || ':' || cycle FROM reward_rules ORDER BY 1"));
        Assert.Equal(["boss/demo.enemy.lich:once"],
            await ListAsync(dataSource, "SELECT challenge_id || ':' || cycle_key FROM completion_marks"));
        Assert.Equal(["-:-:-", "boss/demo.enemy.lich:2:-"],  // the older row has no challenge; the cycle key is null on both
            await ListAsync(dataSource,
                "SELECT COALESCE(challenge_id, '-') || ':' || COALESCE(rule_version::text, '-') || ':' || COALESCE(cycle_key, '-') " +
                "FROM wallet_ledger ORDER BY 1"));
        Assert.Equal(["challenge_id", "character_id", "cycle_key", "player_id"],
            await ListAsync(dataSource,
                "SELECT a.attname FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey) " +
                "WHERE i.indrelid = 'completion_marks'::regclass AND i.indisprimary ORDER BY 1"));
        Assert.Equal(ScriptsBefore(Contract).Count, (await AppliedAsync(dataSource)).Count);
    }

    [Fact]
    public async Task Migration0007_ReleasesTheLedgerRows_AndTheRunsItMarkedLegacyAreGoneAfter0018()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var player = Guid.NewGuid();
        var run = Guid.NewGuid();
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            // The schema as slice 4d left it: scripts 0001..0006, recorded as applied, with a run, an action and a paid mark.
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0007") < 0))
            {
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            await ExecuteAsync(connection,
                $"INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at) " +
                $"VALUES ('{run}', '{player}', 'r', 's', '{{a}}', 'Active', now())");
            await ExecuteAsync(connection,
                $"INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key) " +
                $"VALUES ('{player}', 'gems', 10, 'completion_mark', 'b1', 'mark:b1:a:boss/x')");
            await ExecuteAsync(connection, $"INSERT INTO wallets (player_id, gems, version) VALUES ('{player}', 10, 1)");
        }

        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);   // the ledger is dropped by the contract step
        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);   // a no-op

        Assert.Empty(await ListAsync(dataSource, "SELECT run_id::text FROM runs"));   // 0007 marked it legacy, 0018 deleted it
        Assert.Equal(["released:true"], await ListAsync(dataSource,
            "SELECT status || ':' || (released_at IS NOT NULL) FROM wallet_ledger"));   // slice 4 settled it
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            // A run started after the migration verifies, and the ledger invariant counts released rows only.
            await ExecuteAsync(connection,
                $"INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at) " +
                $"VALUES ('{Guid.NewGuid()}', '{player}', 'r', 's', '{{a}}', 'Abandoned', now())");
            await ExecuteAsync(connection,   // spec economy-split 0021: no row is pending any more; a voided one is not counted either
                $"INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key, status, voided_at, void_reason) " +
                $"VALUES ('{player}', 'gems', 5, 'completion_mark', 'k2', 'voided', now(), 'rollback')");
        }

        Assert.Equal(["Abandoned"], await ListAsync(dataSource, "SELECT status FROM runs"));
        Assert.Empty(await ListAsync(dataSource,
            "SELECT column_name::text FROM information_schema.columns WHERE table_name = 'runs' AND column_name = 'legacy'"));   // 0019
        Assert.Equal(["10"], await ListAsync(dataSource,
            $"SELECT COALESCE(sum(delta), 0)::text FROM wallet_ledger WHERE player_id = '{player}' AND status = 'released'"));
        var badStatus = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(Ct);
            await ExecuteAsync(connection,
                $"INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key, status) " +
                $"VALUES ('{player}', 'gems', 1, 'x', 'k3', 'maybe')");
        });
        Assert.Equal(PostgresErrorCodes.CheckViolation, badStatus.SqlState);
    }

    /// <summary>
    /// Spec run-verify decision 14: 0018 deletes the legacy runs with every row of theirs (actions, floors, battles, their old
    /// battle jobs); another run and its rows stay; 0019 then drops the column (expand/contract). A completion mark on a legacy
    /// battle stops it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Migration0018_DeletesTheLegacyRunsAndTheirRows_KeepsTheOthers(bool markOnALegacyBattle)
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var player = Guid.NewGuid();
        var (legacy, kept) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0018") < 0))
            {
                await ExecuteAsync(connection, "BEGIN;" + sql + ";COMMIT;");   // as the runner does: some take locks
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            foreach (var (run, isLegacy) in new[] { (legacy, true), (kept, false) })
            {
                await ExecuteAsync(connection,
                    $$"""
                      INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at, legacy)
                      VALUES ('{{run}}', '{{player}}', 'r', 's', '{a}', 'Lost', now(), {{(isLegacy ? "true" : "false")}});
                      INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, played_at, received_at)
                      VALUES ('{{run}}', 1, 0, 'battle', '{}', 'h', now(), now());
                      INSERT INTO run_floors (run_id, floor, floor_seed, issued_at) VALUES ('{{run}}', 0, 1, now());
                      INSERT INTO battle_sessions (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status, submitted_at)
                      VALUES ('b-{{run}}', '{{run}}', 1, 1, 'r', '{}', '[]', 'Submitted', now());
                      INSERT INTO outbox (id, destination, topic, key, type, payload, published_at)
                      VALUES (gen_random_uuid(), 'rabbit', 'battle', '{{run}}/f0/c1', 'VerifyBattleJob', '{"runId":"{{run}}"}', now());
                      """);
            }

            if (markOnALegacyBattle)
            {
                await ExecuteAsync(connection, "INSERT INTO completion_marks (player_id, character_id, challenge_id, battle_id) " +
                    $"VALUES ('{player}', 'a', 'boss/x', 'b-{legacy}')");
            }
        }

        // Up to 0024: 0025 deletes the published outbox rows this test reads (spec data-retention DR4; tested on its own).
        var runner = new RunnerBefore(dataSource, "0025");
        if (markOnALegacyBattle)
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => runner.EnsureMigratedAsync(Ct));
            Assert.Contains("completion mark", refused.MessageText);
            Assert.Equal(["Lost", "Lost"], await ListAsync(dataSource, "SELECT status FROM runs"));   // nothing changed
            return;
        }

        await runner.EnsureMigratedAsync(Ct);

        Assert.Equal([kept.ToString()], await ListAsync(dataSource, "SELECT run_id::text FROM runs"));
        foreach (var table in new[] { "run_actions", "run_floors", "battle_sessions" })
        {
            Assert.Equal([kept.ToString()], await ListAsync(dataSource, $"SELECT run_id::text FROM {table}"));
        }

        Assert.Equal([$"{kept}/f0/c1"], await ListAsync(dataSource, "SELECT key FROM outbox WHERE topic = 'battle'"));
        Assert.Empty(await ListAsync(dataSource,
            "SELECT column_name::text FROM information_schema.columns WHERE table_name = 'runs' AND column_name = 'legacy'"));   // 0019
    }

    /// <summary>Spec pack-shop 6: 0011 applies on top of slice 5's schema with its data, and a buy is a new request kind.</summary>
    [Fact]
    public async Task Migration0011_AddsThePackInventory_OnTopOfTheCardSchema_AndKeepsTheRequestLog()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var player = Guid.NewGuid();
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0011") < 0))
            {
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            await ExecuteAsync(connection, $"INSERT INTO account_requests (player_id, request_key, kind, request_hash, response) " +
                $"VALUES ('{player}', '{Guid.NewGuid()}', 'pack', 'h', '{{}}')");
        }

        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);   // the card tables are dropped by the contract step

        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, $"INSERT INTO account_requests (player_id, request_key, kind, request_hash, response) " +
                $"VALUES ('{player}', '{Guid.NewGuid()}', 'pack_buy', 'h', '{{}}')");
            await ExecuteAsync(connection, $"INSERT INTO pack_inventory (player_id, pack_id, count, updated_at) VALUES ('{player}', 'p', 1, now())");
        }

        Assert.Equal(["pack", "pack_buy"], await ListAsync(dataSource, "SELECT kind FROM account_requests ORDER BY kind"));
        var negative = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(Ct);
            await ExecuteAsync(connection, $"UPDATE pack_inventory SET count = -1 WHERE player_id = '{player}'");
        });
        Assert.Equal(PostgresErrorCodes.CheckViolation, negative.SqlState);
    }

    /// <summary>Spec account-session 3.1: 0012 applies on a database at 0011 with players in it; each starts with no session (0).</summary>
    [Fact]
    public async Task Migration0012_AddsTheAccountSession_StartingAtZero_ForExistingPlayers()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var player = Guid.NewGuid();
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0012") < 0))
            {
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            await ExecuteAsync(connection, $"INSERT INTO wallets (player_id, gems, dust, version) VALUES ('{player}', 70, 5, 9)");
        }

        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);   // the column and the wallet leave with the contract step

        Assert.Equal(["0"], await ListAsync(dataSource, $"SELECT account_session::text FROM players WHERE player_id = '{player}'"));
        // The column is renamed, not replaced: the balance and the account version survive.
        Assert.Equal(["70|5|9"], await ListAsync(dataSource,
            $"SELECT gems || '|' || dust || '|' || account_version FROM wallets WHERE player_id = '{player}'"));
    }

    /// <summary>Spec hash-id-lists H12: 0013 applies on a database at 0012 with checkpoints in it; their claims stay and no
    /// verified state exists yet (a resume serves the claims until a step verifies them).</summary>
    [Fact]
    public async Task Migration0013_AddsTheVerifiedSnapshot_EmptyForExistingCheckpoints()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var player = Guid.NewGuid();
        var run = Guid.NewGuid();
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0013") < 0))
            {
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            await ExecuteAsync(connection,
                $"INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at) VALUES ('{run}', '{player}', 'r', 'descent', '{{warrior}}', 'Active', now())");
            await ExecuteAsync(connection,
                $"INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, snapshot, played_at, received_at) VALUES ('{run}', 1, 0, 'start_run', '{{}}', 'h', '{{\"claim\":true}}', now(), now())");
        }

        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);

        Assert.Equal(["true|true"], await ListAsync(dataSource,
            $"SELECT (snapshot->>'claim') || '|' || (verified_snapshot IS NULL) FROM run_actions WHERE run_id = '{run}'"));
        Assert.Equal(["run_actions_voided"], await ListAsync(dataSource,   // a rollback archives the verifier's state with the claim
            "SELECT table_name FROM information_schema.columns WHERE table_name = 'run_actions_voided' AND column_name = 'verified_snapshot'"));
    }

    /// <summary>
    /// Spec drop-kafka 3.3: 0014 applies on a database at 0013 holding events. RunRolledBack becomes run_rollbacks rows with
    /// every field; RewardVoided fills voided_at / void_reason on its ledger row (the n-th event of a battle, character,
    /// challenge and cycle the n-th voided row); a voided row with no event gets the fallback; every redpanda row is gone,
    /// rabbit rows stay, and the outbox refuses a new redpanda row. A second runner changes nothing.
    /// </summary>
    [Fact]
    public async Task Migration0014_MovesTheEventsOnlyFactsIntoTables_AndDropsTheEvents()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var player = Guid.NewGuid();
        var run = Guid.NewGuid();
        var lostRun = Guid.NewGuid();   // an event for a run the table never had: skipped, not a foreign-key failure
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0014") < 0))
            {
                await ExecuteAsync(connection, sql);
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            await ExecuteAsync(connection, $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{player}', 'p', now())");
            await ExecuteAsync(connection,
                $"INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at) VALUES ('{run}', '{player}', 'r', 'descent', '{{warrior}}', 'Active', now())");

            async Task Event(string type, string payload, string at) => await ExecuteAsync(connection,
                "INSERT INTO outbox (id, destination, topic, key, type, payload, created_at) VALUES " +
                $"(gen_random_uuid(), 'redpanda', 't', '{player}', '{type}', '{{\"type\":\"{type}\",\"payload\":{payload}}}', '{at}')");
            async Task Ledger(string key, string battle, string status, string at) => await ExecuteAsync(connection,
                "INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key, created_at, challenge_id, cycle_key, character_id, status) " +
                $"VALUES ('{player}', 'gems', 10, 'completion_mark', '{battle}', '{key}', '{at}', 'boss/lich', 'once', 'warrior', '{status}')");

            await Event("RunRolledBack",
                $"{{\"runId\":\"{run}\",\"epoch\":1,\"rollbackToSeq\":9,\"rejectedStepNo\":4,\"reason\":\"LinkBroken\",\"voidedActions\":6,\"voidedBattles\":1,\"terminal\":false}}",
                "2026-11-01T10:00:00Z");
            await Event("RunRolledBack",
                $"{{\"runId\":\"{run}\",\"epoch\":2,\"rollbackToSeq\":0,\"rejectedStepNo\":-1,\"reason\":\"GenesisMismatch\",\"voidedActions\":0,\"voidedBattles\":0,\"terminal\":true}}",
                "2026-11-02T10:00:00Z");
            await Event("RunRolledBack",
                $"{{\"runId\":\"{lostRun}\",\"epoch\":1,\"rollbackToSeq\":1,\"rejectedStepNo\":1,\"reason\":\"LinkBroken\",\"voidedActions\":0,\"voidedBattles\":0,\"terminal\":false}}",
                "2026-11-02T10:00:00Z");
            // The n-th alert of a run is its n-th rollback's: epoch 1 found at seq 12; epoch 2's is malformed (no seq).
            await Event("AntiCheatAlert", $"{{\"runId\":\"{run}\",\"kind\":\"Link\",\"reason\":\"LinkBroken\",\"seq\":12}}", "2026-11-01T10:00:00Z");
            await Event("AntiCheatAlert", $"{{\"runId\":\"{run}\",\"seq\":\"x\"}}", "2026-11-02T10:00:00Z");
            await Event("RunRolledBack", $"{{\"runId\":\"{run}\",\"epoch\":3}}", "2026-11-05T10:00:00Z");   // malformed: skipped, never a failed upgrade
            // b1 voided twice under the same four (a replay after a rollback), b2 as already paid, b3 with no event.
            await Ledger("k1#voided:1", "b1", "voided", "2026-11-01T09:00:00Z");
            await Ledger("k2#voided:2", "b1", "voided", "2026-11-03T09:00:00Z");
            await Ledger("k3#voided:3", "b2", "voided", "2026-11-01T09:00:00Z");
            await Ledger("k4#voided:4", "b3", "voided", "2026-11-04T09:00:00Z");
            await Ledger("k5", "b4", "released", "2026-11-04T09:00:00Z");
            const string voided = "\"characterId\":\"warrior\",\"challengeId\":\"boss/lich\",\"cycleKey\":\"once\",\"amount\":10";
            await Event("RewardVoided", $"{{\"battleId\":\"b1\",{voided},\"reason\":\"LinkBroken\"}}", "2026-11-01T10:00:00Z");
            await Event("RewardVoided", $"{{\"battleId\":\"b1\",{voided},\"reason\":\"StateHashMismatch\"}}", "2026-11-03T10:00:00Z");
            await Event("RewardVoided", $"{{\"battleId\":\"b2\",{voided},\"reason\":\"AlreadyPaid\"}}", "2026-11-01T11:00:00Z");
            await Event("RewardVoided", $"{{\"battleId\":\"b9\",{voided},\"reason\":\"LinkBroken\"}}", "2026-11-01T12:00:00Z");   // no ledger row
            await ExecuteAsync(connection, "INSERT INTO outbox (id, destination, topic, key, type, payload) VALUES (gen_random_uuid(), 'rabbit', 'segment', 'r/0/0', 'VerifyStepJob', '{}')");
        }

        var log = new ListLogger<MigrationRunner>();
        await new RunnerBefore(dataSource, Contract, log).EnsureMigratedAsync(Ct);   // the ledger is dropped by the contract step
        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);   // nothing left to do

        // What did not reach a table is said once in the log: the malformed and the lost-run rollback, the rollback whose alert
        // has no seq, the void with no ledger row.
        Assert.Contains(log.Lines, line => line.StartsWith("Warning: Migration notice: 0014_drop_events: 2 RunRolledBack event(s) skipped", StringComparison.Ordinal)
            && line.Contains("1 rollback(s) without a mismatch seq", StringComparison.Ordinal)
            && line.Contains("1 RewardVoided event(s) matched no voided ledger row", StringComparison.Ordinal));

        Assert.Equal([$"{run}|1|9|4|LinkBroken|6|1|false|12|2026-11-01", $"{run}|2|0|-1|GenesisMismatch|0|0|true||2026-11-02"],
            await ListAsync(dataSource,
                "SELECT run_id || '|' || epoch || '|' || rollback_to_seq || '|' || rejected_step_no || '|' || reason || '|' || voided_actions" +
                " || '|' || voided_battles || '|' || terminal || '|' || COALESCE(mismatch_seq::text, '') || '|' || to_char(rolled_back_at AT TIME ZONE 'UTC', 'YYYY-MM-DD') FROM run_rollbacks ORDER BY epoch"));
        Assert.Equal(["k1#voided:1|rollback|2026-11-01T10", "k2#voided:2|rollback|2026-11-03T10", "k3#voided:3|already_marked|2026-11-01T11",
                      "k4#voided:4|rollback|2026-11-04T09", "k5||"],
            await ListAsync(dataSource,
                "SELECT idempotency_key || '|' || COALESCE(void_reason, '') || '|' || COALESCE(to_char(voided_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24'), '')" +
                " FROM wallet_ledger ORDER BY idempotency_key"));
        // The unpublished rabbit job then moves to Kafka with 0015 (spec kafka-jobs F17), which runs right after.
        Assert.Equal(["kafka"], await ListAsync(dataSource, "SELECT destination FROM outbox"));
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            var redpanda = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
                "INSERT INTO outbox (id, destination, topic, key, type, payload) VALUES (gen_random_uuid(), 'redpanda', 't', 'k', 't', '{}')"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, redpanda.SqlState);
            var unexplained = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
                "UPDATE wallet_ledger SET status = 'voided' WHERE idempotency_key = 'k5'"));   // a void needs its time and reason
            Assert.Equal(PostgresErrorCodes.CheckViolation, unexplained.SqlState);
        }
    }

    /// <summary>
    /// Spec kafka-jobs F17: 0015 applies on a database at 0014. An unpublished rabbit row moves to kafka (topic verify.steps)
    /// and is published after the deploy; published and dead-lettered rabbit rows keep their history; the check refuses a new
    /// rabbit row; run_steps gets the sweeper's columns. A second runner changes nothing.
    /// </summary>
    [Fact]
    public async Task UnpublishedRabbitRows_MoveToKafka()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, "CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL)");
            foreach (var (name, sql) in MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, "0015") < 0))
            {
                await ExecuteAsync(connection, $"BEGIN;\n{sql}\nCOMMIT;");   // as the runner applies them (0014 locks tables)
                await ExecuteAsync(connection, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', now())");
            }

            const string insert = "INSERT INTO outbox (id, destination, topic, key, type, payload, published_at, dead_lettered_at) VALUES (gen_random_uuid(), 'rabbit', 'segment', ";
            await ExecuteAsync(connection, insert + "'r/0/0', 'VerifyStepJob', '{}', NULL, NULL)");
            await ExecuteAsync(connection, insert + "'r/0/1', 'VerifyStepJob', '{}', now(), NULL)");
            await ExecuteAsync(connection, insert + "'r/0/2', 'VerifyStepJob', '{}', NULL, now())");
            await ExecuteAsync(connection, "INSERT INTO outbox (id, destination, topic, key, type, payload) VALUES (gen_random_uuid(), 'rabbit', 'battle', 'r/f0/c2', 'VerifyBattleJob', '{}')");
        }

        // Up to 0024: 0025 deletes the published outbox rows this test reads (spec data-retention DR4; tested on its own).
        await new RunnerBefore(dataSource, "0025").EnsureMigratedAsync(Ct);
        await new RunnerBefore(dataSource, "0025").EnsureMigratedAsync(Ct);   // nothing left to do

        Assert.Equal(["r/0/0|kafka|verify.steps|", "r/0/1|rabbit|segment|", "r/0/2|rabbit|segment|dead", "r/f0/c2|rabbit|battle|dead"],
            await ListAsync(dataSource, "SELECT key || '|' || destination || '|' || topic || '|' || CASE WHEN dead_lettered_at IS NULL THEN '' ELSE 'dead' END FROM outbox ORDER BY key"));
        // A legacy battle job never reaches verify.steps (it would read as step 0): parked with its reason (K8).
        Assert.Equal(["kafka-jobs: a legacy battle job has no topic (K8)"],
            await ListAsync(dataSource, "SELECT dead_letter_reason FROM outbox WHERE key = 'r/f0/c2'"));
        Assert.Equal(["requeue_gen", "requeued_at", "requeues"], await ListAsync(dataSource,   // requeue_gen: spec economy-split 2.1 (0020)
            "SELECT column_name FROM information_schema.columns WHERE table_name = 'run_steps' AND column_name LIKE 'requeue%' ORDER BY 1"));
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            var rabbit = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
                "INSERT INTO outbox (id, destination, topic, key, type, payload) VALUES (gen_random_uuid(), 'rabbit', 'segment', 'k', 't', '{}')"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rabbit.SqlState);
            var revived = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
                "UPDATE outbox SET dead_lettered_at = NULL WHERE key = 'r/0/2'"));   // an old rabbit row is history only
            Assert.Equal(PostgresErrorCodes.CheckViolation, revived.SqlState);
        }
    }

    /// <summary>
    /// Spec economy-split PR 6 (E12, E13, 3.6): 0023 applies on a database at 0022 holding economy rows whose copy is confirmed
    /// (the copy's marker). Every economy table and <c>players.account_session</c> are gone; the player, the run and its
    /// rows stay. A second runner changes nothing.
    /// </summary>
    [Fact]
    public async Task Migration0023_DropsTheEconomyTables_KeepsRunsOwn()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var (player, run) = await AtTheCutoverAsync(dataSource);
        await MarkCopiedAsync(dataSource);

        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);
        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);   // nothing left to do

        Assert.Equal(MigrationRunner.Scripts.Select(s => s.Name), await AppliedAsync(dataSource));
        Assert.Empty((await TablesAsync(dataSource)).Intersect(EconomyTables));
        Assert.Equal([$"{player}|p"], await ListAsync(dataSource, "SELECT player_id || '|' || display_name FROM players"));
        Assert.Equal([$"{run}|Active|1"], await ListAsync(dataSource,
            "SELECT r.run_id || '|' || r.status || '|' || count(a.seq) FROM runs r JOIN run_actions a USING (run_id) GROUP BY r.run_id, r.status"));
        Assert.Empty(await ListAsync(dataSource,
            "SELECT column_name::text FROM information_schema.columns WHERE table_name = 'players' AND column_name = 'account_session'"));
        Assert.Equal(["copy"], await ListAsync(dataSource, "SELECT how FROM economy_copy_marker"));   // kept: why the drop was allowed
    }

    /// <summary>
    /// The guard (PR 6, user 2026-12-07): economy rows with no confirmed copy (no marker table, or an empty one) refuse with
    /// <see cref="Rpg.Hosting.Migrations.MigrationRefusal"/> (the API stops with the hint), and nothing is dropped or recorded.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Migration0023_RowsWithoutAConfirmedCopy_AreRefused_NothingDropped(bool emptyMarkerTable)
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await AtTheCutoverAsync(dataSource);
        if (emptyMarkerTable)
        {
            await MarkCopiedAsync(dataSource, row: false);
        }

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct));

        Assert.True(Rpg.Hosting.Migrations.MigrationRefusal.Is(refused));
        Assert.Contains("--copy-from", refused.Hint);
        Assert.Contains("--mark-copied", refused.Hint);
        Assert.Contains("--mark-discarded", refused.Hint);
        Assert.Equal(EconomyTables.Order(StringComparer.Ordinal), (await TablesAsync(dataSource)).Intersect(EconomyTables));
        Assert.Equal(["1"], await ListAsync(dataSource, "SELECT count(*)::text FROM wallets"));
        Assert.Equal(ScriptsBefore(Contract).Select(s => s.Name), await AppliedAsync(dataSource));
    }

    /// <summary>
    /// Everything 0023 drops that Economy would not seed again counts, not only the wallet. Each case below is the database's
    /// only such row: a parked payout (an unpaid reward), an account session, an operator's challenge reset, an operator's rule
    /// version. 0023 refuses on each and drops nothing.
    /// </summary>
    [Theory]
    [InlineData("parked")]
    [InlineData("session")]
    [InlineData("reset")]
    [InlineData("rule")]
    public async Task Migration0023_AnyDataEconomyWouldNotReseed_IsRefused(string only)
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, only switch
            {
                "parked" => $"INSERT INTO economy_parked_events (event_id, topic, partition, \"offset\", value, headers, reason, attempts) " +
                            $"VALUES ('{Guid.NewGuid()}', 'run.verified', 0, 1, decode('00', 'hex'), '[]', 'poison', 1)",
                "session" => $"INSERT INTO players (player_id, display_name, account_session, created_at) VALUES ('{Guid.NewGuid()}', 'p', 2, now())",
                "reset" => "INSERT INTO reward_cycle_resets (challenge_id, generation, reset_at, reset_by) VALUES ('boss/boss.lich', 1, now(), 'ops')",
                _ => "INSERT INTO reward_rules (challenge_id, currency, amount, version, effective_from, created_by) " +
                     "VALUES ('boss/boss.lich', 'gems', 10, 1, now(), 'ops')",
            });
        }

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct));

        Assert.True(Rpg.Hosting.Migrations.MigrationRefusal.Is(refused));
        Assert.Equal(EconomyTables.Order(StringComparer.Ordinal), (await TablesAsync(dataSource)).Intersect(EconomyTables));
    }

    /// <summary>A database whose economy tables are empty (a new one, or one never played) needs no marker.</summary>
    [Fact]
    public async Task Migration0023_EmptyEconomyTables_NeedNoMarker()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection,   // the catalog and seeded rules are no one's data: Economy seeds them itself
                $"INSERT INTO players (player_id, display_name, created_at) VALUES ('{Guid.NewGuid()}', 'p', now());" +
                "INSERT INTO cards (card_id, kind, rarity, set_id, catalog_version) VALUES ('c1', 'character', 'common', 'core', 1);" +
                "INSERT INTO reward_rules (challenge_id, currency, amount, version, effective_from, created_by) " +
                "VALUES ('boss/boss.lich', 'gems', 10, 1, now(), 'seed');");
        }

        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);

        Assert.Empty((await TablesAsync(dataSource)).Intersect(EconomyTables));
        Assert.Equal(["0"], await ListAsync(dataSource, "SELECT count(*)::text FROM pg_class WHERE relname = 'economy_copy_marker'"));
    }

    /// <summary>The marker as <c>Rpg.EconomyApi</c>'s copy writes it (its table, then one row); the guard reads only that a row exists.</summary>
    private static async Task MarkCopiedAsync(NpgsqlDataSource dataSource, bool row = true)
    {
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        await ExecuteAsync(connection,
            """
            CREATE TABLE economy_copy_marker (id int PRIMARY KEY CHECK (id = 1), copied_at timestamptz NOT NULL,
              marked_at timestamptz NOT NULL, target_database text NOT NULL, how text NOT NULL)
            """);
        if (row)
        {
            await ExecuteAsync(connection,
                "INSERT INTO economy_copy_marker VALUES (1, now(), now(), 'rpg_economy', 'copy')");
        }
    }

    /// <summary>A database at 0022 holding a player, a run and economy rows: a wallet, a ledger row, a card and its holding.</summary>
    private async Task<(Guid Player, Guid Run)> AtTheCutoverAsync(NpgsqlDataSource dataSource)
    {
        var player = Guid.NewGuid();
        var run = Guid.NewGuid();
        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection,
                $$"""
                  INSERT INTO players (player_id, display_name, account_session, created_at) VALUES ('{{player}}', 'p', 3, now());
                  INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at)
                  VALUES ('{{run}}', '{{player}}', 'r', 'descent', '{warrior}', 'Active', now());
                  INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, played_at, received_at)
                  VALUES ('{{run}}', 1, 0, 'start_run', '{}', 'h', now(), now());
                  INSERT INTO wallets (player_id, gems, dust, account_version) VALUES ('{{player}}', 70, 5, 9);
                  INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key, status)
                  VALUES ('{{player}}', 'gems', 70, 'completion_mark', 'k1', 'released');
                  INSERT INTO cards (card_id, kind, rarity, set_id, catalog_version) VALUES ('c1', 'character', 'common', 'core', 1);
                  INSERT INTO card_holdings (player_id, card_id, acquired_at, source) VALUES ('{{player}}', 'c1', now(), 'pack');
                  """);
        }

        return (player, run);
    }

    /// <summary>
    /// 0023 drops with no CASCADE: something nobody expected that depends on an economy table (here a view) fails the
    /// migration, and its transaction leaves every table in place.
    /// </summary>
    [Fact]
    public async Task Migration0023_AnUnexpectedDependency_FailsIt_AndNothingIsDropped()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await new RunnerBefore(dataSource, Contract).EnsureMigratedAsync(Ct);
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection, "CREATE VIEW gems_by_player AS SELECT player_id, gems FROM wallets");
        }

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct));

        Assert.Equal(PostgresErrorCodes.DependentObjectsStillExist, refused.SqlState);
        Assert.Equal(EconomyTables.Order(StringComparer.Ordinal), (await TablesAsync(dataSource)).Intersect(EconomyTables));
        Assert.Equal(ScriptsBefore(Contract).Select(s => s.Name), await AppliedAsync(dataSource));
    }

    /// <summary>
    /// 0024 (roadmap open issue, after economy-split PR 6): a database at 0023 holding a waiting battle and a voided one loses
    /// <c>dead_lettered_at</c> and <c>dead_letter_reason</c> on both tables, keeps both rows, and the pending index covers
    /// every submitted session.
    /// </summary>
    [Fact]
    public async Task Migration0024_DropsTheBattleDeadLetterColumns_KeepsTheSessions()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await new RunnerBefore(dataSource, "0024").EnsureMigratedAsync(Ct);
        var player = Guid.NewGuid();
        var run = Guid.NewGuid();
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection,
                $$"""
                  INSERT INTO players (player_id, display_name, created_at) VALUES ('{{player}}', 'p', now());
                  INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at)
                  VALUES ('{{run}}', '{{player}}', 'r', 'descent', '{warrior}', 'Active', now());
                  INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, played_at, received_at)
                  VALUES ('{{run}}', 1, 0, 'battle', '{}', 'h', now(), now());
                  INSERT INTO battle_sessions (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status, submitted_at)
                  VALUES ('waiting', '{{run}}', 1, 1, 'r', '{}', '{}', 'Submitted', now());
                  INSERT INTO battle_sessions_voided (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status,
                    submitted_at, attempts, epoch)
                  VALUES ('voided', '{{run}}', 2, 1, 'r', '{}', '{}', 'Submitted', now(), 0, 0);
                  """);
        }

        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);

        Assert.Equal(MigrationRunner.Scripts.Select(s => s.Name), await AppliedAsync(dataSource));
        Assert.Empty(await ListAsync(dataSource,
            "SELECT table_name || '.' || column_name FROM information_schema.columns " +
            "WHERE table_name IN ('battle_sessions', 'battle_sessions_voided') AND column_name LIKE 'dead_letter%'"));
        Assert.Equal(["waiting"], await ListAsync(dataSource, "SELECT battle_id FROM battle_sessions"));
        Assert.Equal(["voided"], await ListAsync(dataSource, "SELECT battle_id FROM battle_sessions_voided"));
        Assert.Equal(["CREATE INDEX battle_sessions_pending ON public.battle_sessions USING btree (submitted_at) WHERE (status = 'Submitted'::text)"],
            await ListAsync(dataSource, "SELECT indexdef FROM pg_indexes WHERE indexname = 'battle_sessions_pending'"));
    }

    /// <summary>0028 (spec read-optimization RS23): only undecided, dead-lettered steps are in the index; normally none.</summary>
    [Fact]
    public async Task Migration0028_IndexesTheDeadLetteredSteps()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);

        Assert.Equal(["CREATE INDEX run_steps_dead ON public.run_steps USING btree (run_id) WHERE ((status = 'Pending'::text) AND (dead_lettered_at IS NOT NULL))"],
            await ListAsync(dataSource, "SELECT indexdef FROM pg_indexes WHERE indexname = 'run_steps_dead'"));
    }

    /// <summary>
    /// 0025 (spec data-retention DR4, DR2): the rows the relay published before delete on confirm go once; a row still waiting and
    /// a dead-lettered one (an open alert, the redrive's input) stay. A published run fact stays while a one-time backfill is not
    /// done (it skips a fact already sent by finding its row) and goes once both are. Runs gain <c>compacted_at</c>.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Migration0025_DeletesThePublishedOutboxRows_KeepsTheRest(bool backfillsDone)
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await new RunnerBefore(dataSource, "0025").EnsureMigratedAsync(Ct);
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection,
                """
                INSERT INTO outbox (id, destination, topic, key, type, payload, published_at, dead_lettered_at) VALUES
                  ('00000000-0000-0000-0000-000000000001', 'kafka', 'run.facts', 'k', 'RunStarted', '{}', now(), NULL),
                  ('00000000-0000-0000-0000-000000000002', 'kafka', 'run.facts', 'k', 'RunStarted', '{}', NULL, NULL),
                  ('00000000-0000-0000-0000-000000000003', 'kafka', 'run.facts', 'k', 'RunStarted', '{}', NULL, now()),
                  ('00000000-0000-0000-0000-000000000004', 'kafka', 'verify.steps', 'k', 'VerifyStepJob', '{}', now(), NULL);
                """);
            if (backfillsDone)
            {
                await ExecuteAsync(connection,
                    "UPDATE fact_backfill SET state = 'done', finished_at = now(); UPDATE final_fact_backfill SET done_at = now()");
            }
        }

        await new RunnerBefore(dataSource, "0026").EnsureMigratedAsync(Ct);   // 0027 deletes the rest (tested on its own)

        Assert.Equal(backfillsDone
                ? ["00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000003"]
                : ["00000000-0000-0000-0000-000000000001", "00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000003"],
            await ListAsync(dataSource, "SELECT id::text FROM outbox ORDER BY id"));
        Assert.Equal(["compacted_at"], await ListAsync(dataSource,
            "SELECT column_name FROM information_schema.columns WHERE table_name = 'runs' AND column_name = 'compacted_at'"));
    }

    /// <summary>
    /// 0027 (spec data-retention deviation 12, user 2026-12-15): the one-time fact backfills are removed. Their tables and the cutover
    /// go, and so do the published rows 0025 kept for them; a row still waiting and a dead-lettered one stay.
    /// </summary>
    [Fact]
    public async Task Migration0027_DropsTheFactBackfills_AndThePublishedRowsKeptForThem()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        await new RunnerBefore(dataSource, "0027").EnsureMigratedAsync(Ct);
        await using (var connection = await dataSource.OpenConnectionAsync(Ct))
        {
            await ExecuteAsync(connection,
                """
                INSERT INTO outbox (id, destination, topic, key, type, payload, published_at, dead_lettered_at) VALUES
                  ('00000000-0000-0000-0000-000000000001', 'kafka', 'run.facts', 'k', 'RunStarted', '{}', now(), NULL),
                  ('00000000-0000-0000-0000-000000000002', 'kafka', 'run.facts', 'k', 'RunStarted', '{}', NULL, NULL),
                  ('00000000-0000-0000-0000-000000000003', 'kafka', 'run.facts', 'k', 'RunStarted', '{}', NULL, now());
                """);
        }

        await new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct);

        Assert.Equal(MigrationRunner.Scripts.Select(s => s.Name), await AppliedAsync(dataSource));
        Assert.Equal(["00000000-0000-0000-0000-000000000002", "00000000-0000-0000-0000-000000000003"],
            await ListAsync(dataSource, "SELECT id::text FROM outbox ORDER BY id"));
        Assert.Empty(await ListAsync(dataSource,
            "SELECT table_name::text FROM information_schema.tables WHERE table_name IN ('fact_backfill', 'final_fact_backfill', 'fact_cutover')"));
    }

    /// <summary>The contract step (spec economy-split E12): the first script that runs without the economy tables.</summary>
    private const string Contract = "0023";

    /// <summary>The tables 0023 drops: Economy's since the PR 4 cutover (section 3.5), with PR 3's consumer tables.</summary>
    private static readonly string[] EconomyTables =
    [
        "account_requests", "card_holdings", "card_ledger", "card_rates", "cards", "catalog_versions", "completion_marks",
        "economy_parked_events", "economy_processed_events", "pack_inventory", "pack_ledger", "pack_openings", "pack_pity",
        "pack_types", "reward_cycle_resets", "reward_rules", "wallet_ledger", "wallets",
    ];

    private static List<(string Name, string Sql)> ScriptsBefore(string name) =>
        MigrationRunner.Scripts.Where(s => string.CompareOrdinal(s.Name, name) < 0).ToList();

    /// <summary>
    /// The Runs runner stopped before a script: the tests of older migrations check their data on the schema those were
    /// written for, through the same runner (one transaction, the record in schema_migrations), before 0023 drops it.
    /// </summary>
    private sealed class RunnerBefore(NpgsqlDataSource dataSource, string before, ILogger? logger = null)
        : Rpg.Hosting.Migrations.EmbeddedMigrationRunner(dataSource, ScriptsBefore(before), MigrationRunner.LockKey,
            logger ?? NullLogger.Instance);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task Migrations_ConcurrentStart_RunOnce()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());

        // Separate runners stand for separate server instances: only the advisory lock keeps them apart.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            new MigrationRunner(dataSource, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(Ct)));

        Assert.Equal(MigrationRunner.Scripts.Select(s => s.Name), await AppliedAsync(dataSource));
    }

    [Fact]
    public void Scripts_AreEmbedded_InNameOrder()
    {
        Assert.Equal("0001_runs.sql", MigrationRunner.Scripts[0].Name);
        Assert.Equal(MigrationRunner.Scripts.Select(s => s.Name).Order(StringComparer.Ordinal),
            MigrationRunner.Scripts.Select(s => s.Name));
    }

    private static async Task<List<string>> AppliedAsync(NpgsqlDataSource dataSource) =>
        await ListAsync(dataSource, "SELECT name FROM schema_migrations ORDER BY name");

    /// <summary>Moved from the API's wallet tests (spec economy-split PR 4b): a test of the Runs database's own migrations.</summary>
    [Fact]
    public async Task Migration0004_BackfillsAJobForEverySessionStillWaitingForAVerdict()
    {
        // A database at 0003 holding a Submitted and a Verified session, then 0004 applied on top of it.
        await using var data = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var scripts = MigrationRunner.Scripts;
        foreach (var script in scripts.Where(s => string.CompareOrdinal(s.Name, "0004") < 0))
        {
            await using var apply = data.CreateCommand(script.Sql);
            await apply.ExecuteNonQueryAsync(Ct);
        }

        var runId = Guid.NewGuid();
        var playerId = Guid.NewGuid();
        await Exec(data, $"INSERT INTO players VALUES ('{playerId}', 'p', now())");
        await Exec(data,
            $"INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at) " +
            $"VALUES ('{runId}', '{playerId}', 'r', 's', '{{a}}', 'Active', now())");
        foreach (var seq in new[] { 1, 2 })
        {
            await Exec(data,
                $"INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, played_at, received_at) " +
                $"VALUES ('{runId}', {seq}, 0, 'battle', '{{}}', 'h', now(), now())");
        }

        await Exec(data,
            $"INSERT INTO battle_sessions (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status, submitted_at) " +
            $"VALUES ('waiting', '{runId}', 1, 1, 'r', '{{}}', '{{}}', 'Submitted', now())");
        await Exec(data,
            $"INSERT INTO battle_sessions (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status, submitted_at, verdict) " +
            $"VALUES ('done', '{runId}', 2, 1, 'r', '{{}}', '{{}}', 'Verified', now(), '{{}}')");

        await using (var apply = data.CreateCommand(scripts.Single(s => s.Name.StartsWith("0004", StringComparison.Ordinal)).Sql))
        {
            await apply.ExecuteNonQueryAsync(Ct);
        }

        await using var read = data.CreateCommand("SELECT key, destination, type FROM outbox");
        await using var reader = await read.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(("waiting", "rabbit", "VerifyBattleJob"), (reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        Assert.False(await reader.ReadAsync(Ct));  // the verified session needs no job
    }

    private static async Task Exec(NpgsqlDataSource data, string sql)
    {
        await using var command = data.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<string>> TablesAsync(NpgsqlDataSource dataSource) =>
        await ListAsync(dataSource,
            "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' ORDER BY table_name");

    private static async Task<List<string>> ListAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add($"{logLevel}: {formatter(state, exception)}");
    }
}
