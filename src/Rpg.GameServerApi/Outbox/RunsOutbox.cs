using System.Text;
using Confluent.Kafka;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Verification;

namespace Rpg.GameServerApi.Outbox;

/// <summary>
/// What Runs' outbox publishes (spec economy-split E14: the relay and the sink are shared, the routing is Runs' own): the run
/// fact topics (spec game-analytics 3.3) and the step jobs onto <c>verify.steps</c> (spec kafka-jobs 2, step 3), key
/// <c>runId:stepNo</c>, the job JSON as value, headers <c>message-id</c> (the row id), <c>x-attempt</c> 0 and <c>traceparent</c>.
/// </summary>
public static class RunsOutbox
{
    public static KafkaOutboxRouting Routing { get; } = new()
    {
        FactTopics = new HashSet<string>(StringComparer.Ordinal) { FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified },
        Jobs = new Dictionary<string, Func<OutboxRow, Message<string, byte[]>>>(StringComparer.Ordinal)
        {
            [VerifyTopics.Steps] = StepJob,
        },
    };

    private static Message<string, byte[]> StepJob(OutboxRow row)
    {
        var value = Encoding.UTF8.GetBytes(row.PayloadJson);
        var job = VerifyKafka.ParseStepJob(value) ?? throw new OutboxPermanentException("the payload is not a step job");
        return new Message<string, byte[]>
        {
            Key = VerifyKafka.Key(job),
            Value = value,
            Headers = VerifyKafka.Headers(row.Id.ToString("D"), 0),
        };
    }
}
