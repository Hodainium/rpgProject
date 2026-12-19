using System.Globalization;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Rpg.Hosting.Lake;

/// <summary>
/// <c>lake/lives.json</c> (spec data-lake DL8): written by hand after a fact topic was recreated, normally absent. Per topic (its
/// full name), the directory its current life starts in and the topic's id in that life:
/// <c>{"topics": {"run.facts": {"directory": "facts-2", "topicId": "…"}}}</c>.
/// </summary>
public sealed record LakeLives(IReadOnlyDictionary<string, LakeLife> Topics)
{
    public const string ObjectName = "lake/lives.json";

    public static readonly LakeLives None = new(new Dictionary<string, LakeLife>());

    public static LakeLives Parse(byte[] json) =>
        JsonSerializer.Deserialize<LakeLives>(json, JsonSerializerOptions.Web) is { Topics: not null } lives
            && lives.Topics.Values.All(l => l is { Directory: not null, TopicId: not null })
            ? lives
            : throw new InvalidDataException($"{ObjectName} needs \"topics\", each with a \"directory\" and a \"topicId\".");
}

public sealed record LakeLife(string Directory, string TopicId);

/// <summary>What the lake holds of one topic's current life: its values files, by partition and start offset.</summary>
/// <param name="TopicId">The id <c>lives.json</c> names for this life; null without an entry.</param>
/// <param name="Foreign">Names in the topic's folders that the sink does not write (ignored, reported).</param>
public sealed record LakeTopic(string Topic, string? TopicId, IReadOnlyList<LakeObject> Objects, IReadOnlyList<string> Foreign);

/// <summary>
/// Spec data-lake DL6, DL9, DL10: reads the lake. The sink delivers at least once, so files may repeat or overlap: every read is
/// deduplicated by offset and in offset order. A values file whose keys or headers file is missing or has another line count
/// (a flush cut short, F4b) is passed over: its records come again in the sink's rewrite, and if they did not, the gap shows.
/// </summary>
public sealed class LakeReader(ILakeStore store, LakeOptions options)
{
    public async Task<LakeLives> LivesAsync(CancellationToken ct) =>
        await store.GetAsync(LakeLives.ObjectName, ct) is { } json ? LakeLives.Parse(json) : LakeLives.None;

    /// <summary>Every values file of the topic's current life, across the directories from the one that life starts in.</summary>
    public async Task<LakeTopic> ListAsync(string topic, LakeLives lives, CancellationToken ct)
    {
        var life = lives.Topics.GetValueOrDefault(topic);
        var first = life is null
            ? 1
            : DirectoryNumber(life.Directory)
                ?? throw new InvalidDataException($"{LakeLives.ObjectName}: {life.Directory} is no directory of the lake ({options.Prefix}, {options.Prefix}-2, …).");
        var objects = new List<LakeObject>();
        var foreign = new List<string>();
        foreach (var directory in (await store.DirectoriesAsync(ct)).Where(d => DirectoryNumber(d) >= first))
        {
            foreach (var listed in await store.ListAsync($"{directory}/{topic}/", ct))
            {
                if (LakeObject.Parse(listed.Name) is { } file)
                {
                    objects.Add(file with { LastModified = listed.LastModified });
                }
                else if (!LakeObject.IsSibling(listed.Name))
                {
                    foreign.Add(listed.Name);
                }
            }
        }

        return new LakeTopic(topic, life?.TopicId,
            [.. objects.OrderBy(o => o.Partition).ThenBy(o => o.StartOffset).ThenBy(o => DirectoryNumber(o.Directory))], foreign);
    }

    /// <summary>One values file with its siblings; no records, with the reason, when they cannot be read as one flush.</summary>
    public async Task<(IReadOnlyList<LakeRecord>? Records, string? Problem)> ReadAsync(LakeObject file, CancellationToken ct)
    {
        string[] names = [file.ValuesName, file.KeysName, file.HeadersName];
        var plain = new byte[names.Length][];
        for (var i = 0; i < names.Length; i++)
        {
            if (await store.GetAsync(names[i], ct) is not { } zipped)
            {
                return (null, i == 0 ? $"{names[i]} is gone" : $"{file.ValuesName} has no {names[i][(names[i].LastIndexOf('/') + 1)..]} beside it");
            }

            try
            {
                plain[i] = Unzip(zipped);
            }
            catch (InvalidDataException e)
            {
                return (null, $"{names[i]} cannot be unzipped ({e.Message})");
            }
        }

        var records = LakeLines.Parse(file, plain[0], plain[1], plain[2], out var problem);
        return (records, problem);
    }

    /// <summary>One partition's records, one per offset, in offset order. A gap is not hidden: the next offset just jumps.</summary>
    /// <param name="repeated">Given every record that is left out because an earlier file held its offset.</param>
    public async IAsyncEnumerable<LakeRecord> ReadPartitionAsync(LakeTopic topic, int partition, [EnumeratorCancellation] CancellationToken ct,
        Action<LakeRecord>? repeated = null)
    {
        var next = 0L;
        foreach (var file in topic.Objects.Where(o => o.Partition == partition))   // by start offset: what is below `next` was given
        {
            var (records, _) = await ReadAsync(file, ct);
            foreach (var record in records ?? [])
            {
                if (record.Offset >= next)
                {
                    next = record.Offset + 1;
                    yield return record;
                }
                else
                {
                    repeated?.Invoke(record);
                }
            }
        }
    }

    private static byte[] Unzip(byte[] zipped)
    {
        using var source = new GZipStream(new MemoryStream(zipped), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        source.CopyTo(plain);
        return plain.ToArray();
    }

    /// <summary>1 for <c>facts</c>, n for <c>facts-n</c>, null for any other directory.</summary>
    private int? DirectoryNumber(string directory) =>
        directory == options.Prefix ? 1
        : directory.StartsWith(options.Prefix + "-", StringComparison.Ordinal)
            && int.TryParse(directory[(options.Prefix.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 2 ? n
        : null;
}
