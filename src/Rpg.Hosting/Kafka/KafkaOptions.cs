using Confluent.Kafka;

namespace Rpg.Hosting.Kafka;

/// <summary>
/// Configuration section <c>Kafka</c> (spec kafka-jobs 3), read by every service that talks to Kafka (moved here from
/// Rpg.Verification by spec economy-split E14). The partition counts are the ones Runs creates its topics with.
/// </summary>
public sealed class KafkaOptions
{
    public const string Section = "Kafka";

    public string BootstrapServers { get; set; } = "127.0.0.1:19092";

    /// <summary>Put before every topic and group name (e2e and tests isolate on it); empty in a real deployment.</summary>
    public string TopicPrefix { get; set; } = "";

    /// <summary>The partition count <c>verify.steps</c> is created with (K2). The topic's own count is the truth afterwards.</summary>
    public int Partitions { get; set; } = 64;

    /// <summary>The partition count of each retry topic and the dead-letter topic.</summary>
    public int RetryPartitions { get; set; } = 8;

    /// <summary>The partition count of <c>verify.verdicts</c> (spec economy-split 3.7): keyed by run id.</summary>
    public int VerdictPartitions { get; set; } = 16;

    /// <summary>1 locally (one broker); a production setting would be 3 with min.insync.replicas=2.</summary>
    public short ReplicationFactor { get; set; } = 1;

    /// <summary>librdkafka's default; never reached by the worker's poll loop (K3). Tests lower it (F5).</summary>
    public int MaxPollIntervalMs { get; set; } = 300000;

    /// <summary>The partition count of each fact topic (spec game-analytics G3): keyed by player id.</summary>
    public int FactPartitions { get; set; } = 12;

    /// <summary>
    /// Null or empty: a fact topic is created plain. Set: tiered, its facts this long on the broker's disk and then in S3 only (spec
    /// tiered-storage TS6). Kept forever either way: no setting makes a fact expire. Needs a broker with tiered storage; never applied to
    /// a topic that exists.
    /// </summary>
    public TimeSpan? FactLocalRetention
    {
        get;
        set => field = value is not { } retention || retention > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Kafka:FactLocalRetention must be positive; leave it empty for plain topics");
    }

    /// <summary>The partition count of <c>analytics.dlq</c>.</summary>
    public int FactDeadLetterPartitions { get; set; } = 4;

    /// <summary>How long a crashed member's partitions wait before they move (K7).</summary>
    public int SessionTimeoutMs { get; set; } = 10000;

    public string Topic(string name) => TopicPrefix + name;

    public string Group(string name) => TopicPrefix + name;
}

/// <summary>
/// The client settings every service uses (spec kafka-jobs 3; shared since spec economy-split E14): the idempotent producer
/// with <c>acks=all</c>, the manually committed cooperative consumer, the admin client.
/// </summary>
public static class KafkaClients
{
    /// <summary>The producer partitioner named explicitly: the Java client's default (<c>VerifyKafka.Partition</c> mirrors it).</summary>
    public const Partitioner KeyPartitioner = Partitioner.Murmur2Random;

    public static ProducerConfig Producer(KafkaOptions options, string clientId) => new()
    {
        BootstrapServers = options.BootstrapServers,
        ClientId = clientId,
        Acks = Acks.All,
        EnableIdempotence = true,
        MessageTimeoutMs = 10000,   // fits the relay's publish timeout instead of librdkafka's 300 s default
        LingerMs = 0,   // the relay sends one job and awaits its confirm: there is never a second to batch (user, 2026-11-29)
        CompressionType = CompressionType.None,   // jobs are about 200 bytes
        Partitioner = KeyPartitioner,
    };

    /// <summary>
    /// A consumer of one group. <paramref name="instanceId"/> set = static membership (the main consumer, K7); null =
    /// dynamic (the retry consumer, K4). Manual commits only (K6).
    /// </summary>
    public static ConsumerConfig Consumer(KafkaOptions options, string group, string? instanceId, string clientId) => new()
    {
        BootstrapServers = options.BootstrapServers,
        ClientId = clientId,
        GroupId = options.Group(group),
        GroupInstanceId = instanceId,
        EnableAutoCommit = false,
        EnableAutoOffsetStore = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,   // F21: an expired group offset rereads, never skips; topic-ids TI5 needs it too
        PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
        MaxPollIntervalMs = options.MaxPollIntervalMs,
        SessionTimeoutMs = options.SessionTimeoutMs,
        HeartbeatIntervalMs = Math.Max(1000, options.SessionTimeoutMs / 3),
        FetchMinBytes = 1,          // the broker answers as soon as one job exists (5.3: fair against RabbitMQ's push)
        FetchWaitMaxMs = 100,
        // Spec economy-split E6: the workers produce in transactions; an aborted or open one is never read. librdkafka's
        // default too, pinned here so no consumer of these topics can drift to read_uncommitted.
        IsolationLevel = IsolationLevel.ReadCommitted,
    };

    /// <summary>
    /// Spec economy-split E6: a transactional producer (consume → produce with the input offset in the transaction).
    /// <paramref name="transactionalId"/> is unprefixed: one per worker process, so a restart with the same id fences the old
    /// one (zombie fencing) and aborts what it left open. Idempotent, <c>acks=all</c>, as <see cref="Producer"/>.
    /// </summary>
    public static ProducerConfig TransactionalProducer(KafkaOptions options, string transactionalId, string clientId)
    {
        var config = Producer(options, clientId);
        config.TransactionalId = options.Group(transactionalId);
        config.TransactionTimeoutMs = 60000;   // librdkafka's default, stated: an open transaction older than this is aborted
        return config;
    }

    public static AdminClientConfig Admin(KafkaOptions options) => new() { BootstrapServers = options.BootstrapServers };
}
