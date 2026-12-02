using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec kafka-jobs F20 and 6: the stale-step sweeper computes where a step's job can be from its key, so its partitioner
/// must agree with the producer's (<c>murmur2_random</c>, the Java client's default), for every job topic.
/// </summary>
[Collection(StackCollection.Name)]
public class PartitionerTests(StackFixture stack)
{
    [Fact]
    public async Task TheComputedPartition_IsTheOneTheBrokerReported_ForEveryJobTopic()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>
        {
            ["Outbox:Enabled"] = "false",
            ["Kafka:Partitions"] = "7",        // not a power of two: the modulo is tested, not just the low bits
            ["Kafka:RetryPartitions"] = "3",
        });
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        var value = VerifyKafka.Body(new VerifyStepJob(Guid.NewGuid(), 0, 0, ApiFactory.TestRuleset, DateTimeOffset.UtcNow));
        var topics = new[] { (VerifyTopics.Steps, 7) }
            .Concat(VerifyTopics.RetryTiers.Select(t => (t.Topic, 3)))
            .Append((VerifyTopics.DeadLetter, 3));

        foreach (var (topic, partitions) in topics)
        {
            for (var n = 0; n < 40; n++)
            {
                var key = VerifyTopics.Key(Guid.NewGuid(), n);
                var delivered = await probe.ProduceAsync(topic, key, value);
                Assert.Equal(delivered.Partition.Value, VerifyKafka.Partition(key, partitions));
            }
        }
    }

    [Fact]
    public void Murmur2_MatchesKafkasOwnVectors()
    {
        // org.apache.kafka.common.utils.UtilsTest#testMurmur2 (the Java client's reference values).
        Assert.Equal(-973932308, VerifyKafka.Murmur2("21"u8));
        Assert.Equal(-790332482, VerifyKafka.Murmur2("foobar"u8));
        Assert.Equal(-985981536, VerifyKafka.Murmur2("a-little-bit-long-string"u8));
        Assert.Equal(-1486304829, VerifyKafka.Murmur2("a-little-bit-longer-string"u8));
        Assert.Equal(-58897971, VerifyKafka.Murmur2("lkjh234lh9fiuh90y23oiuhsafujhadof229phr9h19h89h8"u8));
        Assert.Equal(479470107, VerifyKafka.Murmur2("abc"u8));
    }
}
