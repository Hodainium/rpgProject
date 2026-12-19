using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Hosting.Facts;
using Rpg.Hosting.Kafka;

namespace Rpg.Hosting.Lake;

/// <summary>The restore cannot go on: the lake and the topic do not fit together. The message says where and what is missing.</summary>
public sealed class LakeRestoreException(string message) : Exception(message);

/// <summary>What was restored of one topic.</summary>
/// <param name="Facts">Records handed to the handler, one per offset.</param>
/// <param name="Repeated">Records the lake holds more than once (the sink delivers at least once, DL6), dropped.</param>
/// <param name="Results">What the handler made of the records (<see cref="FactResults"/>), by count.</param>
public sealed record LakeRestoredTopic(string Topic, long Facts, long Repeated, IReadOnlyDictionary<string, long> Results, TimeSpan Elapsed);

/// <summary>One consumer group restored: its topics, and the offsets its live consumer goes on from.</summary>
public sealed record LakeRestoredGroup(string Group, IReadOnlyList<LakeRestoredTopic> Topics, IReadOnlyList<TopicPartitionOffset> Handover);

/// <summary>The restore of one consumer group, whatever its handler.</summary>
public interface ILakeRestore
{
    NpgsqlDataSource DataSource { get; }

    /// <summary>
    /// Hands every record of the lake to the group's handler. Commits no offset: the caller does, once every group is through
    /// (spec F7), after <see cref="LakeHandover.CheckAsync"/>. Throws <see cref="LakeRestoreException"/> at a hole.
    /// </summary>
    Task<LakeRestoredGroup> RunAsync(LakeReader reader, LakeLives lives, IAdminClient admin, int batchSize, CancellationToken ct);
}

/// <summary>
/// Spec data-lake DL9, DL10: rebuilds one fact consumer's data from the lake, "lake first, then Kafka, handed over by offset". Per
/// partition the lake's records go to the group's <see cref="IFactHandler"/> in offset order, in batches, with the group's watermark
/// and the live topic's id, as <see cref="FactConsumerHost{THandler}"/> would hand them over; the live consumer then starts at the
/// lake's last offset + 1. Only into an empty database (spec topic-ids L1; <see cref="LakeRestoreCommand"/> checks it), and nothing
/// is written to a topic: a fact that cannot be handled is parked without its dead letter.
/// </summary>
public sealed class LakeRestore<THandler>(FactConsumerSettings<THandler> settings, THandler handler, FactParking<THandler> parking,
    FactWatermark<THandler> watermark, IOptions<KafkaOptions> kafkaOptions, TimeProvider clock, ILogger<LakeRestore<THandler>> logger)
    : ILakeRestore where THandler : IFactHandler
{
    public NpgsqlDataSource DataSource => settings.DataSource;

    public async Task<LakeRestoredGroup> RunAsync(LakeReader reader, LakeLives lives, IAdminClient admin, int batchSize, CancellationToken ct)
    {
        var kafka = kafkaOptions.Value;
        var described = await LakeKafka.DescribeAsync(admin, [.. settings.Topics.Select(kafka.Topic)]);
        var topics = new List<LakeRestoredTopic>();
        var handover = new List<TopicPartitionOffset>();
        foreach (var name in settings.Topics)
        {
            var topic = kafka.Topic(name);
            var lake = await reader.ListAsync(topic, lives, ct);
            var (id, partitions, error) = described[topic];
            if (error is { Code: ErrorCode.UnknownTopicOrPart } && lake.Objects.Count == 0)
            {
                logger.LogWarning("{Topic} does not exist and the lake has nothing of it: nothing to restore", topic);
                continue;
            }

            if (error is not null)
            {
                throw new LakeRestoreException($"{topic}: {error.Reason}, but the lake holds facts of it");
            }

            if (lake.TopicId is { } expected && expected != id)
            {
                throw new LakeRestoreException($"{topic}: {LakeLives.ObjectName} names the topic id {expected}, the topic's is {id}: it was recreated since (DL8)");
            }

            if (lake.Objects.FirstOrDefault(o => o.Partition >= partitions) is { } beyond)
            {
                throw new LakeRestoreException($"{topic}: the lake has partition {beyond.Partition}, the topic only {partitions}: it was recreated (DL8)");
            }

            topics.Add(await TopicAsync(reader, lake, name, id, partitions, batchSize, handover, ct));
        }

        return new LakeRestoredGroup(kafka.Group(settings.ConsumerGroup), topics, handover);
    }

    private async Task<LakeRestoredTopic> TopicAsync(LakeReader reader, LakeTopic lake, string name, string id, int partitions, int batchSize,
        List<TopicPartitionOffset> handover, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        var results = new Dictionary<string, long>(StringComparer.Ordinal);
        long facts = 0, repeated = 0;
        for (var partition = 0; partition < partitions; partition++)
        {
            var next = 0L;
            var digests = new List<long>();   // by offset: the partition's offsets run from 0 without a gap, or the restore stops
            var batch = new List<FactMessage>(batchSize);
            await foreach (var record in reader.ReadPartitionAsync(lake, partition, ct, again =>
            {
                repeated++;
                if (digests[(int)again.Offset] != LakeCheck.Digest(again.Value))
                {
                    throw new LakeRestoreException($"{lake.Topic}/{again.Partition}: two files hold different records at offset {again.Offset}: "
                        + "two lives of the topic are mixed, it was recreated (DL8)");
                }
            }))
            {
                if (record.Offset != next)
                {
                    throw new LakeRestoreException($"{lake.Topic}/{partition}: the lake has a hole: offsets {next} to {record.Offset - 1} are missing");
                }

                next++;
                digests.Add(LakeCheck.Digest(record.Value));
                batch.Add(record.ToFactMessage(name, id));
                if (batch.Count >= batchSize)
                {
                    await HandleAsync(batch, results, ct);
                    batch.Clear();
                }
            }

            await HandleAsync(batch, results, ct);
            facts += next;
            handover.Add(new TopicPartitionOffset(lake.Topic, partition, next));
        }

        return new LakeRestoredTopic(lake.Topic, facts, repeated, results, clock.GetElapsedTime(started));
    }

    /// <summary>
    /// As the live loop treats a batch (G8): whole first; a failure of its content is retried message by message and parked. A
    /// database that is down ends the restore instead of being waited for: it starts again on a fresh database.
    /// </summary>
    private async Task HandleAsync(List<FactMessage> batch, Dictionary<string, long> results, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }

        try
        {
            Count(await handler.HandleBatchAsync(batch, watermark, ct));
            return;
        }
        catch (Exception e) when (FactFailure.Classify(e, ct) != FailureClass.Down && !ct.IsCancellationRequested)
        {
            logger.LogInformation("A batch of {Count} failed ({Message}): retrying it message by message", batch.Count, e.Message);
        }

        foreach (var message in batch)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Count(await handler.HandleBatchAsync([message], watermark, ct));
                    break;
                }
                catch (Exception e) when (FactFailure.Classify(e, ct) is var kind && kind != FailureClass.Down && !ct.IsCancellationRequested)
                {
                    if (kind == FailureClass.PoisonAfterAttempts && attempt < settings.MaxAttempts)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), clock, ct);
                        continue;
                    }

                    await parking.ParkAsync(message, $"{e.GetType().Name}: {e.Message}", attempt, ct, deadLetter: false);
                    Count([FactResults.Parked]);
                    break;
                }
            }
        }

        void Count(IReadOnlyList<string> handled)
        {
            foreach (var result in handled)
            {
                results[result] = results.GetValueOrDefault(result) + 1;
            }
        }
    }
}

