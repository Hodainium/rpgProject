using Testcontainers.Kafka;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>
/// Spec apache-kafka AK4: the one broker definition of the seven Docker test projects (linked into each). The image is the same
/// pinned Apache Kafka as infra/kafka/Dockerfile's FROM (<c>KafkaPinTests</c> checks it), without the metrics agent; KRaft, one
/// node, with compose's settings: auto-create off (a misspelt or deleted topic is an error, never a new one-partition topic), no
/// initial rebalance delay (a lone consumer is assigned at once, F3), and one partition for the internal offsets and
/// transaction topics (a fixture does not create 50 of each on first use).
/// </summary>
public static class TestKafka
{
    public const string Image = "apache/kafka:4.4.0";   // spec apache-kafka AK1, pinned; = infra/kafka/Dockerfile's FROM

    /// <summary>The broker's own port, published to a random host port (its advertised host listener).</summary>
    public const int Port = 9092;

    public static KafkaBuilder Builder() => new KafkaBuilder(Image)
        .WithEnvironment("KAFKA_AUTO_CREATE_TOPICS_ENABLE", "false")
        .WithEnvironment("KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS", "0")
        .WithEnvironment("KAFKA_OFFSETS_TOPIC_NUM_PARTITIONS", "1")
        .WithEnvironment("KAFKA_TRANSACTION_STATE_LOG_NUM_PARTITIONS", "1");

    /// <summary>host:port for clients on the host (the module's own address carries a scheme and a slash).</summary>
    public static string Bootstrap(KafkaContainer kafka) => $"{kafka.Hostname}:{kafka.GetMappedPublicPort(Port)}";
}
