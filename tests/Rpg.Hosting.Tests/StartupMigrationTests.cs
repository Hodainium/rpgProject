using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Rpg.Hosting.Migrations;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec economy-split PR 6: a migration's deliberate refusal (SQLSTATE <see cref="MigrationRefusal.SqlState"/>, as Runs' 0023
/// guard raises it) stops the service at startup instead of retrying forever; any other failure is still retried, as before.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class StartupMigrationTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class OneScript(NpgsqlDataSource dataSource, string sql)
        : EmbeddedMigrationRunner(dataSource, [("0001_test.sql", sql)], 0x7465737400000001, NullLogger.Instance);

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void StopApplication() => Stopped.TrySetResult();
    }

    [Fact]
    public async Task ARefusal_StopsTheService()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var runner = new OneScript(dataSource,
            $"DO $$ BEGIN RAISE EXCEPTION USING ERRCODE = '{MigrationRefusal.SqlState}', MESSAGE = 'refused', HINT = 'do x'; END $$;");
        var lifetime = new Lifetime();
        var exitCode = Environment.ExitCode;
        using var service = new StartupMigration<OneScript>(runner, NullLogger<StartupMigration<OneScript>>.Instance, lifetime);

        try
        {
            await service.StartAsync(Ct);
            await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Equal(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = exitCode;   // the test process's own
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnyOtherFailure_IsRetried_NotStopped()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        var runner = new OneScript(dataSource, "SELECT * FROM a_table_that_does_not_exist");
        var lifetime = new Lifetime();
        using var service = new StartupMigration<OneScript>(runner, NullLogger<StartupMigration<OneScript>>.Instance, lifetime);

        await service.StartAsync(Ct);
        var stopped = await Task.WhenAny(lifetime.Stopped.Task, Task.Delay(TimeSpan.FromSeconds(7), Ct));
        await service.StopAsync(CancellationToken.None);

        Assert.NotSame(lifetime.Stopped.Task, stopped);   // still retrying after the first 5 s retry
    }

    /// <summary>A script that needs longer than the connection's own command timeout (a view over a long history) still applies.</summary>
    [Fact]
    public async Task ASlowScript_OutlivesTheConnectionsTimeout()
    {
        await using var dataSource = NpgsqlDataSource.Create(await stack.NewDatabaseAsync() + ";Command Timeout=1");
        await new OneScript(dataSource, "SELECT pg_sleep(2.5); CREATE TABLE slow (id int)").EnsureMigratedAsync(Ct);

        await using var command = dataSource.CreateCommand("SELECT count(*) FROM slow");
        Assert.Equal(0L, await command.ExecuteScalarAsync(Ct));
    }
}