/// <summary>Where the live consumers take over from the lake (spec data-lake DL9 (3)).</summary>
public static class LakeHandover
{
    /// <summary>The rule for one partition: null when the live consumer can go on from <paramref name="lakeEnd"/>.</summary>
    public static string? Problem(long lakeEnd, long earliest, long end) =>
        lakeEnd < earliest ? $"the lake ends at {lakeEnd}, the topic now starts at {earliest}: offsets {lakeEnd} to {earliest - 1} are missing"
        : lakeEnd > end ? $"the lake holds offsets up to {lakeEnd - 1}, but the topic ends at {end}: the topic was recreated (DL8)"
        : null;

    /// <summary>
    /// Asked once, right before the offsets are committed: a retention moves the topics' start while a restore runs. Throws
    /// <see cref="LakeRestoreException"/> naming every partition that does not fit.
    /// </summary>
    internal static async Task CheckAsync(IAdminClient admin, IReadOnlyList<TopicPartitionOffset> handover)
    {
        var partitions = handover.Select(h => h.TopicPartition).ToList();
        var earliest = await LakeKafka.OffsetsAsync(admin, partitions, OffsetSpec.Earliest());
        var latest = await LakeKafka.OffsetsAsync(admin, partitions, OffsetSpec.Latest());
        var problems = handover
            .Select(h => (h.Topic, h.Partition, Problem: Problem(h.Offset.Value, earliest[h.TopicPartition], latest[h.TopicPartition])))
            .Where(h => h.Problem is not null).Select(h => $"{h.Topic}/{h.Partition.Value}: {h.Problem}").ToList();
        if (problems.Count > 0)
        {
            throw new LakeRestoreException(string.Join("; ", problems));
        }
    }
}
