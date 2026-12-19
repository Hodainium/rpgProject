using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Hosting.Facts;
using Rpg.Hosting.Kafka;

namespace Rpg.Hosting.Lake;

/// <summary>
/// What Kafka says of one topic partition. <paramref name="Committed"/>: the sink's next offset, null when it has none yet.
/// <paramref name="Due"/>: the facts below this offset are older than <see cref="LakeCheck.Grace"/>, so they must be in the lake.
/// </summary>
public sealed record LakePartitionState(string Topic, int Partition, long Earliest, long End, long? Committed, long Due);

/// <summary>The check's answer for one partition: the lake holds offsets 0 to <paramref name="LakeEnd"/> - 1 unless a problem says otherwise.</summary>
public sealed record LakePartitionReport(LakePartitionState State, long LakeEnd, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes);

/// <param name="Problems">What keeps the lake from being complete, the topics' and partitions' together; empty = complete.</param>
/// <param name="Notes">Worth a look, but nothing is missing because of it.</param>
public sealed record LakeReport(IReadOnlyList<LakePartitionReport> Partitions, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes)
{
    public bool Complete => Problems.Count == 0;
}

/// <summary>
/// Spec data-lake DL13: is the lake complete? For every partition of the given topics, the lake's offsets must run without a gap
/// from 0 (the first of the topic's current life) to the sink's committed offset and to the last fact older than <see cref="Grace"/>.
/// The files are read in full, so what a file that cannot be read or paired was to hold counts as missing until another file holds it.
/// </summary>
public sealed class LakeCheck(LakeReader reader, KafkaOptions kafka, TimeProvider time)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>A file younger than this may belong to a flush still running: its missing siblings are no problem yet.</summary>
    private static readonly TimeSpan Settled = 2 * LakeSink.Rotation;

    /// <summary>
    /// How old a fact may be and not be in the lake yet: a healthy sink uploads within a minute or so, but finds a new topic only
    /// after Kafka's metadata refresh (5 minutes). By age, not by count: a sink that archives nothing is found on a quiet topic
    /// too, and what is produced while the files are read does not count.
    /// </summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    /// <param name="topics">Full (prefixed) topic names.</param>
    public async Task<LakeReport> RunAsync(IReadOnlyList<string> topics, CancellationToken ct)
    {
        var due = time.GetUtcNow() - Grace;
        using var admin = new AdminClientBuilder(KafkaClients.Admin(kafka)).Build();
        var problems = new List<string>();
        var notes = new List<string>();
        var lives = await reader.LivesAsync(ct);

        // The order matters: the sink's offsets first, then the lake, then the topics' ends. So the lake may only be ahead of the
        // offsets and behind the ends, whatever is produced and uploaded meanwhile.
        var described = await DescribeAsync(admin, topics, problems);
        var partitions = described.SelectMany(t => Enumerable.Range(0, t.Value.Partitions).Select(p => new TopicPartition(t.Key, p))).ToList();
        var committed = await CommittedAsync(admin, partitions);

        var held = new ConcurrentDictionary<TopicPartition, (List<(long Start, long End)> Ranges, List<(long Start, string Reason)> Broken)>();
        foreach (var (topic, (id, _)) in described)
        {
            var lake = await reader.ListAsync(topic, lives, ct);
            if (lake.TopicId is { } expected && expected != id)
            {
                problems.Add($"{topic}: {LakeLives.ObjectName} names the topic id {expected}, the topic's is {id}: it was recreated since (DL8)");
            }

            notes.AddRange(lake.Foreign.Select(name => $"{name}: not a file of the sink, ignored"));
            await Parallel.ForEachAsync(lake.Objects.GroupBy(o => o.Partition),
                new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                async (files, token) => held[new TopicPartition(topic, files.Key)] = await HeldAsync(reader, files, time.GetUtcNow(), token));
        }

        var ends = await EndsAsync(admin, partitions, due);
        var reports = partitions.Select(partition =>
        {
            var (ranges, broken) = held.TryGetValue(partition, out var found) ? found : ([], []);
            var (earliest, end, dueOffset) = ends[partition];
            return Evaluate(new LakePartitionState(partition.Topic, partition.Partition.Value, earliest, end,
                committed.GetValueOrDefault(partition), dueOffset), ranges, broken);
        }).ToList();

        problems.AddRange(reports.SelectMany(r => r.Problems.Select(p => $"{r.State.Topic}/{r.State.Partition}: {p}")));
        notes.AddRange(reports.SelectMany(r => r.Notes));
        return new LakeReport(reports, problems, notes);
    }

    /// <summary>The rule for one partition, without Kafka or a store.</summary>
    /// <param name="ranges">What the files hold, [start, end), in any order, overlaps allowed.</param>
    /// <param name="broken">
    /// The files that could not be read: start offset and reason. A sink killed in a flush leaves such a file for good, so it is only
    /// a note once other files hold its first record; records after it that nobody holds are a hole, found like any other.
    /// </param>
    public static LakePartitionReport Evaluate(LakePartitionState state, IReadOnlyCollection<(long Start, long End)> ranges,
        IReadOnlyCollection<(long Start, string Reason)> broken)
    {
        var problems = new List<string>();
        var next = 0L;
        foreach (var (start, end) in ranges.OrderBy(r => r.Start))
        {
            if (start > next)
            {
                problems.Add($"the lake has a hole: offsets {next} to {start - 1} are missing");
            }

            next = Math.Max(next, end);
        }

        var committed = state.Committed ?? 0;
        if (next < committed)
        {
            problems.Add($"the sink committed offset {committed}, but the lake ends at {next}: offsets {next} to {committed - 1} are missing");
        }
        else if (next < state.Earliest)
        {
            problems.Add($"the topic now starts at {state.Earliest}, but the lake ends at {next}: offsets {next} to {state.Earliest - 1} are lost");
        }

        if (next > state.End)
        {
            problems.Add($"the lake holds offsets up to {next - 1}, but the topic ends at {state.End}: the topic was recreated (DL8)");
        }

        if (next < state.Due)
        {
            problems.Add($"{state.Due - next} facts older than {Grace.TotalMinutes} minutes are not in the lake (from offset {next} on): is the sink running?");
        }

        var covered = broken.ToLookup(b => ranges.Any(r => r.Start <= b.Start && b.Start < r.End), b => b.Reason);
        problems.AddRange(covered[false]);
        return new LakePartitionReport(state, next, problems, [.. covered[true].Select(reason => $"{reason}; other files hold its records")]);
    }

    /// <summary>
    /// What one partition's files hold. The sink writes a record again with the same bytes, so two files that differ at one offset
    /// come from two lives of the topic in one directory (DL8 not followed): a new life that outgrew the old one leaves no other trace.
    /// </summary>
    public static async Task<(List<(long Start, long End)> Ranges, List<(long Start, string Reason)> Broken)> HeldAsync(LakeReader reader,
        IEnumerable<LakeObject> files, DateTimeOffset now, CancellationToken ct)
    {
        var ranges = new List<(long, long)>();
        var broken = new List<(long, string)>();
        var seen = new Dictionary<long, long>();
        foreach (var file in files)
        {
            var (records, problem) = await reader.ReadAsync(file, ct);
            if (records is null)
            {
                if (now - file.LastModified > Settled)
                {
                    broken.Add((file.StartOffset, problem!));
                }

                continue;
            }

            ranges.Add((file.StartOffset, file.StartOffset + records.Count));
            var differs = records.Where(r => !seen.TryAdd(r.Offset, Digest(r.Value)) && seen[r.Offset] != Digest(r.Value)).ToList();
            if (differs.Count > 0)
            {
                // Not a start offset some file could cover: this is never only a note.
                broken.Add((-1, $"{file.ValuesName} and another file hold different records at offset {differs[0].Offset} ({differs.Count} in all): "
                    + "two lives of the topic are mixed, it was recreated (DL8)"));
            }
        }

        return (ranges, broken);
    }

    private static long Digest(byte[] value) => BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(value));

    private static async Task<Dictionary<string, (string Id, int Partitions)>> DescribeAsync(IAdminClient admin, IReadOnlyList<string> topics,
        List<string> problems)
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

        var found = new Dictionary<string, (string, int)>(StringComparer.Ordinal);
        foreach (var topic in descriptions)
        {
            if (topic.Error.IsError)
            {
                problems.Add(topic.Error.Code == ErrorCode.UnknownTopicOrPart
                    ? $"{topic.Name}: the topic does not exist (its service has not run yet?)"
                    : $"{topic.Name}: {topic.Error.Reason}");
                continue;
            }

            found[topic.Name] = (KafkaFactTopicIds.Format(topic.TopicId), topic.Partitions.Count);
        }

        return found;
    }

    private static async Task<Dictionary<TopicPartition, long?>> CommittedAsync(IAdminClient admin, List<TopicPartition> partitions)
    {
        if (partitions.Count == 0)
        {
            return [];
        }

        var result = await admin.ListConsumerGroupOffsetsAsync([new ConsumerGroupTopicPartitions(LakeSink.ConsumerGroup, partitions)],
            new ListConsumerGroupOffsetsOptions { RequestTimeout = Timeout });
        return result.Single().Partitions.ToDictionary(p => p.TopicPartition, p => p.Offset.Value >= 0 ? p.Offset.Value : (long?)null);
    }

    private static async Task<Dictionary<TopicPartition, (long Earliest, long End, long Due)>> EndsAsync(IAdminClient admin,
        List<TopicPartition> partitions, DateTimeOffset due)
    {
        async Task<Dictionary<TopicPartition, long>> At(OffsetSpec spec) => partitions.Count == 0
            ? []
            : (await admin.ListOffsetsAsync(partitions.Select(p => new TopicPartitionOffsetSpec { TopicPartition = p, OffsetSpec = spec }),
                new ListOffsetsOptions { RequestTimeout = Timeout })).ResultInfos
            .ToDictionary(r => r.TopicPartitionOffsetError.TopicPartition, r => r.TopicPartitionOffsetError.Offset.Value);

        var earliest = await At(OffsetSpec.Earliest());
        var latest = await At(OffsetSpec.Latest());
        var young = await At(OffsetSpec.ForTimestamp(due.ToUnixTimeMilliseconds()));   // the first fact of then or later; negative: none
        return partitions.ToDictionary(p => p, p => (earliest[p], latest[p], young[p] >= 0 ? young[p] : latest[p]));
    }
}
