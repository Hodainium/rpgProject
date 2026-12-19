using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Lake;
using Rpg.Hosting.Tests.Observability;

namespace Rpg.Hosting.Tests.Lake;

/// <summary>A lake in memory: the store's three calls, and the files as the sink writes them.</summary>
public sealed class MemoryLake : ILakeStore
{
    public static readonly DateTimeOffset Old = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Dictionary<string, (byte[] Bytes, DateTimeOffset Modified)> _objects = new(StringComparer.Ordinal);

    public LakeReader Reader => new(this, new LakeOptions());

    public Task<IReadOnlyList<string>> DirectoriesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([.. _objects.Keys.Select(k => k.Split('/')[0]).Distinct().Order(StringComparer.Ordinal)]);

    public Task<IReadOnlyList<LakeListing>> ListAsync(string prefix, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<LakeListing>>([.. _objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => new LakeListing(o.Key, o.Value.Modified))]);

    public Task<byte[]?> GetAsync(string name, CancellationToken ct) =>
        Task.FromResult(_objects.TryGetValue(name, out var found) ? found.Bytes : null);

    public void Put(string name, byte[] bytes) => _objects[name] = (bytes, Old);

    public void Remove(string name) => Assert.True(_objects.Remove(name), name);

    /// <summary>One flush: <paramref name="count"/> records from <paramref name="start"/>, each value naming its offset and <paramref name="mark"/>.</summary>
    public string Flush(string topic, int partition, long start, int count, string directory = "facts", string mark = "a", string date = "2026-12-16")
    {
        var stem = $"{directory}/{topic}/date={date}/{topic}+{partition}+{start:D10}";
        var offsets = Enumerable.Range(0, count).Select(i => start + i).ToList();
        Put(stem + ".jsonl.gz", Zip(offsets.Select(o => $$"""{"offset": {{o}}, "mark": "{{mark}}"}""")));
        Put(stem + ".keys.json.gz", Zip(offsets.Select(o => $"\"key-{o}\"")));
        Put(stem + ".headers.json.gz", Zip(offsets.Select(o => $$"""{"headers":[{"key":"message-id","value":"{{o}}"}]}""")));
        return stem;
    }

    public static byte[] Zip(IEnumerable<string> lines)
    {
        using var zipped = new MemoryStream();
        using (var gzip = new GZipStream(zipped, CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n"))));
        }

        return zipped.ToArray();
    }
}

/// <summary>Spec data-lake 6.2: names, and what a reader makes of repeated, overlapping, unpaired and earlier-life files.</summary>
public sealed class LakeReaderTests
{
    private const string Topic = "load_1.run.facts";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("facts/run.facts/date=2026-12-16/run.facts+11+0000000042.jsonl.gz", "facts", "run.facts", 11, 42)]
    [InlineData("facts-2/load_1.run.facts/date=2026-12-16/load_1.run.facts+0+12345678901.jsonl.gz", "facts-2", "load_1.run.facts", 0, 12345678901)]
    public void Parse_ReadsAValuesFilesName(string name, string directory, string topic, int partition, long offset)
    {
        var file = LakeObject.Parse(name);

        Assert.NotNull(file);
        Assert.Equal((directory, topic, partition, offset), (file.Directory, file.Topic, file.Partition, file.StartOffset));
        Assert.Equal(new DateOnly(2026, 12, 16), file.Date);
        Assert.Equal(name.Replace(".jsonl.gz", ".keys.json.gz", StringComparison.Ordinal), file.KeysName);
        Assert.Equal(name.Replace(".jsonl.gz", ".headers.json.gz", StringComparison.Ordinal), file.HeadersName);
    }

    [Theory]
    [InlineData("facts/run.facts/date=2026-12-16/run.facts+11+0000000042.keys.json.gz")]
    [InlineData("facts/run.facts/date=2026-12-16/run.facts+11+0000000042.headers.json.gz")]
    [InlineData("facts/run.facts/date=2026-12-16/run.actions+11+0000000042.jsonl.gz")]
    [InlineData("facts/run.facts/date=2026-13-16/run.facts+11+0000000042.jsonl.gz")]
    [InlineData("facts/run.facts/run.facts+11+0000000042.jsonl.gz")]
    [InlineData("facts/run.facts/date=2026-12-16/notes.txt")]
    public void Parse_RefusesOtherNames(string name) => Assert.Null(LakeObject.Parse(name));

