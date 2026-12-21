using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Logging.Abstractions;
using Rpg.Contracts.Facts;
using Rpg.Verification;

namespace Rpg.Hosting.Tests.Tiered;

/// <summary>
/// Spec tiered-storage 6.3: whatever fails between the broker and the store, every fact is read back once, in order and byte for
/// byte. Each test's topics are its own, created by the services' own code.
/// </summary>
public sealed class TieredStorageTests(TieredKafka kafka) : IClassFixture<TieredKafka>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AFact_MovesToTheStore_AndReadsTheSame()
    {
        var topic = await NewTopicAsync("moves");
        var sent = await ProduceAsync(topic, 50);

        await kafka.WaitUntilOnlyInStoreAsync(topic);

        Assert.Equal(sent, Read(topic, sent.Count));
        Assert.All((await kafka.OffsetsAsync(topic, "earliest")).Values, first => Assert.Equal(0, first));   // 2.3: analytics_rebuild.sh's check
        Assert.Equal(0, await kafka.MetricAsync("kafka_log_log_start_offset", topic));   // FactTopicExpires stays quiet
        Assert.True(await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotelogsizebytes", topic) > 0);

        // The topic goes on as before: what comes next follows on what is in the store.
        sent.AddRange(await ProduceAsync(topic, 10));
        Assert.Equal(sent.OrderBy(f => f.Partition).ThenBy(f => f.Offset), Read(topic, sent.Count));
    }

    /// <summary>F1.</summary>
    [Fact]
    public async Task StoreDown_FactsFlow_NothingIsDeleted_ThenCatchesUp()
    {
        var topic = await NewTopicAsync("storedown");
        await kafka.Store.StopAsync(Ct);
        List<Fact> sent;
        try
        {
            sent = await ProduceAsync(topic, 50);
            // Many cleanups after the facts' second on the disk is over, with uploads that failed: they are all still there.
            await UntilAsync(async () => await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotecopyerrors_total", topic) >= 4, "uploads failed");
            Assert.True(await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotecopylagsegments", topic) > 0);   // KafkaTierCopyFailing's
            Assert.All((await kafka.OffsetsAsync(topic, "earliest-local")).Values, first => Assert.Equal(0, first));
            Assert.Equal(sent, Read(topic, sent.Count));
        }
        finally
        {
            await kafka.Store.StartAsync(Ct);
        }

        await kafka.WaitUntilOnlyInStoreAsync(topic);
        Assert.Equal(sent, Read(topic, sent.Count));
        Assert.Equal(0, await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotecopylagsegments", topic));
    }

    /// <summary>F2: the fetch fails, the consumer stays where it is, and goes on once the store is back.</summary>
    [Fact]
    public async Task StoreDown_DuringAReplay_ResumesWithoutAGap()
    {
        var topic = await NewTopicAsync("replay");
        var sent = await ProduceAsync(topic, 50);
        await kafka.WaitUntilOnlyInStoreAsync(topic);

        await kafka.Store.StopAsync(Ct);
        var failures = 0;
        var restarted = Task.CompletedTask;
        var read = Read(topic, sent.Count, onError: () =>
        {
            if (++failures == 3)
            {
                restarted = kafka.Store.StartAsync(Ct);
            }
        });
        await restarted;

        Assert.True(failures >= 3);
        Assert.Equal(sent, read);
        Assert.True(await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotefetcherrors_total", topic) > 0);
    }

    /// <summary>F1, a store that hangs instead of refusing: the upload must end in an error, or nothing would show it.</summary>
    [Fact]
    public async Task StoreHangs_TheUploadFails_ThenCatchesUp()
    {
        var topic = await NewTopicAsync("storehangs");
        await kafka.Store.PauseAsync(Ct);
        List<Fact> sent;
        try
        {
            sent = await ProduceAsync(topic, 50);
            await UntilAsync(async () => await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotecopyerrors_total", topic) > 0, "an upload failed");
        }
        finally
        {
            await kafka.Store.UnpauseAsync(Ct);
        }

        await kafka.WaitUntilOnlyInStoreAsync(topic);
        Assert.Equal(sent, Read(topic, sent.Count));
    }

    /// <summary>F3: the store hangs, so the uploads are under way when the broker dies.</summary>
    [Fact]
    public async Task BrokerKilled_DuringAnUpload_EveryFactOnce()
    {
        var topic = await NewTopicAsync("killed");
        await kafka.Store.PauseAsync(Ct);
        var sent = await ProduceAsync(topic, 50);
        await UntilAsync(async () => (await kafka.Broker.GetLogsAsync(ct: Ct)).Stdout.Contains($":{topic}-0] Copying ", StringComparison.Ordinal), "an upload started");
        Assert.Null(await kafka.MetricAsync("kafka_server_brokertopicmetrics_remotecopybytes_total", topic));   // and none is done

        await kafka.KillAndStartBrokerAsync(() => kafka.Store.UnpauseAsync(Ct));

        Assert.Equal(sent, Read(topic, sent.Count));
        await kafka.WaitUntilOnlyInStoreAsync(topic);
        Assert.Equal(sent, Read(topic, sent.Count));
    }

    /// <summary>Section 3: the store's credentials are never printed. Kafka logs its whole configuration at each start.</summary>
    [Fact]
    public async Task TheBrokersLog_HasNoCredentials()
    {
        var (stdout, stderr) = await kafka.Broker.GetLogsAsync(ct: Ct);

        Assert.Contains("remote.log.storage.system.enable = true", stdout);
        Assert.DoesNotContain("tieredtestsecret", stdout + stderr);
    }

    private sealed record Fact(int Partition, long Offset, long Timestamp, string Key, string Value, string Headers);

    /// <summary>Runs' fact topics under a prefix, as Runs creates them where tiering is on; <c>&lt;prefix&gt;.run.facts</c>.</summary>
    private async Task<string> NewTopicAsync(string prefix)
    {
        var options = Options(prefix);
        using var admin = new AdminClientBuilder(KafkaClients.Admin(options)).Build();
        await VerifyKafka.EnsureFactTopicsAsync(admin, options, NullLogger.Instance, Ct);
        return options.Topic(FactTopics.RunFacts);
    }

    private KafkaOptions Options(string prefix) => new()
    {
        BootstrapServers = kafka.Bootstrap, TopicPrefix = prefix + ".", FactPartitions = 2, FactDeadLetterPartitions = 1,
        FactLocalRetention = TimeSpan.FromSeconds(1),
    };

    private async Task<List<Fact>> ProduceAsync(string topic, int count)
    {
        var config = KafkaClients.Producer(Options("x"), "tiered-test");
        using var producer = new ProducerBuilder<string, string>(config).Build();
        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
        {
            var message = new Message<string, string> { Key = $"player-{i % 7} ü", Value = $$"""{"n": {{i}}, "id": "{{Guid.NewGuid()}}", "text": "日本 \\ \" \n"}""", Headers = [] };
            message.Headers.Add("message-id", Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()));
            message.Headers.Add("fact-type", "RunStarted"u8.ToArray());
            return producer.ProduceAsync(topic, message, Ct);
        }));
        return [.. results.Select(r => ToFact(r.TopicPartitionOffset, r.Message)).OrderBy(f => f.Partition).ThenBy(f => f.Offset)];
    }

    /// <summary>The topic from its start with the services' own consumer settings, until <paramref name="expected"/> facts and a second more came.</summary>
    private List<Fact> Read(string topic, int expected, Action? onError = null)
    {
        using var consumer = new ConsumerBuilder<string, string>(KafkaClients.Consumer(Options("x"), $"reader-{Guid.NewGuid():N}", null, "tiered-test"))
            .SetLogHandler((_, _) => { }).Build();
        consumer.Subscribe(topic);
        var facts = new List<Fact>();
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromMinutes(1))
        {
            try
            {
                if (consumer.Consume(TimeSpan.FromSeconds(1)) is { } result)
                {
                    facts.Add(ToFact(result.TopicPartitionOffset, result.Message));
                }
                else if (facts.Count >= expected)
                {
                    break;
                }
            }
            catch (ConsumeException e) when (onError is not null && !e.Error.IsFatal)   // FactConsumerHost goes on the same way
            {
                onError();
                Thread.Sleep(500);
            }
        }

        consumer.Close();
        return [.. facts.OrderBy(f => f.Partition)];   // stable: the order within a partition is as read
    }

    private static Fact ToFact(TopicPartitionOffset at, Message<string, string> message) => new(at.Partition.Value, at.Offset.Value,
        message.Timestamp.UnixTimestampMs, message.Key, message.Value,
        string.Join(";", message.Headers.Select(h => $"{h.Key}={Encoding.UTF8.GetString(h.GetValueBytes())}")));

    private static async Task UntilAsync(Func<Task<bool>> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(1), $"timed out waiting until {what}");
            await Task.Delay(250, Ct);
        }
    }
}
