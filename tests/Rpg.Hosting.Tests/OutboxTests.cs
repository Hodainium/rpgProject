using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Tests.Infrastructure;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec economy-split E14, 6 (PR 1): the shared outbox (writer, store, relay, Kafka sink) on a service's own table and routing.
/// A fact row of several envelopes becomes one message each with the fact headers; a job row becomes the message its
/// builder makes; a row for a topic the routing does not know is dead-lettered; nothing touches a table named <c>outbox</c>.
/// Runs' own outbox suite (API tests) still covers ordering, leases, fencing and Kafka outages.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class OutboxTests(StackFixture stack)
{
    private const string Table = "ledger_outbox";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AServicesOwnTable_IsWrittenLeasedAndPublished_ByItsOwnRouting()
    {
        var prefix = $"o{Guid.NewGuid():N}.";
        await LedgerService.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix, consumerEnabled: false);
        await service.MigrateAsync();
        using var kafka = new LedgerKafka(service.Kafka);
        var options = Options.Create(new OutboxOptions { BackoffBase = TimeSpan.Zero });
        var routing = new KafkaOutboxRouting
        {
            FactTopics = new HashSet<string> { LedgerService.Facts },
            Jobs = new Dictionary<string, Func<OutboxRow, Message<string, byte[]>>>
            {
                [LedgerService.Jobs] = row => row.Type == "Broken" ? throw new FormatException("unreadable") : new Message<string, byte[]>
                {
                    Key = row.Key, Value = Encoding.UTF8.GetBytes(row.PayloadJson),
                    Headers = new Headers { { "message-id", Encoding.UTF8.GetBytes(row.Id.ToString("D")) } },
                },
            },
        };
        var relay = new OutboxRelay(new OutboxStore(service.Data, service.Migrations, Table), [new KafkaOutboxSink(kafka, routing)], options, service.Metrics, TimeProvider.System, NullLogger<OutboxRelay>.Instance);

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var envelopes = JsonSerializer.Serialize(new[] { Envelope(first), Envelope(second) });
        var job = Guid.NewGuid();
        await using (var connection = await service.Data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            var factRow = new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka, LedgerService.Facts, "player-1", "LedgerFact", envelopes);
            Assert.True(await OutboxWriter.InsertAsync(connection, transaction, factRow, Ct, skipIfExists: true, table: Table));
            Assert.False(await OutboxWriter.InsertAsync(connection, transaction, factRow, Ct, skipIfExists: true, table: Table));
            await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(job, OutboxDestination.Kafka, LedgerService.Jobs,
                "job-1", "LedgerJob", """{"n":1}"""), Ct, table: Table);
            await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka,
                "ledger.nowhere", "x", "Lost", "{}"), Ct, table: Table);
            await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka,
                LedgerService.Jobs, "job-2", "Broken", "{}"), Ct, table: Table);
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(4, await relay.RunOnceAsync(Ct));
        Assert.Equal(2, await service.CountAsync($"SELECT count(*) FROM {Table}"));   // the two dead letters; published rows are deleted (DR4)
        Assert.Equal(1, await service.CountAsync(
            $"SELECT count(*) FROM {Table} WHERE dead_lettered_at IS NOT NULL AND dead_letter_reason = 'unknown topic ''ledger.nowhere'''"));
        Assert.Equal(1, await service.CountAsync(   // a builder's own exception is permanent, never retried forever
            $"SELECT count(*) FROM {Table} WHERE dead_letter_reason = 'the job cannot be built: FormatException: unreadable'"));
        Assert.Equal(0, await service.CountAsync("SELECT count(*) FROM pg_tables WHERE tablename = 'outbox'"));

        var facts = LedgerService.ReadAll(stack.KafkaBootstrap, prefix + LedgerService.Facts, 2, TimeSpan.FromSeconds(20));
        Assert.Equal([first, second], facts.OrderBy(f => f.Offset.Value).Select(f => Guid.Parse(Header(f, FactTopics.MessageIdHeader))));
        Assert.All(facts, f =>
        {
            Assert.Equal("player-1", f.Message.Key);
            Assert.Equal("LedgerFact", Header(f, FactTopics.TypeHeader));
        });
        var jobs = LedgerService.ReadAll(stack.KafkaBootstrap, prefix + LedgerService.Jobs, 1, TimeSpan.FromSeconds(20));
        Assert.Equal(job, Guid.Parse(Header(jobs.Single(), "message-id")));
        Assert.Contains(service.Metrics.Published, p => p is ("Lost", "failed"));
    }

    /// <summary>A fact whose topic is gone for good parks (game-analytics F14), whatever the service.</summary>
    [Fact]
    public async Task AMissingFactTopic_ParksTheRow()
    {
        var prefix = $"o{Guid.NewGuid():N}.";
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix, consumerEnabled: false);
        await service.MigrateAsync();
        using var kafka = new LedgerKafka(service.Kafka);
        kafka.Missing.Add(LedgerService.Facts);
        var options = Options.Create(new OutboxOptions());
        var store = new OutboxStore(service.Data, service.Migrations, Table);
        var routing = new KafkaOutboxRouting { FactTopics = new HashSet<string> { LedgerService.Facts } };
        var relay = new OutboxRelay(store, [new KafkaOutboxSink(kafka, routing)], options, service.Metrics, TimeProvider.System, NullLogger<OutboxRelay>.Instance);
        await using (var connection = await service.Data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka,
                LedgerService.Facts, "player-1", "LedgerFact", JsonSerializer.Serialize(Envelope(Guid.NewGuid()))), Ct, table: Table);
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(1, await relay.RunOnceAsync(Ct));
        Assert.Equal(1, await service.CountAsync(
            $"SELECT count(*) FROM {Table} WHERE dead_letter_reason = 'the fact topic ''{LedgerService.Facts}'' is missing'"));
    }

    [Fact]
    public async Task AnOutboxTableThatIsNotPlain_IsRefused()
    {
        await using var connection = new NpgsqlConnection(stack.PostgresConnectionString);
        await Assert.ThrowsAsync<ArgumentException>(() => OutboxWriter.InsertAsync(connection, null!,
            new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka, "t", "k", "T", "{}"), Ct, table: "outbox; --"));
    }

    private static object Envelope(Guid id) => new
    {
        eventId = id, type = "LedgerFact", schemaVersion = 1, occurredAt = DateTimeOffset.UtcNow, payload = new { n = 1 },
    };

    private static string Header(ConsumeResult<string, byte[]> result, string name) =>
        result.Message.Headers.TryGetLastBytes(name, out var bytes) ? Encoding.UTF8.GetString(bytes) : "";
}
