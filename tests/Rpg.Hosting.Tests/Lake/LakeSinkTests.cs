using System.Diagnostics;
using Rpg.Hosting.Lake;

namespace Rpg.Hosting.Tests.Lake;

/// <summary>
/// Spec data-lake 6.4: whatever fails between Kafka and the store, every produced fact ends up in the lake, once after
/// deduplication and byte for byte. The real sink (<see cref="LakeFixture"/>); every test has a topic of its own.
/// </summary>
public sealed class LakeSinkTests(LakeFixture lake) : IClassFixture<LakeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sink_CopiesEveryFact_ByteForByte()
    {
        var topic = await lake.NewTopicAsync("copies");
        var sent = await lake.ProduceAsync(topic, 50);

        var held = await AssertHoldsAsync(topic, sent);

        Assert.Equal(2, held.Objects.Select(o => o.Partition).Distinct().Count());
        Assert.Empty(held.Foreign);
    }

    /// <summary>
    /// DL4, DL5: facts of two days in turn (two relays' clocks around midnight). The files still hold offsets without gaps, so a
    /// line's offset can be told from its file's name.
    /// </summary>
    [Fact]
    public async Task Sink_DaysInterleaved_KeepsOffsetsContiguous()
    {
        var topic = await lake.NewTopicAsync("midnight", partitions: 1);
        var midnight = new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero);

        var sent = await lake.ProduceAsync(topic, 12, i => midnight.AddMilliseconds(i % 3 == 0 ? -5 : 5));

        var held = await AssertHoldsAsync(topic, sent);
        Assert.Equal(2, held.Objects.Select(o => o.Date).Distinct().Count());
    }

    /// <summary>F1.</summary>
    [Fact]
    public async Task Sink_StoppedAndStarted_LosesNothing()
    {
        var topic = await lake.NewTopicAsync("stopped");
        var sent = await lake.ProduceAsync(topic, 30);
        await lake.WaitUntilCompleteAsync(topic, Ct);

        await lake.Connect.StopAsync(Ct);
        sent.AddRange(await lake.ProduceAsync(topic, 30));
        await lake.Connect.StartAsync(Ct);
        sent.AddRange(await lake.ProduceAsync(topic, 30));

        await AssertHoldsAsync(topic, sent);
    }

    /// <summary>F2, the store refuses connections: the tasks fail for good, and lake-init (every stack start) restarts them.</summary>
    [Fact]
    public async Task StoreDown_ThenBack_EveryRecordLands()
    {
        var topic = await lake.NewTopicAsync("storedown");
        var sent = await lake.ProduceAsync(topic, 30);
        await lake.WaitUntilCompleteAsync(topic, Ct);

        await lake.Store.StopAsync(Ct);
        sent.AddRange(await lake.ProduceAsync(topic, 30));
        await UntilAsync(async () => (await lake.TaskStatesAsync(Ct)).Contains("FAILED"), "a task failed");
        await lake.Store.StartAsync(Ct);
        await lake.LakeInitAsync();

        await AssertHoldsAsync(topic, sent);
        Assert.Equal(["RUNNING", "RUNNING", "RUNNING", "RUNNING"], await lake.TaskStatesAsync(Ct));
    }

    /// <summary>F2, the store hangs: the tasks wait and go on by themselves.</summary>
    [Fact]
    public async Task StoreHangs_ThenAnswers_EveryRecordLands()
    {
        var topic = await lake.NewTopicAsync("storehangs");
        var sent = await lake.ProduceAsync(topic, 30);
        await lake.WaitUntilCompleteAsync(topic, Ct);

        var configuration = lake.Configuration;   // a paused container's ports cannot be asked
        await lake.Store.PauseAsync(Ct);
        sent.AddRange(await lake.ProduceAsync(topic, 30));
        // The check says so instead of waiting for ever; its timeouts take longer than a rotation, so an upload is waiting too.
        using var output = new StringWriter();
        var exit = await Record.ExceptionAsync(async () => Assert.Equal(2, await LakeCheckCommand.RunAsync(configuration, output, Ct)));
        var states = await lake.TaskStatesAsync(Ct);
        await lake.Store.UnpauseAsync(CancellationToken.None);   // before any assert: the other tests share the store
        Assert.Null(exit);
        Assert.Contains("could not check", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(["RUNNING", "RUNNING", "RUNNING", "RUNNING"], states);

        await AssertHoldsAsync(topic, sent);
    }

    /// <summary>
    /// F3, F4b: killed in the middle of a flush. The sink commits only after a flush's last upload, so a flush of 64 partitions
    /// (three files each) is made and the worker killed at its first file: some files are there, uncommitted, perhaps without
    /// their siblings. The records are then written again, together with later ones.
    /// </summary>
    [Fact]
    public async Task Sink_KilledMidFlush_LakeStillComplete()
    {
        var topic = await lake.NewTopicAsync("killed", partitions: 64);
        var sent = new List<SentFact>();
        var uncommitted = 0;
        for (var attempt = 0; attempt < 3 && uncommitted == 0; attempt++)   // a kill that still came too late proves nothing
        {
            using var store = new S3LakeStore(lake.LakeOptions);
            var before = (await store.ListAsync($"facts/{topic}/", Ct)).Count;
            sent.AddRange(await lake.ProduceAsync(topic, 640));
            await UntilAsync(async () => (await store.ListAsync($"facts/{topic}/", Ct)).Count > before, "the flush's first file", pollMs: 10);
            await LakeFixture.DockerAsync("kill", "--signal", "KILL", lake.Connect.Id);

            var committed = (await lake.CheckAsync(topic, Ct)).Partitions.ToDictionary(p => p.State.Partition, p => p.State.Committed ?? 0);
            uncommitted = (await store.ListAsync($"facts/{topic}/", Ct)).Select(o => LakeObject.Parse(o.Name))
                .Count(o => o is not null && o.StartOffset >= committed[o.Partition]);
            sent.AddRange(await lake.ProduceAsync(topic, 640));
            await lake.Connect.StartAsync(Ct);
            await lake.WaitUntilCompleteAsync(topic, Ct);
        }

        Assert.True(uncommitted > 0, "no kill fell between an upload and its commit: this run proved nothing");
        await AssertHoldsAsync(topic, sent);
    }

    /// <summary>Acceptance scenario 3: the broker away while facts are sent; every one it took afterwards is archived once.</summary>
    [Fact]
    public async Task KafkaDown_ThenBack_LakeComplete()
    {
        var topic = await lake.NewTopicAsync("kafkadown");
        var sent = await lake.ProduceAsync(topic, 30);

        await lake.Kafka.PauseAsync(Ct);
        var sending = lake.ProduceAsync(topic, 30);
        await Task.Delay(TimeSpan.FromSeconds(10), Ct);
        var waited = !sending.IsCompleted;
        await lake.Kafka.UnpauseAsync(CancellationToken.None);   // before any assert: the other tests share the broker
        Assert.True(waited, "the producer did not wait for the broker");
        sent.AddRange(await sending);

        await AssertHoldsAsync(topic, sent);
    }

    /// <summary>
    /// F5, DL8: the recreate is noticed only after the sink copied the new topic's first facts into the old directory. The steps of
    /// the alert <c>FactTopicRecreated</c>, as an operator does them, leave the new life complete.
    /// </summary>
    [Fact]
    public async Task TopicRecreated_TheRunbook_KeepsTheNewLifeWhole()
    {
        var topic = await lake.NewTopicAsync("recreated", partitions: 1);
        await lake.ProduceAsync(topic, 30);
        await lake.WaitUntilCompleteAsync(topic, Ct);
        var id = await lake.RecreateTopicAsync(topic, partitions: 1);
        var sent = await lake.ProduceAsync(topic, 10);
        await UntilAsync(async () => (await lake.CheckAsync(topic, Ct)).Partitions.Single().State.Committed == 10, "the new life's first facts are copied");

        try
        {
            await lake.SinkAsync(HttpMethod.Put, "stop", Ct);
            await UntilAsync(async () => (await lake.TaskStatesAsync(Ct)).Count == 0, "the sink is stopped");
            await lake.SinkAsync(HttpMethod.Delete, "offsets", Ct);
            lake.SetTopicsDir("facts-2");
            await lake.PutAsync(LakeLives.ObjectName, """{"topics": {"TOPIC": {"directory": "facts-2", "topicId": "ID"}}}"""
                .Replace("TOPIC", topic, StringComparison.Ordinal).Replace("ID", id, StringComparison.Ordinal), Ct);
            await lake.LakeInitAsync();
            sent.AddRange(await lake.ProduceAsync(topic, 30));

            var held = await AssertHoldsAsync(topic, sent);
            Assert.All(held.Objects, o => Assert.Equal("facts-2", o.Directory));
            Assert.Equal(id, held.TopicId);
        }
        finally
        {
            lake.SetTopicsDir("facts");   // the other tests share the sink
            await lake.LakeInitAsync();
        }
    }

    /// <summary>The check by age against a real broker: facts nobody archived, old ones a problem, new ones not yet.</summary>
    [Fact]
    public async Task Check_FindsOldFacts_TheSinkNeverCopied()
    {
        await lake.SinkAsync(HttpMethod.Put, "stop", Ct);
        try
        {
            await UntilAsync(async () => (await lake.TaskStatesAsync(Ct)).Count == 0, "the sink is stopped");
            var topic = await lake.NewTopicAsync("unarchived", partitions: 1);
            await lake.ProduceAsync(topic, 5, _ => DateTimeOffset.UtcNow.AddHours(-1));
            await lake.ProduceAsync(topic, 5);

            var report = await lake.CheckAsync(topic, Ct);

            Assert.Contains("5 facts older than 10 minutes are not in the lake", Assert.Single(report.Problems), StringComparison.Ordinal);
        }
        finally
        {
            await lake.SinkAsync(HttpMethod.Put, "resume", CancellationToken.None);   // the other tests share the sink
        }
    }

    /// <summary>The check against a real broker: a topic no service created yet.</summary>
    [Fact]
    public async Task Check_NamesAMissingTopic()
    {
        var report = await lake.CheckAsync("absent.run.facts", Ct);

        Assert.False(report.Complete);
        Assert.Contains("absent.run.facts: the topic does not exist", Assert.Single(report.Notes), StringComparison.Ordinal);
        Assert.Contains("none of the topics exists", Assert.Single(report.Problems), StringComparison.Ordinal);
    }

    private async Task<LakeTopic> AssertHoldsAsync(string topic, IReadOnlyList<SentFact> sent)
    {
        await lake.WaitUntilCompleteAsync(topic, Ct);
        var (held, records) = await lake.ReadAsync(topic, Ct);

        Assert.Equal(sent.Count, records.Count);
        var found = records.ToDictionary(r => (r.Partition, r.Offset));
        foreach (var fact in sent)
        {
            var record = found[(fact.Partition, fact.Offset)];
            Assert.Equal(fact.Key, record.Key);
            Assert.Equal(fact.Value, record.Value);
            Assert.Equal(fact.Headers, record.Headers.Select(h => (h.Key, h.Value!)));
        }

        return held;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, string what, int pollMs = 500)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(2), $"not within 2 minutes: {what}");
            await Task.Delay(pollMs, Ct);
        }
    }
}
