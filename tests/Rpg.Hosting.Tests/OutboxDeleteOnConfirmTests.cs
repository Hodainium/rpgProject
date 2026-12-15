using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rpg.Hosting.Tests.Infrastructure;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec data-retention DR4, 6.1: the shared relay deletes a row once the broker confirmed it, on a service's own table (the
/// ledger's). A row whose publish failed, a dead-lettered row and a row another relay holds stay. The delete is fenced by the lease
/// (F3); a lost delete publishes the row once more with the same id (F3b). Runs' suite covers the same on <c>outbox</c>.
/// </summary>
[Collection(StackCollection.Name)]
public sealed partial class OutboxDeleteOnConfirmTests(StackFixture stack)
{
    private const string Table = "ledger_outbox";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AConfirmedRow_IsDeleted_AndEveryOtherKindStays()
    {
        await using var service = await ServiceAsync();
        var store = new OutboxStore(service.Data, service.Migrations, Table);
        var sink = new Sink { FailKeys = { "down" }, PermanentKeys = { "bad" } };
        var relay = Relay(service, store, sink);
        await InsertAsync(service, "held");
        var held = Assert.Single(await store.LeaseAsync(10, TimeSpan.FromMinutes(5), DateTimeOffset.UtcNow, Ct));   // another relay's
        var confirmed = await InsertAsync(service, "ok");
        await InsertAsync(service, "down");
        await InsertAsync(service, "bad");

        await relay.RunOnceAsync(Ct);

        Assert.Equal([confirmed], sink.Published.Select(r => r.Id));
        Assert.Equal(0, await service.CountAsync($"SELECT count(*) FROM {Table} WHERE key = 'ok'"));
        Assert.Equal(1, await service.CountAsync($"SELECT count(*) FROM {Table} WHERE key = 'down' AND dead_lettered_at IS NULL"));
        Assert.Equal(1, await service.CountAsync($"SELECT count(*) FROM {Table} WHERE key = 'bad' AND dead_lettered_at IS NOT NULL"));
        Assert.Equal(1, await service.CountAsync($"SELECT count(*) FROM {Table} WHERE key = 'held' AND lease_token = '{held.LeaseToken}'"));
        Assert.Equal(0, await service.CountAsync($"SELECT count(*) FROM {Table} WHERE published_at IS NOT NULL"));
    }

