using Confluent.Kafka;
using Confluent.Kafka.Admin;

namespace Rpg.GameServerApi.Infrastructure;

/// <summary>One partition as a group sees it: the oldest kept offset, the end, and the group's committed offset (-1 = none).</summary>
public readonly record struct PartitionOffsets(long Earliest, long End, long Committed)
{
    /// <summary>
    /// Messages the group has not finished: end minus <c>max(committed, earliest)</c>. A group with no commit starts at the
    /// oldest kept message (<c>auto.offset.reset=earliest</c>), and a commit retention has passed counts from the oldest too.
    /// </summary>
    public long Work => Math.Max(0, End - Math.Max(Committed, Earliest));
}

/// <summary>
/// Reads end and earliest offsets with the admin client and the group's committed offsets with an unsubscribed consumer
/// (spec kafka-jobs K9, 4.1; see <see cref="KafkaConnection.Committed"/> for why not the admin client).
/// </summary>
public static class KafkaOffsets
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    /// <summary>Every partition of <paramref name="topic"/> (prefixed name, <paramref name="partitions"/> of them) for <paramref name="group"/> (null: no committed offsets read).</summary>
    public static async Task<IReadOnlyDictionary<int, PartitionOffsets>> ReadAsync(KafkaConnection kafka, string topic, int partitions,
        string? group)
    {
        var admin = kafka.Admin;
        var tps = Enumerable.Range(0, partitions).Select(p => new TopicPartition(topic, new Partition(p))).ToList();
        var ends = await admin.ListOffsetsAsync(tps.Select(tp => new TopicPartitionOffsetSpec
        {
            TopicPartition = tp, OffsetSpec = OffsetSpec.Latest(),
        }), new ListOffsetsOptions { RequestTimeout = Timeout });
        var earliest = await admin.ListOffsetsAsync(tps.Select(tp => new TopicPartitionOffsetSpec
        {
            TopicPartition = tp, OffsetSpec = OffsetSpec.Earliest(),
        }), new ListOffsetsOptions { RequestTimeout = Timeout });
        var committed = group is null ? [] : await Task.Run(() => kafka.Committed(group, tps, Timeout));

        var endBy = ends.ResultInfos.ToDictionary(r => r.TopicPartitionOffsetError.Partition.Value,
            r => r.TopicPartitionOffsetError.Offset.Value);
        var earliestBy = earliest.ResultInfos.ToDictionary(r => r.TopicPartitionOffsetError.Partition.Value,
            r => r.TopicPartitionOffsetError.Offset.Value);
        var committedBy = committed.ToDictionary(p => p.Partition.Value, p => p.Offset.Value);   // Offset.Unset (-1001) when none
        var result = new Dictionary<int, PartitionOffsets>();
        for (var p = 0; p < partitions; p++)
        {
            var commit = committedBy.GetValueOrDefault(p, -1);
            result[p] = new PartitionOffsets(earliestBy.GetValueOrDefault(p, 0), endBy.GetValueOrDefault(p, 0), commit < 0 ? -1 : commit);
        }

        return result;
    }
}
