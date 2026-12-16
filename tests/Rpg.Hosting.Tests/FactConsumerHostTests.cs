using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Tests.Infrastructure;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec economy-split E14, 6 (PR 1): the shared fact consumer (spec game-analytics G8's loop) behaves the same for a handler
/// that is not analytics': batches over several topics and partitions, redelivery as duplicates, poison parked into the
/// service's own table and dead-letter topic with the partition moving on, the redrive, and a database that is down pausing
/// without parking. The analytics suite still runs the same loop against the projector.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class FactConsumerHostTests(StackFixture stack)
{
    private static string NewPrefix() => $"h{Guid.NewGuid():N}.";

    [Fact]
    public async Task Batches_OverTwoTopics_AreHandledOnce_AndAReplayIsAllDuplicates()
    {
        var prefix = NewPrefix();
        await LedgerService.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        var facts = Enumerable.Range(0, 120).Select(i => LedgerService.Message(Guid.NewGuid(), $"k{i % 7}", $"v{i}")).ToList();
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, facts.Take(80));
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Other, facts.Skip(80));

        var database = await stack.NewDatabaseAsync();
        await using (var service = new LedgerService(stack, database, prefix))
        {
            await service.MigrateAsync();
            await service.StartAsync();
            await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 120, "all 120 are stored");
            Assert.Equal(120, service.Metrics.Count(FactResults.Processed));
            Assert.Equal(80, await service.CountAsync($"SELECT count(*) FROM ledger WHERE topic = '{LedgerService.Facts}'"));
            Assert.Contains(service.Metrics.Batches, size => size > 1);
        }

        // A second group (offset 0 again) into the same database: every message is a duplicate, nothing is stored twice.
        await using var again = new LedgerService(stack, database, prefix, group: "ledger-again");
        await again.StartAsync();
        await Eventually.TrueAsync(() => Task.FromResult(again.Metrics.Count(FactResults.Duplicate) == 120), "all 120 are duplicates");
        Assert.Equal(120, await again.CountAsync("SELECT count(*) FROM ledger"));
    }

    [Fact]
    public async Task Poison_ParksInTheServicesOwnTable_ThePartitionMovesOn_AndTheRedriveHandlesWhatItCan()
    {
        var prefix = NewPrefix();
        await LedgerService.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix);
        await service.MigrateAsync();
        var stubborn = Guid.NewGuid();
        var attempts = 0;
        service.Handler.FailureHook = message =>
        {
            if (message.MessageId != stubborn)
            {
                return null;
            }

            Interlocked.Increment(ref attempts);
            return new PostgresException("forced", "ERROR", "ERROR", "23505");
        };

        // One key: one partition, so "moves on" is about the messages after the poison in the same partition.
        var messages = new List<Confluent.Kafka.Message<byte[], byte[]>>();
        for (var i = 0; i < 10; i++)
        {
            messages.Add(LedgerService.Message(Guid.NewGuid(), "one", $"v{i}"));
        }

        messages.Insert(3, LedgerService.Message(Guid.NewGuid(), "one", "poison"));
        messages.Insert(6, LedgerService.Message(stubborn, "one", "stubborn"));
        await service.StartAsync();
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, messages);

        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger_parked") == 2
                                               && await service.CountAsync("SELECT count(*) FROM ledger") == 10,
            "both poison messages are parked and the other ten stored");
        Assert.True(Volatile.Read(ref attempts) >= 3);   // its batch, then MaxAttempts on its own
        Assert.Equal(4, await service.CountAsync(
            "SELECT sum(attempts) FROM ledger_parked"));   // PoisonFactException at once (1), the 23505 after three attempts (3)
        var dead = LedgerService.ReadAll(stack.KafkaBootstrap, prefix + LedgerService.DeadLetter, 2, TimeSpan.FromSeconds(20));
        Assert.Equal(2, dead.Count);
        Assert.All(dead, d => Assert.True(d.Message.Headers.TryGetLastBytes(FactTopics.ReasonHeader, out _)));

        // The cause is gone: the redrive handles it, the poison stays parked with one more attempt. Its after-commit work fails:
        // best effort, so the row still counts as redriven and the run goes on.
        service.Handler.FailureHook = null;
        service.Handler.AfterCommitThrows = true;
        var redrive = await service.Services.GetRequiredService<FactRedrive<LedgerHandler>>()
            .RunAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal(new FactRedriveResult(1, 1), redrive);
        Assert.Equal(11, await service.CountAsync("SELECT count(*) FROM ledger"));
        Assert.Equal(2, await service.CountAsync("SELECT attempts FROM ledger_parked"));
        Assert.Equal(1, Volatile.Read(ref service.Handler.AfterCommits));
        Assert.Equal(1, Interlocked.Read(ref service.Metrics.Parked));
    }

    [Fact]
    public async Task ADownDatabase_PausesAndHolds_ParksNothing_ThenHandlesEverything()
    {
        var prefix = NewPrefix();
        await LedgerService.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix);
        await service.MigrateAsync();
        var down = 1;
        var failures = 0;
        service.Handler.FailureHook = _ =>
        {
            if (Volatile.Read(ref down) == 1)
            {
                Interlocked.Increment(ref failures);
                return new NpgsqlException("the database is down", new SocketException());
            }

            return null;
        };
        await service.StartAsync();
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts,
            Enumerable.Range(0, 30).Select(i => LedgerService.Message(Guid.NewGuid(), $"k{i % 5}", $"v{i}")));

        await Eventually.TrueAsync(() => Task.FromResult(service.Consumer.Paused && Volatile.Read(ref failures) >= 3),
            "the consumer holds the batch and has retried it");
        Assert.Equal(0, await service.CountAsync("SELECT count(*) FROM ledger_parked"));
        Assert.Equal(0, await service.CountAsync("SELECT count(*) FROM ledger"));

        Volatile.Write(ref down, 0);
        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 30, "all 30 are stored");
        await Eventually.TrueAsync(() => Task.FromResult(!service.Consumer.Paused), "the consumer resumes");
        Assert.Equal(0, await service.CountAsync("SELECT count(*) FROM ledger_parked"));
    }

    [Fact]
    public void ATableNameThatIsNotPlain_IsRefused()
    {
        Assert.Equal("ledger_parked", SqlName.Checked("ledger_parked"));
        Assert.Equal("\"order\"", SqlName.Quoted("order"));
        Assert.Throws<ArgumentException>(() => SqlName.Checked("parked; DROP TABLE x"));
        Assert.Throws<ArgumentException>(() => SqlName.Checked("Parked"));
        Assert.Throws<ArgumentException>(() => SqlName.Checked("parked\n"));
    }

    // ---- Spec data-retention DR6: the watermark ----------------------------------------------------------------------------

    /// <summary>
    /// A fact at a made-up position; its partition's end is 1,000 unless given (a live consumer always reads one), its topic id
    /// <see cref="TopicId"/> (spec topic-ids: the host stamps every message).
    /// </summary>
    private static FactMessage Fact(LedgerService service, int partition, long offset, string value, long? end = 1_000) =>
        new(service.Prefix + LedgerService.Facts, LedgerService.Facts, partition, offset, null, System.Text.Encoding.UTF8.GetBytes(value),
            [new(FactTopics.MessageIdHeader, System.Text.Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("D")))])
        {
            HighWatermark = end,
            TopicId = TopicId,
        };

    private const string TopicId = "AAAAAAAAAAAAAAAAAAAAAQ";

    private static Task<long> AppliedAsync(LedgerService service) => service.CountAsync("SELECT sum(applied) FROM ledger_effects");

    /// <summary>
    /// DR6: the watermark is written in the handler's transaction: a batch that fails leaves it (and its effects) as they were, and a
    /// message at or below it is skipped as a duplicate even once its receipt (here the ledger row) is gone.
    /// </summary>
    [Fact]
    public async Task TheWatermark_IsWrittenInTheHandlersTransaction_AndSkipsWhatItCovers_WithoutTheReceipts()
    {
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), NewPrefix(), consumerEnabled: false,
            watermark: true);
        await service.MigrateAsync();
        var ct = TestContext.Current.CancellationToken;
        List<FactMessage> first = [Fact(service, 0, 0, "a"), Fact(service, 0, 1, "b"), Fact(service, 1, 0, "c")];

        Assert.Equal([FactResults.Processed, FactResults.Processed, FactResults.Processed],
            await service.Handler.HandleBatchAsync(first, service.Watermark, ct));
        Assert.Equal(1, await service.CountAsync(
            "SELECT applied_offset FROM ledger_consumer_offsets WHERE group_name = 'ledger' AND partition = 0"));

        service.Handler.FailureHook = m => m.Offset == 3 ? new InvalidOperationException("the database went away") : null;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.Handler.HandleBatchAsync([Fact(service, 0, 2, "d"), Fact(service, 0, 3, "e")], service.Watermark, ct));
        Assert.Equal(1, await service.CountAsync(
            "SELECT applied_offset FROM ledger_consumer_offsets WHERE group_name = 'ledger' AND partition = 0"));
        Assert.Equal(3, await AppliedAsync(service));

        service.Handler.FailureHook = null;
        await service.CountAsync("WITH gone AS (DELETE FROM ledger RETURNING 1) SELECT count(*) FROM gone");   // the receipts are purged (DR5)
        var again = await service.Handler.HandleBatchAsync([.. first, Fact(service, 0, 2, "d")], service.Watermark, ct);

        Assert.Equal([FactResults.Duplicate, FactResults.Duplicate, FactResults.Duplicate, FactResults.Processed], again);
        Assert.Equal(4, await AppliedAsync(service));
    }

    /// <summary>
    /// F5 (acceptance 1, 2): the group is reset to the topic's start after the receipts were purged: every message comes again and
    /// every one is skipped by the watermark; the effects are unchanged.
    /// </summary>
    [Fact]
    public async Task AGroupResetToEarliest_AfterThePurge_ChangesNothing()
    {
        var prefix = NewPrefix();
        await LedgerService.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        var facts = Enumerable.Range(0, 30).Select(i => LedgerService.Message(Guid.NewGuid(), $"k{i % 5}", $"v{i}")).ToList();
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts, facts);
        var database = await stack.NewDatabaseAsync();
        var group = "ledger-" + Guid.NewGuid().ToString("N")[..8];

        await using (var service = new LedgerService(stack, database, prefix, group, watermark: true))
        {
            await service.MigrateAsync();
            await service.StartAsync();
            await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger") == 30, "all 30 are applied");
        }

        await using (var data = Npgsql.NpgsqlDataSource.Create(database))
        await using (var purge = data.CreateCommand("DELETE FROM ledger"))
        {
            await purge.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);   // DR5: the receipts are gone
        }

        using (var admin = new Confluent.Kafka.AdminClientBuilder(new Confluent.Kafka.AdminClientConfig
               {
                   BootstrapServers = stack.KafkaBootstrap,
               }).Build())
        {
            await Eventually.TrueAsync(async () =>
            {
                try
                {
                    // The host prefixes its group like its topics. No committed offsets: the group starts at the earliest (F21).
                    await admin.DeleteGroupsAsync([prefix + group]);
                    return true;
                }
                catch (Confluent.Kafka.Admin.DeleteGroupsException)
                {
                    return false;   // the old member has not left yet
                }
            }, "the group is deleted");
        }

        await using var reset = new LedgerService(stack, database, prefix, group, watermark: true);
        await reset.StartAsync();
        await Eventually.TrueAsync(() => Task.FromResult(reset.Metrics.Count(FactResults.Duplicate) == 30), "all 30 are duplicates");
        Assert.Equal(0, reset.Metrics.Count(FactResults.Processed));
        Assert.Equal(30, await AppliedAsync(reset));
        Assert.Equal(0, await reset.CountAsync("SELECT count(*) FROM ledger"));
    }

    /// <summary>F12: a watermark at or past the partition's end (the topic was recreated): reported, the message processed, the watermark reset.</summary>
    [Fact]
    public async Task AWatermarkPastThePartitionsEnd_IsAGap_AndTheMessageIsProcessed()
    {
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), NewPrefix(), consumerEnabled: false,
            watermark: true);
        await service.MigrateAsync();
        await service.CountAsync(
            $"""
             WITH w AS (INSERT INTO ledger_consumer_offsets VALUES ('ledger', '{service.Prefix}{LedgerService.Facts}', 0, 5000, now())
                        RETURNING 1)
             SELECT count(*) FROM w
             """);

        var results = await service.Handler.HandleBatchAsync([Fact(service, 0, 0, "a", end: 2), Fact(service, 0, 1, "b", end: 2)],
            service.Watermark, TestContext.Current.CancellationToken);

        Assert.Equal([FactResults.Processed, FactResults.Processed], results);
        Assert.Equal(1, service.Metrics.Count(FactResults.WatermarkGap));   // once per partition, not per message
        Assert.Equal(1, await service.CountAsync("SELECT applied_offset FROM ledger_consumer_offsets WHERE partition = 0"));
    }

    /// <summary>
    /// F12 (review): with the partition's end unknown (neither librdkafka nor the broker said) a message at or below the watermark is
    /// processed, not skipped: a skip could lose its effect for good, a duplicate is still caught by its receipt. Not a gap.
    /// </summary>
    [Fact]
    public async Task WithThePartitionsEndUnknown_AMessageUnderTheWatermark_IsProcessed()
    {
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), NewPrefix(), consumerEnabled: false,
            watermark: true);
        await service.MigrateAsync();
        await service.CountAsync(
            $"""
             WITH w AS (INSERT INTO ledger_consumer_offsets VALUES ('ledger', '{service.Prefix}{LedgerService.Facts}', 0, 5, now())
                        RETURNING 1)
             SELECT count(*) FROM w
             """);

        var results = await service.Handler.HandleBatchAsync([Fact(service, 0, 3, "a", end: null), Fact(service, 0, 4, "b")],
            service.Watermark, TestContext.Current.CancellationToken);

        Assert.Equal([FactResults.Processed, FactResults.Duplicate], results);   // the second's end is known: skipped as usual
        Assert.Equal(0, service.Metrics.Count(FactResults.WatermarkGap));
        Assert.Equal(1, service.Metrics.Count(FactResults.WatermarkUnknown));   // seen: processed without the check
        Assert.Equal(1L, await AppliedAsync(service));
    }

    /// <summary>F6: a parked fact redriven after the purge applies once: the redrive deletes its parked row in its transaction.</summary>
    [Fact]
    public async Task ARedriveAfterThePurge_AppliesOnce()
    {
        var prefix = NewPrefix();
        await LedgerService.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        await using var service = new LedgerService(stack, await stack.NewDatabaseAsync(), prefix, watermark: true);
        await service.MigrateAsync();
        var stuck = Guid.NewGuid();
        service.Handler.FailureHook = m => m.MessageId == stuck ? new PoisonFactException("not yet") : null;
        await service.StartAsync();
        await LedgerService.ProduceAsync(stack.KafkaBootstrap, prefix, LedgerService.Facts,
            [LedgerService.Message(Guid.NewGuid(), "one", "a"), LedgerService.Message(stuck, "one", "b"), LedgerService.Message(Guid.NewGuid(), "one", "c")]);
        await Eventually.TrueAsync(async () => await service.CountAsync("SELECT count(*) FROM ledger_parked") == 1
                                               && await service.CountAsync("SELECT count(*) FROM ledger") == 2, "b is parked, a and c applied");
        await service.CountAsync("WITH gone AS (DELETE FROM ledger RETURNING 1) SELECT count(*) FROM gone");   // DR5

        service.Handler.FailureHook = null;
        var redrive = service.Services.GetRequiredService<FactRedrive<LedgerHandler>>();
        var first = await redrive.RunAsync(null, TestContext.Current.CancellationToken);
        var second = await redrive.RunAsync(null, TestContext.Current.CancellationToken);

        Assert.Equal((1, 0), (first.Redriven, second.Redriven));
        Assert.Equal(3, await AppliedAsync(service));   // a and c once each (behind the watermark), b once by the redrive
    }
}