    /// <summary>F3: a relay whose lease was taken over deletes nothing; the current holder's delete removes the row.</summary>
    [Fact]
    public async Task TheDelete_IsFencedByTheLease()
    {
        await using var service = await ServiceAsync();
        var store = new OutboxStore(service.Data, service.Migrations, Table);
        await InsertAsync(service, "a");
        var now = DateTimeOffset.UtcNow;
        var stale = Assert.Single(await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now, Ct));
        var current = Assert.Single(await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now.AddSeconds(31), Ct));

        Assert.Equal(0, await store.DeleteConfirmedAsync(stale, Ct));
        Assert.Equal(1, await service.CountAsync($"SELECT count(*) FROM {Table}"));
        Assert.Equal(1, await store.DeleteConfirmedAsync(current, Ct));
        Assert.Equal(0, await service.CountAsync($"SELECT count(*) FROM {Table}"));
    }

    /// <summary>F3b: the broker confirmed, the delete was lost (the process died): once the lease runs out, the same row goes again.</summary>
    [Fact]
    public async Task ALostDelete_PublishesTheRowOnceMore_WithTheSameId()
    {
        await using var service = await ServiceAsync();
        var store = new OutboxStore(service.Data, service.Migrations, Table);
        var sink = new Sink();
        var id = await InsertAsync(service, "a");
        var now = DateTimeOffset.UtcNow;
        var row = Assert.Single(await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now, Ct));
        await sink.PublishAsync(row, Ct);   // confirmed; then the process dies before DeleteConfirmedAsync

        var again = Assert.Single(await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now.AddSeconds(31), Ct));
        await sink.PublishAsync(again, Ct);
        Assert.Equal(1, await store.DeleteConfirmedAsync(again, Ct));

        Assert.Equal([id, id], sink.Published.Select(r => r.Id));   // at-least-once; every consumer drops the second by its id
        Assert.Equal(0, await service.CountAsync($"SELECT count(*) FROM {Table}"));
    }

    /// <summary>
    /// DR4's premise: once published a row is read by nothing, so deleting it changes no reader. Every SQL in the production sources
    /// that reads an outbox table (<c>FROM outbox</c>, <c>economy_outbox</c>, <c>challenge_outbox</c>, the shared store's
    /// <c>{_table}</c>) must require <c>published_at IS NULL</c> in the same statement. Inserts, the relay's fenced updates and
    /// one-time migrations are not reads.
    /// </summary>
    [Fact]
    public void EveryProductionReadOfAnOutbox_RequiresAnUnpublishedRow()
    {
        var src = Path.Combine(RepoRoot(), "src");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                                 && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            foreach (Match statement in Statement().Matches(text))
            {
                var sql = statement.Value;
                if (OutboxRead().IsMatch(sql) && !sql.Contains("published_at IS NULL", StringComparison.Ordinal))
                {
                    var line = text[..statement.Index].Count(c => c == '\n') + 1;
                    offenders.Add($"{Path.GetRelativePath(src, file)}:{line}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Outbox reads without published_at IS NULL:\n" + string.Join("\n", offenders));
    }

    /// <summary>One SQL statement in a C# string: from a SELECT, UPDATE or DELETE to its end (a quote or a semicolon).</summary>
    [GeneratedRegex(@"\b(SELECT|UPDATE|DELETE)\b[^;""]*", RegexOptions.Singleline)]
    private static partial Regex Statement();

    [GeneratedRegex(@"\b(FROM|UPDATE|JOIN)\s+(outbox|economy_outbox|challenge_outbox|\{_table\})\b")]
    private static partial Regex OutboxRead();

    private async Task<LedgerService> ServiceAsync()
    {
        var service = new LedgerService(stack, await stack.NewDatabaseAsync(), $"d{Guid.NewGuid():N}.", consumerEnabled: false);
        await service.MigrateAsync();
        return service;
    }

    private static OutboxRelay Relay(LedgerService service, OutboxStore store, Sink sink) =>
        new(store, [sink], Options.Create(new OutboxOptions { BackoffBase = TimeSpan.FromMinutes(5) }), service.Metrics,
            TimeProvider.System, NullLogger<OutboxRelay>.Instance);

    private static async Task<Guid> InsertAsync(LedgerService service, string key)
    {
        var id = Guid.NewGuid();
        await using var connection = await service.Data.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await OutboxWriter.InsertAsync(connection, transaction,
            new OutboxMessage(id, OutboxDestination.Kafka, LedgerService.Jobs, key, "LedgerJob", "{}"), Ct, table: Table);
        await transaction.CommitAsync(Ct);
        return id;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found");
    }

    private sealed class Sink : IOutboxSink
    {
        private readonly List<OutboxRow> _published = [];

        public string Destination => OutboxDestination.Kafka;

        public HashSet<string> FailKeys { get; } = [];

        public HashSet<string> PermanentKeys { get; } = [];

        public IReadOnlyList<OutboxRow> Published
        {
            get
            {
                lock (_published)
                {
                    return [.. _published];
                }
            }
        }

        public Task PublishAsync(OutboxRow row, CancellationToken ct)
        {
            if (PermanentKeys.Contains(row.Key))
            {
                throw new OutboxPermanentException("cannot be built");
            }

            if (FailKeys.Contains(row.Key))
            {
                throw new InvalidOperationException("the broker is down");
            }

            lock (_published)
            {
                _published.Add(row);
            }

            return Task.CompletedTask;
        }
    }
}
