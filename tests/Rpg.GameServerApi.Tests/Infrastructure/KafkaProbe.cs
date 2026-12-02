using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Verification;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>One job message as a test sees it.</summary>
public sealed record JobMessage(VerifyStepJob? Job, string Key, int Partition, long Offset, int Attempt, string? MessageId,
    string? TraceParent, Headers Headers);

/// <summary>
/// Looks at the job topics from outside (spec kafka-jobs 6), on one factory's topic prefix. Reads with a group of its own
/// (never the verifier's), from the beginning, so a test sees everything produced to its topics.
/// </summary>
public sealed class KafkaProbe : IDisposable
{
    private readonly string _bootstrap;
    private readonly string _prefix;
    private readonly IAdminClient _admin;
    private readonly IProducer<string, byte[]> _producer;

    public KafkaProbe(string bootstrap, string prefix)
    {
        _bootstrap = bootstrap;
        _prefix = prefix;
        _admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        _producer = new ProducerBuilder<string, byte[]>(new ProducerConfig
        {
            BootstrapServers = bootstrap, Acks = Acks.All, EnableIdempotence = true, Partitioner = VerifyKafka.KeyPartitioner,
        }).Build();
    }

    public static KafkaProbe For(ApiFactory factory) => new(factory.KafkaBootstrap, factory.TopicPrefix);

    public string Topic(string name) => _prefix + name;

    public KafkaOptions Options(int partitions = 4, int retryPartitions = 2) => new()
    {
        BootstrapServers = _bootstrap, TopicPrefix = _prefix, Partitions = partitions, RetryPartitions = retryPartitions,
    };

    public IAdminClient Admin => _admin;

    /// <summary>Every message on <paramref name="topic"/> (unprefixed) within a short wait: returns once some arrived and the topic is quiet.</summary>
    public List<JobMessage> Read(string topic = VerifyTopics.Steps, TimeSpan? wait = null, int atLeast = 1)
    {
        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = _bootstrap, GroupId = "probe-" + Guid.NewGuid().ToString("N"), EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
        }).Build();
        consumer.Subscribe(Topic(topic));
        var messages = new List<JobMessage>();
        var deadline = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(10));
        var quietSince = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(200));
            if (result?.Message is null)
            {
                if (messages.Count >= atLeast && DateTime.UtcNow - quietSince > TimeSpan.FromSeconds(1))
                {
                    break;
                }

                continue;
            }

            quietSince = DateTime.UtcNow;
            var headers = result.Message.Headers ?? [];
            messages.Add(new JobMessage(VerifyKafka.ParseStepJob(result.Message.Value), result.Message.Key, result.Partition.Value,
                result.Offset.Value, VerifyKafka.Attempt(headers), VerifyKafka.Header(headers, VerifyTopics.MessageIdHeader),
                VerifyKafka.Header(headers, VerifyTopics.TraceParentHeader), headers));
        }

        consumer.Close();
        return messages;
    }

    /// <summary>The partitions of <paramref name="topic"/> (unprefixed), 0 when it does not exist.</summary>
    public int Partitions(string topic)
    {
        var metadata = _admin.GetMetadata(Topic(topic), TimeSpan.FromSeconds(5));
        var found = metadata.Topics.SingleOrDefault();
        return found is null || found.Error.Code != ErrorCode.NoError ? 0 : found.Partitions.Count;
    }

    public async Task<DeliveryResult<string, byte[]>> ProduceAsync(string topic, string key, byte[] value, Headers? headers = null,
        int? partition = null)
    {
        var message = new Message<string, byte[]> { Key = key, Value = value, Headers = headers ?? [] };
        return partition is { } p
            ? await _producer.ProduceAsync(new TopicPartition(Topic(topic), new Partition(p)), message)
            : await _producer.ProduceAsync(Topic(topic), message);
    }

    public async Task CreateTopicAsync(string topic, int partitions)
    {
        await _admin.CreateTopicsAsync([new TopicSpecification { Name = Topic(topic), NumPartitions = partitions, ReplicationFactor = 1 }]);
    }

    public async Task DeleteTopicsAsync(params string[] topics) =>
        await _admin.DeleteTopicsAsync(topics.Select(Topic));

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? limit = null)
    {
        var deadline = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting for {what}");
            await Task.Delay(100);
        }
    }

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
        _admin.Dispose();
    }
}
