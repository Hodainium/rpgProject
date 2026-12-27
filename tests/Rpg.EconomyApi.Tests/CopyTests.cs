using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Rpg.Economy.Cards;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.EconomyApi.Tests.Infrastructure.EconomyFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split E12, 2.6, F23 (PR 4a): the one-time copy from the Runs database. The source is built by the API's own
/// migration scripts (read from the repository, so the copy is tested against the schema Runs really has) and filled through the
/// shared card store over its <c>players</c> table, as the monolith does.
/// </summary>
[Collection(StackCollection.Name)]
public class CopyTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("the repository root (Rpg.slnx) was not found");
    }

    /// <summary>
    /// A database with Runs' schema as the cutover found it: the API's migrations in order, as its runner applies them, up to
    /// <paramref name="before"/> (default the contract step 0023, PR 6, which drops the tables the copy reads).
    /// </summary>
    private async Task<NpgsqlDataSource> RunsDatabaseAsync(string before = "0023")
    {
        // Persist Security Info: the copy is handed runs.ConnectionString, which must keep the password.
        var source = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(await stack.NewDatabaseAsync()) { PersistSecurityInfo = true }.ConnectionString);
        foreach (var script in Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Rpg.GameServerApi", "Migrations"), "*.sql")
                     .Order(StringComparer.Ordinal).Where(f => string.CompareOrdinal(Path.GetFileName(f), before) < 0))
        {
            await using var connection = await source.OpenConnectionAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);   // as the runner: one transaction a script
            await using (var command = new NpgsqlCommand(await File.ReadAllTextAsync(script, Ct), connection, transaction))
            {
                await command.ExecuteNonQueryAsync(Ct);
            }

            await transaction.CommitAsync(Ct);
        }

        return source;
    }

    private static async Task ExecAsync(NpgsqlDataSource data, string sql, params object[] values)
    {
        await using var command = data.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> CountAsync(NpgsqlDataSource data, string sql, params object[] values)
    {
        await using var command = data.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
    }

    /// <summary>Two players with packs bought and opened, a reward, a pending row (0021's), a processed fact and an Active run.</summary>
    private static async Task<(Guid Playing, Guid Idle, Guid RunId)> FillAsync(NpgsqlDataSource runs)
    {
        // Today's store fills the old database, and it raises a revision that never existed there (spec read-optimization 2.4).
        await ExecAsync(runs, "CREATE TABLE IF NOT EXISTS catalog_revision (id int PRIMARY KEY, revision bigint NOT NULL)");
        var store = new CardStore(runs);
        var now = DateTimeOffset.UtcNow;
        await store.SeedCatalogAsync(Catalog(), now, Ct);
        await store.SeedEconomyAsync(EconomySeed(), 100_000, 100_000, now, Ct);
        var (playing, idle) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var player in new[] { playing, idle })
        {
            var session = (await store.StartSessionAsync(player, "p", now, Ct)).Session;
            await ExecAsync(runs, "INSERT INTO wallets (player_id, gems, dust) VALUES ($1, 500, 0) ON CONFLICT (player_id) DO UPDATE SET gems = 500", player);
            var version = await CountAsync(runs, "SELECT account_version FROM wallets WHERE player_id = $1", player);
            Assert.Null((await store.BuyPacksAsync(player, "p", StarterPack, 2, 10, Guid.NewGuid(), new AccountFence(session, version), now, Ct)).Problem);
            version = await CountAsync(runs, "SELECT account_version FROM wallets WHERE player_id = $1", player);
            Assert.Null((await store.OpenPackAsync(player, "p", StarterPack, Guid.NewGuid(), new AccountFence(session, version), now, Ct)).Problem);
        }

        await ExecAsync(runs,
            """
            INSERT INTO reward_rules (challenge_id, currency, amount, version, effective_from, created_by)
            VALUES ('boss/boss.lich', 'gems', 10, 1, '2020-01-01T00:00:00Z', 'test');
            """);
        await ExecAsync(runs,
            "INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key, status) VALUES ($1, 'gems', 10, 'reward', 'b1', 'k-released', 'released')",
            idle);
        await ExecAsync(runs,
            "INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key, status) VALUES ($1, 'gems', 7, 'reward', 'b2', 'k-pending', 'pending')",
            idle);
        await ExecAsync(runs, "INSERT INTO economy_processed_events (event_id, group_name) VALUES ($1, 'rpg-economy-runs')", Guid.NewGuid());
        var runId = Guid.NewGuid();
        await ExecAsync(runs,
            """
            INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at, card_pool, unlocked_characters)
            VALUES ($1, $2, 'r', 'run.the_descent', ARRAY['hero.a'], 'Active', now() - interval '5 minutes', '["item.core1"]', '["hero.a"]')
            """, runId, playing);
        await ExecAsync(runs,
            "INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at, ended_at) VALUES ($1, $2, 'r', 'run.the_descent', ARRAY['hero.a'], 'Won', now() - interval '1 day', now())",
            Guid.NewGuid(), idle);
        return (playing, idle, runId);
    }

    /// <summary>Every row, the money's sums and the run locks copied; pending rows left out; the ids continue after the copied ones.</summary>
    [Fact]
    public async Task Copy_CopiesEverything_ChecksTheSums_AndLocksRunsInProgress()
    {
        await using var runs = await RunsDatabaseAsync();
        var (playing, idle, runId) = await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var source = runs.ConnectionString;

        var report = await CopyCommand.RunAsync(source, factory.Data, factory.Services.GetRequiredService<EconomyMigrations>(),
            TimeProvider.System, NullLogger.Instance, Ct);

        foreach (var table in new[] { "cards", "card_rates", "pack_types", "wallets", "card_holdings", "card_ledger", "pack_inventory",
                     "pack_ledger", "pack_openings", "pack_pity", "account_requests", "reward_rules", "economy_processed_events" })
        {
            Assert.Equal(await CountAsync(runs, $"SELECT count(*) FROM {table}"), await factory.ScalarAsync<long>($"SELECT count(*) FROM {table}"));
        }

        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM accounts"));
        Assert.Equal(await CountAsync(runs, "SELECT count(*) FROM wallet_ledger WHERE status <> 'pending'"),
            await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE idempotency_key = 'k-pending'"));
        Assert.Equal(await CountAsync(runs, "SELECT sum(gems) FROM wallets"), report.Gems);
        Assert.Equal(1, report.RunLocks);
        Assert.Equal(runId, await factory.ScalarAsync<Guid>("SELECT run_id FROM run_locks WHERE player_id = $1 AND ended_at IS NULL AND started_seen_at IS NOT NULL", playing));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1", idle));
        Assert.True(await factory.ScalarAsync<bool>("SELECT source_counts IS NOT NULL FROM economy_cutover WHERE id = 1"));
        // PR 6: the copy confirms itself in the Runs database, so Runs' migration 0023 may drop the tables.
        Assert.Equal(1L, await CountAsync(runs,
            "SELECT count(*) FROM economy_copy_marker WHERE how = 'copy' AND target_database = $1",
            new NpgsqlConnectionStringBuilder(factory.Data.ConnectionString).Database!));

        // The identities continue after the copied rows: Economy's next ledger row is not a duplicate key.
        var max = await factory.ScalarAsync<long>("SELECT max(id) FROM wallet_ledger");
        await factory.ExecuteAsync(
            "INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key) VALUES ($1, 'gems', 1, 'test', 'k-next')", idle);
        Assert.True(await factory.ScalarAsync<long>("SELECT id FROM wallet_ledger WHERE idempotency_key = 'k-next'") > max);
    }

    /// <summary>F23: the copy run twice, or onto a target Economy already seeded, is refused and writes nothing.</summary>
    [Fact]
    public async Task Copy_RefusesNonEmpty()
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var migrations = factory.Services.GetRequiredService<EconomyMigrations>();
        await CopyCommand.RunAsync(runs.ConnectionString, factory.Data, migrations, TimeProvider.System, NullLogger.Instance, Ct);
        var ledger = await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger");

        await Assert.ThrowsAsync<CopyRefusedException>(() =>
            CopyCommand.RunAsync(runs.ConnectionString, factory.Data, migrations, TimeProvider.System, NullLogger.Instance, Ct));
        Assert.Equal(ledger, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));

        await using var seeded = await EconomyFactory.CreateAsync(stack);
        await SeedAsync(seeded);
        await Assert.ThrowsAsync<CopyRefusedException>(() => CopyCommand.RunAsync(runs.ConnectionString, seeded.Data,
            seeded.Services.GetRequiredService<EconomyMigrations>(), TimeProvider.System, NullLogger.Instance, Ct));
        Assert.Equal(0L, await seeded.ScalarAsync<long>("SELECT count(*) FROM accounts"));
    }

    /// <summary>Parked run facts in Runs would be lost between the two consumers: the copy waits until they are redriven.</summary>
    [Fact]
    public async Task Copy_RefusesWhileRunsHasParkedFacts()
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await ExecAsync(runs,
            "INSERT INTO economy_parked_events (event_id, topic, partition, \"offset\", value, headers, reason, attempts) VALUES ($1, 'run.verified', 0, 1, decode('00', 'hex'), '[]', 'poison', 1)",
            Guid.NewGuid());
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var refused = await Assert.ThrowsAsync<CopyRefusedException>(() => CopyCommand.RunAsync(runs.ConnectionString, factory.Data,
            factory.Services.GetRequiredService<EconomyMigrations>(), TimeProvider.System, NullLogger.Instance, Ct));

        Assert.Contains("parked", refused.Message);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM accounts"));
    }

    /// <summary>
    /// After the contract step (spec economy-split PR 6, Runs' migration 0023) the source has no economy tables: the copy is
    /// refused with its reason and writes nothing.
    /// </summary>
    [Fact]
    public async Task Copy_RefusesASourcePastTheContractStep()
    {
        await using var runs = await RunsDatabaseAsync(before: "9999");
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var refused = await Assert.ThrowsAsync<CopyRefusedException>(() => CopyCommand.RunAsync(runs.ConnectionString, factory.Data,
            factory.Services.GetRequiredService<EconomyMigrations>(), TimeProvider.System, NullLogger.Instance, Ct));

        Assert.Contains("0023", refused.Message);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM accounts"));
    }

    /// <summary>
    /// The marker as the copy really writes it (<see cref="CopyCommand.MarkerDdl"/>) satisfies Runs' real 0023 guard: after the
    /// copy, the contract step applies on the source and drops its economy tables (the API suite's guard tests write their
    /// own marker; this one keeps the two from drifting).
    /// </summary>
    [Fact]
    public async Task AfterTheCopy_RunsContractStep_Applies()
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await CopyCommand.RunAsync(runs.ConnectionString, factory.Data, factory.Services.GetRequiredService<EconomyMigrations>(),
            TimeProvider.System, NullLogger.Instance, Ct);

        var contract = Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Rpg.GameServerApi", "Migrations"), "0023_*.sql").Single();
        await ExecAsync(runs, await File.ReadAllTextAsync(contract, Ct));

        Assert.Equal(0L, await CountAsync(runs, "SELECT count(*) FROM pg_class WHERE relname IN ('wallets', 'card_holdings', 'wallet_ledger')"));
        Assert.Equal(1L, await CountAsync(runs, "SELECT count(*) FROM economy_copy_marker WHERE how = 'copy'"));
    }

    // ---- --mark-copied (PR 6): a copy made at the 4b cutover, before the marker existed -----------------------------

    /// <summary>A Runs database copied into Economy as at the 4b cutover: the copy ran, and its marker did not exist yet.</summary>
    private async Task<(NpgsqlDataSource Runs, EconomyFactory Economy, Guid Playing, Guid Idle)> CopiedBeforeTheMarkerAsync()
    {
        var runs = await RunsDatabaseAsync();
        var (playing, idle, _) = await FillAsync(runs);
        var factory = await EconomyFactory.CreateAsync(stack);
        await CopyCommand.RunAsync(runs.ConnectionString, factory.Data, factory.Services.GetRequiredService<EconomyMigrations>(),
            TimeProvider.System, NullLogger.Instance, Ct);
        await ExecAsync(runs, "DROP TABLE economy_copy_marker");
        return (runs, factory, playing, idle);
    }

    private static Task<CopyReport> MarkAsync(NpgsqlDataSource runs, EconomyFactory factory) =>
        CopyCommand.MarkCopiedAsync(runs.ConnectionString, factory.Data, TimeProvider.System, NullLogger.Instance, Ct);

    private static async Task<long> MarkersAsync(NpgsqlDataSource runs) =>
        await CountAsync(runs, "SELECT count(*) FROM pg_class WHERE relname = 'economy_copy_marker'") == 0
            ? 0
            : await CountAsync(runs, "SELECT count(*) FROM economy_copy_marker WHERE how = 'mark_copied'");

    /// <summary>The Runs database still matches what was copied: the marker is written. New players since do not count.</summary>
    [Fact]
    public async Task MarkCopied_AnUnchangedDatabase_IsMarked_NewPlayersDoNotCount()
    {
        var (runs, factory, _, _) = await CopiedBeforeTheMarkerAsync();
        await using var _r = runs;
        await using var _f = factory;
        await ExecAsync(runs, "INSERT INTO players (player_id, display_name, created_at) VALUES ($1, 'later', now())", Guid.NewGuid());

        await MarkAsync(runs, factory);

        Assert.Equal(1L, await MarkersAsync(runs));
        var copiedAt = await factory.ScalarAsync<DateTime>("SELECT copied_at FROM economy_cutover WHERE id = 1");
        Assert.Equal(1L, await CountAsync(runs, "SELECT count(*) FROM economy_copy_marker WHERE copied_at = $1", copiedAt));   // Economy's record
    }

    /// <summary>Economy has no copy recorded: nothing to confirm.</summary>
    [Fact]
    public async Task MarkCopied_WithoutACopyInEconomy_IsRefused()
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var refused = await Assert.ThrowsAsync<CopyRefusedException>(() => MarkAsync(runs, factory));

        Assert.Contains("economy_cutover", refused.Message);
        Assert.Equal(0L, await MarkersAsync(runs));
    }

    /// <summary>A ledger row written in Runs after the copy would be lost by the drop: refused, with the difference named.</summary>
    [Fact]
    public async Task MarkCopied_ARowAddedAfterTheCopy_IsRefused()
    {
        var (runs, factory, _, idle) = await CopiedBeforeTheMarkerAsync();
        await using var _r = runs;
        await using var _f = factory;
        await ExecAsync(runs,
            "INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key, status) VALUES ($1, 'gems', 5, 'reward', 'b9', 'k-late', 'released')",
            idle);

        var refused = await Assert.ThrowsAsync<CopyRefusedException>(() => MarkAsync(runs, factory));

        Assert.Contains("wallet_ledger: ", refused.Message);
        Assert.Contains("sum of ledger delta", refused.Message);
        Assert.Equal(0L, await MarkersAsync(runs));
    }

    /// <summary>The same row counts, but a wallet's gems changed after the copy: the sums catch it.</summary>
    [Fact]
    public async Task MarkCopied_AChangedBalance_WithTheSameCounts_IsRefused()
    {
        var (runs, factory, playing, _) = await CopiedBeforeTheMarkerAsync();
        await using var _r = runs;
        await using var _f = factory;
        await ExecAsync(runs, "UPDATE wallets SET gems = gems + 1 WHERE player_id = $1", playing);

        var refused = await Assert.ThrowsAsync<CopyRefusedException>(() => MarkAsync(runs, factory));

        Assert.Contains("sum of gems", refused.Message);
        Assert.DoesNotContain("wallets: ", refused.Message);
        Assert.Equal(0L, await MarkersAsync(runs));
    }

    // ---- --mark-discarded (PR 6, user 2026-12-07): an operator throws the economy data away instead of copying it ---------

    private static Task<CopyReport> DiscardAsync(NpgsqlDataSource runs, EconomyFactory factory, string? confirm) =>
        CopyCommand.MarkDiscardedAsync(runs.ConnectionString, confirm, factory.Data, TimeProvider.System, NullLogger.Instance, Ct);

    private static string NameOf(NpgsqlDataSource data) => new NpgsqlConnectionStringBuilder(data.ConnectionString).Database!;

    /// <summary>Confirmed with the Runs database's own name: the marker (discarded, no target) lets the real 0023 drop the tables.</summary>
    [Fact]
    public async Task MarkDiscarded_Confirmed_IsMarked_AndTheContractStepApplies()
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var discarded = await DiscardAsync(runs, factory, NameOf(runs));

        Assert.Equal(await CountAsync(runs, "SELECT sum(gems) FROM wallets"), discarded.Gems);
        Assert.Equal(1L, await CountAsync(runs, "SELECT count(*) FROM economy_copy_marker WHERE how = 'discarded' AND target_database IS NULL"));
        var contract = Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Rpg.GameServerApi", "Migrations"), "0023_*.sql").Single();
        await ExecAsync(runs, await File.ReadAllTextAsync(contract, Ct));
        Assert.Equal(0L, await CountAsync(runs, "SELECT count(*) FROM pg_class WHERE relname = 'wallets'"));
    }

    /// <summary>A dev database left behind before Runs' 0021 (no economy_processed_events) can be discarded too.</summary>
    [Fact]
    public async Task MarkDiscarded_AnOldDatabase_IsMarked()
    {
        await using var runs = await RunsDatabaseAsync(before: "0016");
        var player = Guid.NewGuid();
        await ExecAsync(runs, "INSERT INTO players (player_id, display_name, created_at) VALUES ($1, 'p', now())", player);
        await ExecAsync(runs, "INSERT INTO wallets (player_id, gems, dust) VALUES ($1, 40, 3)", player);
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var discarded = await DiscardAsync(runs, factory, NameOf(runs));

        Assert.Equal(40L, discarded.Gems);
        Assert.False(discarded.Rows.ContainsKey("economy_processed_events"));
        Assert.Equal(1L, await CountAsync(runs, "SELECT count(*) FROM economy_copy_marker WHERE how = 'discarded'"));
    }

    /// <summary>
    /// A source role that does not own Runs' tables (here one that can only read) could neither lock them nor leave a marker
    /// the API reads: the copy and the marker commands refuse it before writing anything, in Economy or in Runs.
    /// </summary>
    [Fact]
    public async Task ARoleThatDoesNotOwnRunsTables_IsRefused_BeforeAnythingIsWritten()
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var role = $"reader_{Guid.NewGuid():N}";
        await ExecAsync(runs, $"CREATE ROLE {role} LOGIN PASSWORD 'pw'; GRANT USAGE, CREATE ON SCHEMA public TO {role}; " +
                              $"GRANT SELECT ON ALL TABLES IN SCHEMA public TO {role}");
        var reader = new NpgsqlConnectionStringBuilder(runs.ConnectionString) { Username = role, Password = "pw" }.ConnectionString;

        var copy = await Assert.ThrowsAsync<CopyRefusedException>(() => CopyCommand.RunAsync(reader, factory.Data,
            factory.Services.GetRequiredService<EconomyMigrations>(), TimeProvider.System, NullLogger.Instance, Ct));
        var discard = await Assert.ThrowsAsync<CopyRefusedException>(() =>
            CopyCommand.MarkDiscardedAsync(reader, NameOf(runs), factory.Data, TimeProvider.System, NullLogger.Instance, Ct));

        Assert.Contains("own", copy.Message);
        Assert.Contains("own", discard.Message);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM accounts"));
        Assert.Equal(0L, await CountAsync(runs, "SELECT count(*) FROM pg_class WHERE relname = 'economy_copy_marker'"));
    }

    /// <summary>No confirmation, or another database's name: refused, nothing written.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("rpg_db")]
    public async Task MarkDiscarded_WithoutItsNameConfirmed_IsRefused(string? confirm)
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var refused = await Assert.ThrowsAsync<CopyRefusedException>(() => DiscardAsync(runs, factory, confirm));

        Assert.Contains(CopyCommand.DiscardConfirmArgument, refused.Message);
        Assert.Equal(0L, await CountAsync(runs, "SELECT count(*) FROM pg_class WHERE relname = 'economy_copy_marker'"));
    }

    /// <summary>Economy records a copy: discarding is the wrong tool (it is --mark-copied's), refused.</summary>
    [Fact]
    public async Task MarkDiscarded_WhenEconomyHoldsACopy_IsRefused()
    {
        var (runs, factory, _, _) = await CopiedBeforeTheMarkerAsync();
        await using var _r = runs;
        await using var _f = factory;

        var refused = await Assert.ThrowsAsync<CopyRefusedException>(() => DiscardAsync(runs, factory, NameOf(runs)));

        Assert.Contains(CopyCommand.MarkArgument, refused.Message);
        Assert.Equal(0L, await CountAsync(runs, "SELECT count(*) FROM pg_class WHERE relname = 'economy_copy_marker'"));
    }

    /// <summary>A marker already there is kept as it was, never overwritten (here the copy's, then --mark-copied).</summary>
    [Fact]
    public async Task AnExistingMarker_IsKept()
    {
        await using var runs = await RunsDatabaseAsync();
        await FillAsync(runs);
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await CopyCommand.RunAsync(runs.ConnectionString, factory.Data, factory.Services.GetRequiredService<EconomyMigrations>(),
            TimeProvider.System, NullLogger.Instance, Ct);

        await MarkAsync(runs, factory);

        Assert.Equal(1L, await CountAsync(runs, "SELECT count(*) FROM economy_copy_marker WHERE how = 'copy'"));
    }
}