    [Fact]
    public async Task Reader_Dedups_OverlappingObjects()
    {
        var lake = new MemoryLake();
        lake.Flush(Topic, 0, 0, 5);
        lake.Flush(Topic, 0, 3, 4);                        // overlaps the first, reaches further
        lake.Flush(Topic, 0, 4, 1);                        // inside both
        lake.Flush(Topic, 0, 7, 2, date: "2026-12-17");
        lake.Flush(Topic, 1, 0, 9);                        // another partition

        var records = await ReadAsync(lake, 0);

        Assert.Equal(Enumerable.Range(0, 9).Select(i => (long)i), records.Select(r => r.Offset));
        Assert.All(records, r =>
        {
            Assert.Equal($$"""{"offset": {{r.Offset}}, "mark": "a"}""", Encoding.UTF8.GetString(r.Value));
            Assert.Equal($"key-{r.Offset}", r.Key);
            Assert.Equal(new LakeHeader("message-id", r.Offset.ToString()), Assert.Single(r.Headers));
        });
    }

    /// <summary>DL9: the restore counts what the sink wrote twice, and compares it (two lives mixed in one directory differ).</summary>
    [Fact]
    public async Task Reader_ReportsEveryRepeatedRecord()
    {
        var lake = new MemoryLake();
        lake.Flush(Topic, 0, 0, 5);
        lake.Flush(Topic, 0, 3, 4, mark: "b");
        var topic = await lake.Reader.ListAsync(Topic, LakeLives.None, Ct);

        var repeated = new List<LakeRecord>();
        await foreach (var _ in lake.Reader.ReadPartitionAsync(topic, 0, Ct, repeated.Add))
        {
        }

        Assert.Equal([3, 4], repeated.Select(r => r.Offset));
        Assert.All(repeated, r => Assert.Contains("\"b\"", Encoding.UTF8.GetString(r.Value), StringComparison.Ordinal));
    }

