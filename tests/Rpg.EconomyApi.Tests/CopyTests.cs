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

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("the repository root (Rpg.slnx) was not found");
    }

    /// <summary>A database with Runs' schema: the API's migrations in order, as its runner applies them.</summary>
    private async Task<NpgsqlDataSource> RunsDatabaseAsync()
    {
        // Persist Security Info: the copy is handed runs.ConnectionString, which must keep the password.
        var source = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(await stack.NewDatabaseAsync()) { PersistSecurityInfo = true }.ConnectionString);
        foreach (var script in Directory.GetFiles(Path.Combine(RepoRoot(), "src", "Rpg.GameServerApi", "Migrations"), "*.sql")
                     .Order(StringComparer.Ordinal))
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
}
