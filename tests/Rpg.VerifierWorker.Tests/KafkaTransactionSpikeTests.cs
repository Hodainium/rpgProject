using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.VerifierWorker.Tests.Infrastructure;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec economy-split E6, the spike that comes first in PR 2 (run then on Redpanda v26.2.7; since spec apache-kafka F1 on the
/// pinned Apache Kafka of <see cref="Rpg.GameServerApi.Tests.Infrastructure.TestKafka"/>), with Confluent.Kafka (2.16.0):
/// a consume → produce transaction carries the input offset (<c>SendOffsetsToTransaction</c> with the consumer's group
/// metadata) and commits or aborts it with the output; a <c>read_committed</c> reader never sees an aborted or open output; a
/// producer whose <c>transactional.id</c> was taken over is refused; offsets sent with a consumer's metadata from before a
/// rebalance (a zombie of an older generation) are refused. Raw clients only: this proves the platform, not our code.
/// </summary>
[Collection(StackCollection.Name)]
public class KafkaTransactionSpikeTests(Stack stack)
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task OffsetsCommitWithTheTransaction_AndAbortWithIt()
    {
        var (input, output, group) = await TopicsAsync();
        await ProduceAsync(input, "a");
        await ProduceAsync(input, "b");

        using var consumer = Consumer(group);
        consumer.Subscribe(input);
        var first = ConsumeOne(consumer);
        using var producer = Transactional("spike-" + Guid.NewGuid().ToString("N"));

        // Aborted: neither the output nor the offset.
        producer.BeginTransaction();
        await producer.ProduceAsync(output, new Message<string, string> { Key = "k", Value = "aborted" }, TestContext.Current.CancellationToken);
        producer.SendOffsetsToTransaction([new TopicPartitionOffset(first.TopicPartition, first.Offset + 1)],
            consumer.ConsumerGroupMetadata, Wait);
        producer.AbortTransaction(Wait);
        Assert.Equal(Offset.Unset, Committed(consumer, first.TopicPartition));
        Assert.Empty(ReadCommitted(output, expect: 0));

        // Committed: both.
        producer.BeginTransaction();
        await producer.ProduceAsync(output, new Message<string, string> { Key = "k", Value = "committed" }, TestContext.Current.CancellationToken);
        producer.SendOffsetsToTransaction([new TopicPartitionOffset(first.TopicPartition, first.Offset + 1)],
            consumer.ConsumerGroupMetadata, Wait);
        producer.CommitTransaction(Wait);
        Assert.Equal(first.Offset + 1, Committed(consumer, first.TopicPartition));
        Assert.Equal(["committed"], ReadCommitted(output, expect: 1));
        consumer.Close();
    }

    [Fact]
    public async Task AnOpenTransaction_IsInvisible_AndANewProducerWithItsIdAbortsIt_AndFencesTheOld()
    {
        var (input, output, group) = await TopicsAsync();
        await ProduceAsync(input, "job");
        var id = "spike-" + Guid.NewGuid().ToString("N");

        using var consumer = Consumer(group);
        consumer.Subscribe(input);
        var job = ConsumeOne(consumer);
        var zombie = Transactional(id);
        zombie.BeginTransaction();
        await zombie.ProduceAsync(output, new Message<string, string> { Key = "k", Value = "from the crashed worker" }, TestContext.Current.CancellationToken);
        zombie.Flush(Wait);
        // The worker "dies" here: no commit, no abort.
        Assert.Empty(ReadCommitted(output, expect: 0, wait: TimeSpan.FromSeconds(2)));

        using var restarted = Transactional(id);   // InitTransactions fences the old epoch and aborts its open transaction
        restarted.BeginTransaction();
        await restarted.ProduceAsync(output, new Message<string, string> { Key = "k", Value = "from the restart" }, TestContext.Current.CancellationToken);
        restarted.SendOffsetsToTransaction([new TopicPartitionOffset(job.TopicPartition, job.Offset + 1)],
            consumer.ConsumerGroupMetadata, Wait);
        restarted.CommitTransaction(Wait);
        Assert.Equal(["from the restart"], ReadCommitted(output, expect: 1));

        var fenced = Assert.ThrowsAny<KafkaException>(() => zombie.CommitTransaction(Wait));
        Assert.True(fenced.Error.IsFatal || fenced.Error.Code is ErrorCode.Local_Fenced or ErrorCode.ProducerFenced
            or ErrorCode.InvalidProducerEpoch, $"expected a fenced producer, got {fenced.Error.Code}: {fenced.Error.Reason}");
        zombie.Dispose();
        consumer.Close();
    }

    [Fact]
    public async Task OffsetsSentWithMetadataFromBeforeARebalance_AreRefused()
    {
        var (input, output, group) = await TopicsAsync(partitions: 2);
        await ProduceAsync(input, "job");

        using var old = Consumer(group);
        old.Subscribe(input);
        var job = ConsumeOne(old);
        var staleMetadata = old.ConsumerGroupMetadata;
        old.Close();   // leaves: the group moves to a new generation when the next member joins

        using var next = Consumer(group);
        next.Subscribe(input);
        var again = ConsumeOne(next);   // the new owner reads the same job (nothing was committed)
        Assert.Equal(job.Offset, again.Offset);

        using var zombie = Transactional("spike-" + Guid.NewGuid().ToString("N"));
        zombie.BeginTransaction();
        await zombie.ProduceAsync(output, new Message<string, string> { Key = "k", Value = "zombie" }, TestContext.Current.CancellationToken);
        var refused = Record.Exception(() =>
        {
            zombie.SendOffsetsToTransaction([new TopicPartitionOffset(job.TopicPartition, job.Offset + 1)], staleMetadata, Wait);
            zombie.CommitTransaction(Wait);
        });
        Assert.IsAssignableFrom<KafkaException>(refused);
        Assert.Empty(ReadCommitted(output, expect: 0, wait: TimeSpan.FromSeconds(2)));
        Assert.Equal(Offset.Unset, Committed(next, job.TopicPartition));
        next.Close();
    }

    private async Task<(string Input, string Output, string Group)> TopicsAsync(int partitions = 1)
    {
        var stem = "spike" + Guid.NewGuid().ToString("N")[..8];
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = stack.KafkaBootstrap }).Build();
        await admin.CreateTopicsAsync([
            new TopicSpecification { Name = stem + ".in", NumPartitions = partitions, ReplicationFactor = 1 },
            new TopicSpecification { Name = stem + ".out", NumPartitions = 1, ReplicationFactor = 1 },
        ]);
        return (stem + ".in", stem + ".out", stem + ".group");
    }

    private async Task ProduceAsync(string topic, string value)
    {
        using var producer = new ProducerBuilder<string, string>(new ProducerConfig { BootstrapServers = stack.KafkaBootstrap }).Build();
        await producer.ProduceAsync(topic, new Message<string, string> { Key = "k", Value = value }, TestContext.Current.CancellationToken);
    }

    private IConsumer<string, string> Consumer(string group) => new ConsumerBuilder<string, string>(new ConsumerConfig
    {
        BootstrapServers = stack.KafkaBootstrap, GroupId = group, EnableAutoCommit = false, AutoOffsetReset = AutoOffsetReset.Earliest,
        IsolationLevel = IsolationLevel.ReadCommitted, PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
        SessionTimeoutMs = 6000,
    }).Build();

    private IProducer<string, string> Transactional(string id)
    {
        var producer = new ProducerBuilder<string, string>(new ProducerConfig
        {
            BootstrapServers = stack.KafkaBootstrap, TransactionalId = id, EnableIdempotence = true, Acks = Acks.All,
            TransactionTimeoutMs = 30000,
        }).Build();
        producer.InitTransactions(Wait);
        return producer;
    }

    private static ConsumeResult<string, string> ConsumeOne(IConsumer<string, string> consumer)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(200)) is { Message: not null } result)
            {
                return result;
            }
        }

        throw new TimeoutException("no message");
    }

    private static Offset Committed(IConsumer<string, string> consumer, TopicPartition tp) =>
        consumer.Committed([tp], Wait).Single().Offset;

    private List<string> ReadCommitted(string topic, int expect, TimeSpan? wait = null)
    {
        using var reader = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = stack.KafkaBootstrap, GroupId = "reader-" + Guid.NewGuid().ToString("N"), EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest, IsolationLevel = IsolationLevel.ReadCommitted,
        }).Build();
        reader.Subscribe(topic);
        var values = new List<string>();
        var deadline = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(4));
        while (DateTime.UtcNow < deadline && (expect == 0 || values.Count < expect))
        {
            if (reader.Consume(TimeSpan.FromMilliseconds(200)) is { Message: not null } result)
            {
                values.Add(result.Message.Value);
            }
        }

        reader.Close();
        return values;
    }
}