    /// <summary>DL9 (3): the live consumer goes on at the lake's end, which must lie in what the topic still has.</summary>
    [Theory]
    [InlineData(0, 0, 0, null)]                       // an empty lake, an empty topic
    [InlineData(0, 0, 9, null)]                       // nothing in the lake yet, nothing expired
    [InlineData(5, 5, 9, null)]                       // the first retained fact is the next one
    [InlineData(9, 5, 9, null)]                       // the lake holds all
    [InlineData(4, 5, 9, "offsets 4 to 4 are missing")]
    [InlineData(0, 5, 5, "offsets 0 to 4 are missing")]
    [InlineData(10, 5, 9, "recreated")]
    public void Handover_NeedsTheLakesEndInsideTheTopic(long lakeEnd, long earliest, long end, string? problem)
    {
        var found = LakeHandover.Problem(lakeEnd, earliest, end);

        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.Contains(problem, found, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Reader_SkipsAnUnpairedValuesFile_WhenTheRewriteCoversIt()
    {
        var lake = new MemoryLake();
        lake.Flush(Topic, 0, 0, 3);
        lake.Remove(lake.Flush(Topic, 0, 3, 2, mark: "cut short") + ".headers.json.gz");
        lake.Flush(Topic, 0, 3, 4, directory: "facts-2", mark: "rewritten");

        var records = await ReadAsync(lake, 0);

        Assert.Equal([0, 1, 2, 3, 4, 5, 6], records.Select(r => r.Offset));
        Assert.All(records.Skip(3), r => Assert.Contains("rewritten", Encoding.UTF8.GetString(r.Value), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reader_PassesOver_FilesOfDifferentLength()
    {
        var lake = new MemoryLake();
        var stem = lake.Flush(Topic, 0, 0, 3);
        lake.Put(stem + ".keys.json.gz", MemoryLake.Zip(["\"key-0\"", "\"key-1\""]));
        var topic = await lake.Reader.ListAsync(Topic, LakeLives.None, Ct);

        var (records, problem) = await lake.Reader.ReadAsync(Assert.Single(topic.Objects), Ct);

        Assert.Null(records);
        Assert.Contains("3 records, its keys file 2", problem, StringComparison.Ordinal);
        Assert.Empty(await ReadAsync(lake, 0));
    }

    /// <summary>F5, DL8: a recreated topic starts at offset 0 again in its new directory; a topic not recreated goes on there.</summary>
    [Fact]
    public async Task Reader_ReadsOnlyTheCurrentLife()
    {
        const string other = "load_1.run.actions";
        var lake = new MemoryLake();
        lake.Flush(Topic, 0, 0, 8, mark: "old life");
        lake.Flush(Topic, 0, 0, 2, directory: "facts-2", mark: "new life");
        lake.Flush(Topic, 0, 2, 1, directory: "facts-10", mark: "new life");
        lake.Flush(other, 0, 0, 2);
        lake.Flush(other, 0, 2, 2, directory: "facts-2");
        lake.Put(LakeLives.ObjectName, Encoding.UTF8.GetBytes("""{"topics": {"TOPIC": {"directory": "facts-2", "topicId": "abc"}}}""".Replace("TOPIC", Topic, StringComparison.Ordinal)));

        var records = await ReadAsync(lake, 0);

        Assert.Equal([0, 1, 2], records.Select(r => r.Offset));
        Assert.All(records, r => Assert.Contains("new life", Encoding.UTF8.GetString(r.Value), StringComparison.Ordinal));
        Assert.Equal([0, 1, 2, 3], (await ReadAsync(lake, 0, other)).Select(r => r.Offset));
        Assert.Equal("abc", (await lake.Reader.ListAsync(Topic, await lake.Reader.LivesAsync(Ct), Ct)).TopicId);
    }

    [Theory]
    [InlineData("""{"topics": null}""")]
    [InlineData("""{"topics": {"run.facts": {"directory": "facts-2"}}}""")]
    public void Lives_RefusesAHalfWrittenFile(string json) =>
        Assert.Throws<InvalidDataException>(() => LakeLives.Parse(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public async Task Reader_ReportsForeignNames()
    {
        var lake = new MemoryLake();
        lake.Flush(Topic, 0, 0, 1);
        lake.Put($"facts/{Topic}/date=2026-12-16/notes.txt", []);

        var topic = await lake.Reader.ListAsync(Topic, LakeLives.None, Ct);

        Assert.Single(topic.Objects);
        Assert.Equal([$"facts/{Topic}/date=2026-12-16/notes.txt"], topic.Foreign);
    }

    private static async Task<List<LakeRecord>> ReadAsync(MemoryLake lake, int partition, string topic = Topic)
    {
        var listed = await lake.Reader.ListAsync(topic, await lake.Reader.LivesAsync(Ct), Ct);
        var records = new List<LakeRecord>();
        await foreach (var record in lake.Reader.ReadPartitionAsync(listed, partition, Ct))
        {
            records.Add(record);
        }

        return records;
    }
}

/// <summary>Spec data-lake 6.2: the rule of <c>tools/lake.sh check</c> for one partition (DL13, F7).</summary>
public sealed class LakeCheckRuleTests
{
    private static IReadOnlyList<string> Problems(long earliest, long end, long? committed, params (long, long)[] ranges) =>
        LakeCheck.Evaluate(new LakePartitionState("run.facts", 0, earliest, end, committed, Due: 0), ranges, []).Problems;

    [Fact]
    public void Check_PassesACompleteLake()
    {
        Assert.Empty(Problems(0, 0, null));                                  // nothing was ever written
        Assert.Empty(Problems(0, 10, 10, (0, 10)));
        Assert.Empty(Problems(0, 10, 8, (5, 10), (0, 7)));                   // overlapping, and uploaded past the commit
        Assert.Empty(Problems(7, 12, 10, (0, 10)));                          // the topic expired 0 to 6, the lake has them
        Assert.Empty(Problems(10, 12, 10, (0, 10)));                         // the boundary: the lake ends where the topic starts
        Assert.Empty(Problems(0, 500, null));                                // just written, not uploaded yet
    }

    [Fact]
    public void Check_FindsAGap()
    {
        Assert.Contains("offsets 4 to 5 are missing", Assert.Single(Problems(0, 10, 10, (0, 4), (6, 10))), StringComparison.Ordinal);
        Assert.Contains("offsets 0 to 2 are missing", Assert.Single(Problems(0, 10, 10, (3, 10))), StringComparison.Ordinal);
        Assert.Contains("offsets 8 to 9 are missing", Assert.Single(Problems(0, 12, 10, (0, 8))), StringComparison.Ordinal);
    }

    /// <summary>The sink was down longer than the topic keeps its facts (F8): committed and lake agree, yet offsets 10 to 19 are gone.</summary>
    [Fact]
    public void Check_FindsFactsThatExpiredBeforeTheyWereArchived() =>
        Assert.Contains("offsets 10 to 19 are lost", Assert.Single(Problems(20, 25, 10, (0, 10))), StringComparison.Ordinal);

    [Fact]
    public void Check_FindsARecreatedTopic() =>
        Assert.Contains("recreated", Assert.Single(Problems(0, 3, null, (0, 10))), StringComparison.Ordinal);

    /// <summary>A sink that never ran on a quiet topic: no commit, no file, and only a few facts. Younger ones may still come.</summary>
    [Theory]
    [InlineData(0, null, 0)]
    [InlineData(3, null, 1)]
    [InlineData(10, 10L, 0)]
    [InlineData(11, 10L, 1)]
    public void Check_FindsOldFactsThatWereNotArchived(long due, long? committed, int problems)
    {
        var report = LakeCheck.Evaluate(new LakePartitionState("run.facts", 0, 0, 500, committed, due), [(0, committed ?? 0)], []);

        Assert.Equal(problems, report.Problems.Count);
        Assert.All(report.Problems, p => Assert.Contains("older than 10 minutes", p, StringComparison.Ordinal));
    }

    [Fact]
    public void Check_ReportsAnOldUnpairedFile()
    {
        const string reason = "x.jsonl.gz has no x.keys.json.gz beside it";
        var report = LakeCheck.Evaluate(new LakePartitionState("run.facts", 0, 0, 8, 5, 0), [(0, 5)], [(5, reason)]);

        Assert.Equal(reason, Assert.Single(report.Problems));
        Assert.Empty(report.Notes);
    }

    /// <summary>
    /// F5 unnoticed: the new life outgrew the old one in the same directory, so offsets and topic end fit; only the bytes tell.
    /// The same records written twice are no problem.
    /// </summary>
    [Theory]
    [InlineData("old life", 1)]
    [InlineData("new life", 0)]
    public async Task Check_FindsTwoLivesMixed(string firstFile, int problems)
    {
        var lake = new MemoryLake();
        lake.Flush("run.facts", 0, 0, 5, mark: firstFile);
        lake.Flush("run.facts", 0, 0, 10, mark: "new life", date: "2026-12-17");
        var topic = await lake.Reader.ListAsync("run.facts", LakeLives.None, TestContext.Current.CancellationToken);

        var (ranges, broken) = await LakeCheck.HeldAsync(lake.Reader, topic.Objects, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var report = LakeCheck.Evaluate(new LakePartitionState("run.facts", 0, 0, 10, 10, 10), ranges, broken);

        Assert.Equal(problems, report.Problems.Count);
        Assert.All(report.Problems, p => Assert.Contains("two lives of the topic are mixed", p, StringComparison.Ordinal));
    }

    /// <summary>A sink killed in a flush leaves its half-written file for good; once the records came again nothing is missing.</summary>
    [Fact]
    public void Check_OnlyNotesAnUnpairedFile_WhoseRecordsCameAgain()
    {
        var report = LakeCheck.Evaluate(new LakePartitionState("run.facts", 0, 0, 8, 8, 8), [(0, 8)], [(5, "x.jsonl.gz has no x.keys.json.gz beside it")]);

        Assert.Empty(report.Problems);
        Assert.Contains("other files hold its records", Assert.Single(report.Notes), StringComparison.Ordinal);
    }
}

/// <summary>
/// Spec data-lake 6.2, the golden: <c>tests/fixtures/lake/object-1.*</c> was written by the pinned connector (2026-12-18) from the
/// run.facts records of the Kafka capture <c>tests/fixtures/analytics/stream-1.jsonl</c>, produced to a topic of the same name.
/// </summary>
public sealed class LakeRecordGoldenTests
{
    [Fact]
    public void LakeAndKafka_GiveTheSameFactMessage()
    {
        var kafka = File.ReadLines(Path.Combine(Dashboards.Root, "tests", "fixtures", "analytics", "stream-1.jsonl"))
            .Select(l => JsonNode.Parse(l)!).Where(r => r["topic"]!.GetValue<string>().EndsWith(".run.facts", StringComparison.Ordinal)).ToList();
        var topic = kafka[0]["topic"]!.GetValue<string>();
        var file = LakeObject.Parse($"facts/{topic}/date=2026-12-18/{topic}+0+0000000000.jsonl.gz")!;

        var records = LakeLines.Parse(file, Unzipped("jsonl"), Unzipped("keys.json"), Unzipped("headers.json"), out var problem);

        Assert.Null(problem);
        Assert.Equal(kafka.Count, records!.Count);
        foreach (var (record, sent) in records.Zip(kafka))
        {
            var message = record.ToFactMessage("run.facts", "id");
            Assert.Equal((topic, "run.facts", sent["partition"]!.GetValue<int>(), sent["offset"]!.GetValue<long>(), "id"),
                (message.Topic, message.Name, message.Partition, message.Offset, message.TopicId));
            Assert.Equal(sent["key"]!.GetValue<string>(), Encoding.UTF8.GetString(message.Key!));
            Assert.Equal(sent["value"]!.GetValue<string>(), Encoding.UTF8.GetString(message.Value));
            Assert.Equal(sent["headers"]!.AsArray().Select(h => (h!["key"]!.GetValue<string>(), h["value"]!.GetValue<string>())),
                message.Headers.Select(h => (h.Key, Encoding.UTF8.GetString(h.Value))));
            Assert.NotNull(message.MessageId);
            Assert.NotNull(message.OccurredAt);
        }
    }

    /// <summary>
    /// DL4: one fact is one line, whatever a player typed. The services publish their outbox's <c>payload::text</c>: a jsonb column's
    /// text is one line, as compact JSON is.
    /// </summary>
    [Fact]
    public void FactValues_HaveNoLineBreak()
    {
        var goldens = Directory.GetFiles(Path.Combine(Dashboards.Root, "tests", "Rpg.Contracts.Tests", "golden"), "*.v1.json");
        Assert.NotEmpty(goldens);
        foreach (var golden in goldens)
        {
            var fact = JsonNode.Parse(File.ReadAllText(golden))!.AsObject();
            fact["typed"] = "two\nlines\r\n";
            Assert.DoesNotContain('\n', JsonSerializer.Serialize(fact, RpgJson.Options));
        }

        var outboxes = Directory.GetDirectories(Path.Combine(Dashboards.Root, "src"))
            .Select(d => Path.Combine(d, "Migrations")).Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*.sql"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"CREATE TABLE \w*outbox \((.*?)\);", RegexOptions.Singleline)).ToList();
        Assert.Equal(3, outboxes.Count);
        Assert.All(outboxes, o => Assert.Matches(@"\bpayload\s+jsonb\b", o.Groups[1].Value));
    }

    private static byte[] Unzipped(string extension)
    {
        using var file = new GZipStream(File.OpenRead(Path.Combine(Dashboards.Root, "tests", "fixtures", "lake", $"object-1.{extension}.gz")),
            CompressionMode.Decompress);
        using var plain = new MemoryStream();
        file.CopyTo(plain);
        return plain.ToArray();
    }
}
