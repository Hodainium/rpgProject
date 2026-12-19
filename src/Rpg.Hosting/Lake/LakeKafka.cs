using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Hosting.Facts;

namespace Rpg.Hosting.Lake;

/// <summary>What the check and the restore ask of Kafka's admin API.</summary>
internal static class LakeKafka
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Every topic asked for: its id and partition count, or its error (a topic that does not exist has one).</summary>
    public static async Task<Dictionary<string, (string Id, int Partitions, Error? Error)>> DescribeAsync(IAdminClient admin, IReadOnlyList<string> topics)
    {
        List<TopicDescription> descriptions;
        try
        {
            descriptions = (await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames(topics),
                new DescribeTopicsOptions { RequestTimeout = Timeout })).TopicDescriptions;
        }
        catch (DescribeTopicsException e)   // thrown when any one topic has an error; the others are still described
        {
            descriptions = e.Results.TopicDescriptions;
        }

        return descriptions.ToDictionary(t => t.Name, t => t.Error.IsError
            ? ("", 0, t.Error)
            : (KafkaFactTopicIds.Format(t.TopicId), t.Partitions.Count, (Error?)null), StringComparer.Ordinal);
    }

    public static async Task<Dictionary<TopicPartition, long>> OffsetsAsync(IAdminClient admin, IReadOnlyCollection<TopicPartition> partitions,
        OffsetSpec spec) => partitions.Count == 0
        ? []
        : (await admin.ListOffsetsAsync(partitions.Select(p => new TopicPartitionOffsetSpec { TopicPartition = p, OffsetSpec = spec }),
            new ListOffsetsOptions { RequestTimeout = Timeout })).ResultInfos
        .ToDictionary(r => r.TopicPartitionOffsetError.TopicPartition, r => r.TopicPartitionOffsetError.Offset.Value);
}
