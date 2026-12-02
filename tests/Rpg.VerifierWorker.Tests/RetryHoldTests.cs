using System.Diagnostics;
using Confluent.Kafka;
using Rpg.Contracts.Battle;
using Rpg.Verification;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec kafka-jobs K4, 6: the retry relay never re-produces a message before its x-not-before and re-produces it within a
/// second after, unchanged (same key, value and headers), while the head of another tier's partition is not held up.
/// Only the relay runs here: verify.steps is read from outside.
/// </summary>
[Collection(StackCollection.Name)]
public class RetryHoldTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheRelay_HoldsUntilDue_ThenReproducesUnchangedWithinASecond()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        await worker.RetryRelay.StartAsync(Ct);
        var run = await worker.SeedRunAsync();
        var job = StepJobOf(run, 0);
        var key = VerifyTopics.Key(run.RunId, 0);
        var slowDue = DateTimeOffset.UtcNow.AddSeconds(6);
        var fastDue = DateTimeOffset.UtcNow.AddSeconds(2);
        await kafka.ProduceAsync(VerifyTopics.RetryTiers[1].Topic, key, VerifyKafka.Body(job),
            VerifyKafka.Headers("slow-id", 2, notBefore: slowDue), partition: 0);
        await kafka.ProduceAsync(VerifyTopics.RetryTiers[0].Topic, key, VerifyKafka.Body(job),
            VerifyKafka.Headers("fast-id", 1, notBefore: fastDue), partition: 0);

        var arrivals = new Dictionary<string, DateTimeOffset>();
        using (var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
               {
                   BootstrapServers = stack.KafkaBootstrap, GroupId = "watch-" + Guid.NewGuid().ToString("N"),
                   AutoOffsetReset = AutoOffsetReset.Earliest, EnableAutoCommit = false,
               }).Build())
        {
            consumer.Subscribe(kafka.Topic(VerifyTopics.Steps));
            var deadline = Stopwatch.StartNew();
            while (arrivals.Count < 2 && deadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                var result = consumer.Consume(TimeSpan.FromMilliseconds(50));
                if (result?.Message is null)
                {
                    continue;
                }

                var id = VerifyKafka.Header(result.Message.Headers, VerifyTopics.MessageIdHeader)!;
                arrivals[id] = DateTimeOffset.UtcNow;
                Assert.Equal(key, result.Message.Key);
                Assert.Equal(VerifyKafka.Body(job), result.Message.Value);
                Assert.NotNull(VerifyKafka.NotBefore(result.Message.Headers));   // kept: the pickup delay's retry label
            }

            consumer.Close();
        }

        Assert.Equal(2, arrivals.Count);
        // The 30 s tier's head (due later) never held up the 5 s tier's head (due sooner): pausing is per partition.
        Assert.True(arrivals["fast-id"] < arrivals["slow-id"]);
        Assert.InRange((arrivals["fast-id"] - fastDue).TotalSeconds, 0, 1.5);
        Assert.InRange((arrivals["slow-id"] - slowDue).TotalSeconds, 0, 1.5);
        await kafka.WaitUntilAsync(async () => await kafka.LagAsync(VerifyTopics.RetryGroup, VerifyTopics.RetryTiers[0].Topic) == 0,
            "the 5 s tier committed");
    }
}
