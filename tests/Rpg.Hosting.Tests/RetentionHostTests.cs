using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Hosting.Tests.Infrastructure;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec data-retention DR11, 6.1: the shared retention job on a dummy table (<c>retained</c>, in the ledger service's database):
/// batches until a short one, the lease between replicas (F1), a crash mid-batch (F2), the pass budget (F10), the dry run (DR13),
/// the backlog gauge, and <c>SKIP LOCKED</c> leaving a row another transaction holds.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class RetentionHostTests(StackFixture stack)
{
    private const string Rule = "retained_rows";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);

    [Fact]
    public async Task APass_DeletesEveryDueRowInBatches_KeepsTheYoungOnes_AndReportsItsBacklog()
    {
        var (service, host) = await SeededAsync(old: 1_250, young: 10, new RetentionOptions { BatchSize = 500, BatchPause = TimeSpan.Zero });
        await using var _ = service;

        var report = await host.RunPassAsync(Ct);

        Assert.Equal(1_250, report.Count(Rule, RetentionResults.Deleted));
        Assert.Empty(report.Failed);
        Assert.Equal(10, await service.CountAsync("SELECT count(*) FROM retained"));
        Assert.Equal(0, RetentionMetrics.LastBacklog(host.Settings.Service, Rule));
        Assert.True(RetentionMetrics.LastTableSize(host.Settings.Service, "retained") > 0);
    }

    /// <summary>F10: the budget ends the pass after the batch that spent it; the rest is the backlog, done next pass.</summary>
    [Fact]
    public async Task ThePassBudget_StopsThePass_AndTheRestIsTheBacklog()
    {
        var (service, host) = await SeededAsync(old: 300, young: 0,
            new RetentionOptions { BatchSize = 100, BatchPause = TimeSpan.Zero, PassBudget = TimeSpan.Zero });
        await using var _ = service;

        var report = await host.RunPassAsync(Ct);

        Assert.Equal(100, report.Count(Rule, RetentionResults.Deleted));
        Assert.Equal(200, RetentionMetrics.LastBacklog(host.Settings.Service, Rule));
        Assert.Equal(200, await service.CountAsync("SELECT count(*) FROM retained"));
    }

    /// <summary>DR13: a dry run counts what it would delete and changes nothing.</summary>
    [Fact]
    public async Task ADryRun_CountsAndChangesNothing()
    {
        var (service, host) = await SeededAsync(old: 40, young: 5, new RetentionOptions { DryRun = true });
        await using var _ = service;

        var report = await host.RunPassAsync(Ct);

        Assert.Equal(40, report.Count(Rule, RetentionResults.WouldDelete));
        Assert.Equal(0, report.Count(Rule, RetentionResults.Deleted));
        Assert.Equal(45, await service.CountAsync("SELECT count(*) FROM retained"));
        Assert.Equal(40, RetentionMetrics.LastBacklog(host.Settings.Service, Rule));
    }

    /// <summary>F1: while another replica holds the rule's lease, this one skips it; once released, it runs.</summary>
    [Fact]
    public async Task ARuleAnotherReplicaHolds_IsSkipped_ThenRunsOnceReleased()
    {
        var (service, host) = await SeededAsync(old: 20, young: 0, new RetentionOptions());
        await using var _ = service;

        await using (var other = await service.Data.OpenConnectionAsync(Ct))
        await using (var transaction = await other.BeginTransactionAsync(Ct))
        {
            await using var lease = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", other, transaction);
            lease.Parameters.Add(new NpgsqlParameter { Value = "retention:" + Rule });
            await lease.ExecuteNonQueryAsync(Ct);

            var held = await host.RunPassAsync(Ct);
            Assert.Equal(1, held.Count(Rule, RetentionResults.Leased));
            Assert.Equal(20, await service.CountAsync("SELECT count(*) FROM retained"));
        }

        Assert.Equal(20, (await host.RunPassAsync(Ct)).Count(Rule, RetentionResults.Deleted));
    }

    /// <summary>Spec 2.1: <c>SKIP LOCKED</c>: a row a player's transaction holds is left for a later pass, the others go.</summary>
    [Fact]
    public async Task ARowAnotherTransactionHolds_IsLeftForTheNextPass()
    {
        var (service, host) = await SeededAsync(old: 10, young: 0, new RetentionOptions());
        await using var _ = service;

        await using (var other = await service.Data.OpenConnectionAsync(Ct))
        await using (var transaction = await other.BeginTransactionAsync(Ct))
        {
            await using var hold = new NpgsqlCommand("SELECT id FROM retained WHERE id = 1 FOR UPDATE", other, transaction);
            await hold.ExecuteNonQueryAsync(Ct);

            Assert.Equal(9, (await host.RunPassAsync(Ct)).Count(Rule, RetentionResults.Deleted));
            Assert.Equal(1, await service.CountAsync("SELECT count(*) FROM retained WHERE id = 1"));
        }

        Assert.Equal(1, (await host.RunPassAsync(Ct)).Count(Rule, RetentionResults.Deleted));
        Assert.Equal(0, await service.CountAsync("SELECT count(*) FROM retained"));
    }

    /// <summary>F2: a batch that fails after its delete rolls back whole; the rule is reported failed and the next pass does it.</summary>
    [Fact]
    public async Task ACrashMidBatch_RollsBack_AndTheNextPassResumes()
    {
        var crash = true;
        var (service, host) = await SeededAsync(old: 30, young: 0, new RetentionOptions(), inner => inner with
        {
            RunBatch = async (context, ct) =>
            {
                var deleted = await inner.RunBatch(context, ct);
                return crash ? throw new InvalidOperationException("the process died mid-batch") : deleted;
            },
        });
        await using var _ = service;

        var failed = await host.RunPassAsync(Ct);
        Assert.Equal([Rule], failed.Failed);
        Assert.Equal(30, await service.CountAsync("SELECT count(*) FROM retained"));

        crash = false;
        Assert.Equal(30, (await host.RunPassAsync(Ct)).Count(Rule, RetentionResults.Deleted));
    }

    /// <summary>A ledger database with <c>retained</c>: <paramref name="old"/> rows past the keep and <paramref name="young"/> within it.</summary>
    private async Task<(LedgerService Service, RetentionHost Host)> SeededAsync(int old, int young, RetentionOptions options,
        Func<RetentionRule, RetentionRule>? wrap = null)
    {
        var service = new LedgerService(stack, await stack.NewDatabaseAsync(), $"r{Guid.NewGuid():N}.", consumerEnabled: false);
        await service.MigrateAsync();
        await using (var create = service.Data.CreateCommand("CREATE TABLE retained (id int PRIMARY KEY, at timestamptz NOT NULL)"))
        {
            await create.ExecuteNonQueryAsync(Ct);
        }

        await using (var command = service.Data.CreateCommand(
            """
            INSERT INTO retained
            SELECT i, CASE WHEN i <= $1 THEN now() - interval '2 days' ELSE now() END FROM generate_series(1, $1 + $2) AS i
            """))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = old });
            command.Parameters.Add(new NpgsqlParameter { Value = young });
            await command.ExecuteNonQueryAsync(Ct);
        }

        var rule = RetentionRules.DeleteOlderThan(Rule, "retained", "at", () => Keep);
        var settings = new RetentionSettings
        {
            Service = "ledger-" + Guid.NewGuid().ToString("N")[..8],   // the gauges are static: one series per test
            DataSource = service.Data,
            Migrations = service.Migrations,
            Rules = [wrap?.Invoke(rule) ?? rule],
            MeasuredTables = ["retained"],
        };
        return (service, new RetentionHost(settings, new FixedOptions<RetentionOptions>(options), TimeProvider.System,
            NullLogger<RetentionHost>.Instance));
    }

    private sealed class FixedOptions<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
