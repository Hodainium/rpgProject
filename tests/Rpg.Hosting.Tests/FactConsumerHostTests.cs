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
}
