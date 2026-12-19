using System.Text.Json;
using System.Text.RegularExpressions;
using Rpg.Hosting.Lake;
using Rpg.Hosting.Tests.Observability;

namespace Rpg.Hosting.Tests.Lake;

/// <summary>
/// Spec data-lake 6.2, F4: the connector's settings the archive's correctness rests on (<c>infra/kafka-connect/lake-sink.json</c>),
/// the pinned downloads, and the metrics the lake dashboard and alerts read. Files only, no Docker.
/// </summary>
public sealed class LakeSinkConfigTests
{
    private static readonly Dictionary<string, string> Config = JsonSerializer.Deserialize<Dictionary<string, string>>(Infra("kafka-connect", "lake-sink.json"))!;

    private static string Infra(params string[] path) => File.ReadAllText(Path.Combine([Dashboards.Root, "infra", .. path]));

    /// <summary>F4: a fact the sink cannot write stops it (an alert); it is never skipped or set aside.</summary>
    [Fact]
    public void ToleranceIsNone_AndNoDeadLetter()
    {
        Assert.Equal("none", Config["errors.tolerance"]);
        Assert.Equal("fail", Config["behavior.on.null.values"]);
        Assert.DoesNotContain(Config.Keys, k => k.Contains("deadletterqueue", StringComparison.Ordinal));
    }

    [Fact]
    public void TheRegex_TakesTheFiveFactTopics_AndOnlyThem()
    {
        var regex = new Regex(Config["topics.regex"]);
        Assert.Equal(5, LakeSink.Topics.Count);
        Assert.All(LakeSink.Topics, t => Assert.Matches(regex, t));
        Assert.All(LakeSink.Topics, t => Assert.Matches(regex, $"load_1.{t}"));   // DEV_STACK_DB's prefix
        Assert.All((string[])["verify.steps", "verify.verdicts", "analytics.dlq", "economy.facts.dlq", "xrun.facts", "runXfacts", "connect-offsets"],
            t => Assert.DoesNotMatch(regex, t));
    }

    [Fact]
    public void TheLayout_IsWhatTheReaderParses()
    {
        Assert.Matches(@"^facts(-\d+)?$", Config["topics.dir"]);   // facts-<n> after a topic was recreated (DL8)
        Assert.Equal("io.confluent.connect.storage.partitioner.TimeBasedPartitioner", Config["partitioner.class"]);
        Assert.Equal("Record", Config["timestamp.extractor"]);
        Assert.Equal("'date'=YYYY-MM-dd", Config["path.format"]);
        Assert.Equal("86400000", Config["partition.duration.ms"]);
        Assert.Equal("UTC", Config["timezone"]);
    }

    [Fact]
    public void TheValues_AreTheProducedBytes_WithKeysAndHeadersBeside()
    {
        Assert.Equal("org.apache.kafka.connect.converters.ByteArrayConverter", Config["value.converter"]);
        Assert.Equal("io.confluent.connect.s3.format.bytearray.ByteArrayFormat", Config["format.class"]);
        Assert.Equal(".jsonl", Config["format.bytearray.extension"]);
        Assert.Equal("gzip", Config["s3.compression.type"]);
        foreach (var part in (string[])["keys", "headers"])
        {
            Assert.Equal("true", Config[$"store.kafka.{part}"]);
            Assert.Equal("io.confluent.connect.s3.format.json.JsonFormat", Config[$"{part}.format.class"]);
        }
    }

    /// <summary>
    /// DL6, DL7. The wall-clock rotation archives an idle partition's last facts. The record-time one must stay on as well: with it
    /// the connector closes its files whenever a record's day differs from the one before, so a file's offsets have no gaps and
    /// line i is start offset + i (<c>LakeSinkTests.Sink_DaysInterleaved_KeepsOffsetsContiguous</c>).
    /// </summary>
    [Fact]
    public void TheRotations_AreTheOnesTheCheckExpects()
    {
        Assert.Equal(LakeSink.FlushSize.ToString(), Config["flush.size"]);
        Assert.Equal(LakeSink.Rotation.TotalMilliseconds.ToString(), Config["rotate.schedule.interval.ms"]);
        Assert.Equal(LakeSink.Rotation.TotalMilliseconds.ToString(), Config["rotate.interval.ms"]);
    }

    /// <summary>
    /// Measured (spec data-lake 9): each busy partition keeps three uploads open. Without the elastic buffer each reserves a whole
    /// part, and the fact topics' 60 partitions end a 512 MB worker with OutOfMemoryError.
    /// </summary>
    [Fact]
    public void TheUploadBuffers_GrowOnDemand()
    {
        Assert.Equal("true", Config["s3.elastic.buffer.enable"]);
        Assert.Equal("5242880", Config["s3.part.size"]);   // S3's minimum
    }

    [Fact]
    public void TheFile_HoldsNoSecret() =>
        Assert.DoesNotContain(Config.Keys, k => Regex.IsMatch(k, "secret|password|access\\.key|credentials", RegexOptions.IgnoreCase));

    /// <summary>The worker is the broker's Kafka, and both downloads are checked against a checksum.</summary>
    [Fact]
    public void TheConnectImage_IsPinned()
    {
        var lines = Infra("kafka-connect", "Dockerfile").Split('\n');
        var images = lines.Where(l => l.StartsWith("FROM ", StringComparison.Ordinal)).Select(l => l.Split(' ')[1].Trim()).Distinct();
        Assert.Equal(TestKafka.Image, Assert.Single(images));

        var downloads = lines.Where(l => l.StartsWith("ADD ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, downloads.Count);
        Assert.All(downloads, d => Assert.Matches("--checksum=sha256:[0-9a-f]{64}", d));
        Assert.Contains(lines, l => l.Contains("/kafka-connect-s3/versions/12.1.16/", StringComparison.Ordinal));
        Assert.Contains(downloads, d => d.Contains("53442ec54558901395ae83e1eb1ae1874c7f25b4262a12a469315202e7acd61d", StringComparison.Ordinal));
    }

    /// <summary>LakeSinkDown counts the running tasks against the configured number.</summary>
    [Fact]
    public void TheAlert_ExpectsEveryTask()
    {
        var alert = Dashboards.AlertQueries().Single(q => q.Where == "LakeSinkDown").Expr;
        Assert.EndsWith($"< {Config["tasks.max"]}", alert, StringComparison.Ordinal);
    }

    /// <summary>Spec data-lake 6.6: a name the JMX exporter does not let through would leave an empty panel or a silent alert.</summary>
    [Fact]
    public void TheLakeDashboardAndAlerts_ReadOnlyExportedNames()
    {
        var exported = Regex.Matches(Infra("kafka-connect", "jmx-exporter.yml"), @"^    name: (\S+)$", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .SelectMany(n => n.Contains("$3", StringComparison.Ordinal)
                ? ((string[])["sink_record_read", "sink_record_send", "offset_commit_completion", "offset_commit_skip", "put_batch_max_time_ms"])
                    .Select(part => n.Replace("$3", part, StringComparison.Ordinal))
                : [n])
            .ToHashSet(StringComparer.Ordinal);
        var read = Dashboards.QueriesOf(Path.Combine(Dashboards.Folder, "data_lake.json"))
            .Concat(Dashboards.AlertQueries().Where(q => q.Where.StartsWith("Lake", StringComparison.Ordinal)))
            .SelectMany(q => Regex.Matches(q.Expr, @"\bkafka_\w+").Select(m => m.Value)).Distinct().ToList();

        Assert.NotEmpty(read);
        Assert.Empty(read.Except(exported));
    }
}
