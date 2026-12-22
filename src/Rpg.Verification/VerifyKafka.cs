using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Logging;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Kafka;

namespace Rpg.Verification;

/// <summary>
/// One topic Runs creates: its (unprefixed) name, the partitions it is created with, how long messages are kept
/// (<see cref="Forever"/>: <c>retention.ms=-1</c>). <paramref name="LocalRetention"/> set: a tiered topic (spec tiered-storage), its
/// messages this long on the broker's disk and for the rest of <paramref name="Retention"/> in S3 only.
/// </summary>
public sealed record JobTopic(string Name, int Partitions, TimeSpan Retention, TimeSpan? LocalRetention = null)
{
    public static readonly TimeSpan Forever = TimeSpan.FromMilliseconds(-1);

    /// <summary>
    /// How long every topic but the fact topics keeps its messages (user, 2026-12-19). The broker remembers a group's offsets for longer (compose: 35 days), so an idle group never rereads them.
    /// </summary>
    public static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    /// <summary>
    /// A tiered topic closes its segments daily (TS8): only a closed segment is uploaded, and by default one closes after 7 days or 1 GB.
    /// </summary>
    public static readonly TimeSpan TieredSegment = TimeSpan.FromDays(1);

    /// <summary>A fact topic: kept forever; tiered where <see cref="KafkaOptions.FactLocalRetention"/> is set.</summary>
    public static JobTopic Facts(string name, KafkaOptions options) =>
        new(name, options.FactPartitions, Forever, options.FactLocalRetention);

    /// <summary>The settings the topic is created with.</summary>
    public Dictionary<string, string> Configs()
    {
        var configs = new Dictionary<string, string> { ["retention.ms"] = Milliseconds(Retention), ["cleanup.policy"] = "delete" };
        if (LocalRetention is { } local)
        {
            configs["remote.storage.enable"] = "true";
            configs["local.retention.ms"] = Milliseconds(local);
            configs["segment.ms"] = Milliseconds(TieredSegment);
        }

        return configs;
    }

    private static string Milliseconds(TimeSpan span) => ((long)span.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// What the API and the worker share about the job topics (spec kafka-jobs 3): topic creation, the message
/// value and headers, the retry policy, and the producer's partitioner (so the stale-step sweeper can compute where a key
/// lands). Replaces <c>VerifyMessaging</c> (RabbitMQ).
/// </summary>
public static class VerifyKafka
{
    /// <summary>The producer partitioner named explicitly: the Java client's default, which <see cref="Partition"/> mirrors.</summary>
    public const Partitioner KeyPartitioner = KafkaClients.KeyPartitioner;

    /// <summary>Every job topic with the partitions it is created with (spec kafka-jobs 3, "Topics").</summary>
    public static IReadOnlyList<JobTopic> Topics(KafkaOptions options) =>
    [
        new(VerifyTopics.Steps, options.Partitions, JobTopic.Kept),
        .. VerifyTopics.RetryTiers.Select(t => new JobTopic(t.Topic, options.RetryPartitions, JobTopic.Kept)),
        new(VerifyTopics.DeadLetter, options.RetryPartitions, JobTopic.Kept),
        // Spec economy-split 3.7: the workers' results and the ones Runs parked.
        new(VerifyTopics.Verdicts, options.VerdictPartitions, JobTopic.Kept),
        new(VerifyTopics.VerdictsDeadLetter, options.FactDeadLetterPartitions, JobTopic.Kept),
    ];

    /// <summary>
    /// The fact topics (spec game-analytics G3, G22), kept forever, and the parking
    /// topics of their consumers (analytics', and Economy's payouts: spec economy-split 3.7). Created by the API only, and apart from the job topics: verification never waits on them.
    /// </summary>
    public static IReadOnlyList<JobTopic> FactTopicList(KafkaOptions options) =>
    [
        JobTopic.Facts(FactTopics.RunActions, options),
        JobTopic.Facts(FactTopics.RunFacts, options),
        JobTopic.Facts(FactTopics.RunVerified, options),
        new(FactTopics.AnalyticsDeadLetter, options.FactDeadLetterPartitions, JobTopic.Kept),
        new(EconomyRunFacts.DeadLetter, options.FactDeadLetterPartitions, JobTopic.Kept),   // spec economy-split 3.7
    ];

    /// <summary>The job topics and the fact topics: what the API watches (the partition gauge, <c>Missing</c>).</summary>
    public static IReadOnlyList<JobTopic> AllTopics(KafkaOptions options) => [.. Topics(options), .. FactTopicList(options)];

    /// <summary>
    /// Creates the missing job topics (idempotent; both the API and the worker call it at startup) and returns each topic's
    /// actual partition count. No service ever changes a count: fewer than configured only logs a warning (F14).
    /// </summary>
    public static Task<IReadOnlyDictionary<string, int>> EnsureTopicsAsync(IAdminClient admin, KafkaOptions options,
        ILogger logger, CancellationToken ct) => EnsureAsync(admin, options, Topics(options), logger, ct);

    /// <summary>
    /// Spec game-analytics G3: creates the missing fact topics, as <see cref="EnsureTopicsAsync"/> does the job topics. The API
    /// calls it after the job topics; a failure (a broker policy refusing <c>retention.ms=-1</c>, a quota) throws to the caller,
    /// which logs it and tries again, and never holds up verification. Fact rows for a topic that does not exist park (F14).
    /// </summary>
    public static Task<IReadOnlyDictionary<string, int>> EnsureFactTopicsAsync(IAdminClient admin, KafkaOptions options,
        ILogger logger, CancellationToken ct) => EnsureAsync(admin, options, FactTopicList(options), logger, ct);

    /// <summary>
    /// Creates the missing topics of <paramref name="wanted"/> the same way, for a service that owns topics of its own (Economy's
    /// <c>economy.facts</c>, spec economy-split 3.7); returns each topic's actual partition count.
    /// </summary>
    public static Task<IReadOnlyDictionary<string, int>> EnsureTopicListAsync(IAdminClient admin, KafkaOptions options,
        IReadOnlyList<JobTopic> wanted, ILogger logger, CancellationToken ct) => EnsureAsync(admin, options, wanted, logger, ct);

    private static async Task<IReadOnlyDictionary<string, int>> EnsureAsync(IAdminClient admin, KafkaOptions options,
        IReadOnlyList<JobTopic> wanted, ILogger logger, CancellationToken ct)
    {
        var counts = PartitionCounts(admin, options, wanted);
        var missing = wanted.Where(t => !counts.ContainsKey(t.Name)).ToList();
        if (missing.Count > 0)
        {
            try
            {
                await admin.CreateTopicsAsync(missing.Select(t => new TopicSpecification
                {
                    Name = options.Topic(t.Name),
                    NumPartitions = t.Partitions,
                    ReplicationFactor = options.ReplicationFactor,
                    Configs = t.Configs(),
                }), new CreateTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(10) });
                logger.LogInformation("Created the topics {Topics}", string.Join(", ", missing.Select(t => options.Topic(t.Name))));
            }
            catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists))
            {
                // Another service created them in between: fine.
            }

            ct.ThrowIfCancellationRequested();
            counts = PartitionCounts(admin, options, wanted);
        }

        foreach (var topic in wanted)
        {
            if (counts.TryGetValue(topic.Name, out var actual) && actual < topic.Partitions)
            {
                logger.LogWarning("{Topic} has {Actual} partitions, configured {Configured}: slots beyond {Actual} stay idle",
                    options.Topic(topic.Name), actual, topic.Partitions, actual);
            }
        }

        return counts;
    }

    /// <summary>The partition count of each job topic that exists, by unprefixed name.</summary>
    public static Dictionary<string, int> PartitionCounts(IAdminClient admin, KafkaOptions options) =>
        PartitionCounts(admin, options, Topics(options));

    /// <summary>The partition count of each of <paramref name="topics"/> that exists, by unprefixed name.</summary>
    public static Dictionary<string, int> PartitionCounts(IAdminClient admin, KafkaOptions options, IEnumerable<JobTopic> topics)
    {
        var metadata = admin.GetMetadata(TimeSpan.FromSeconds(5));
        var byName = metadata.Topics.Where(t => t.Error.Code == ErrorCode.NoError)
            .ToDictionary(t => t.Topic, t => t.Partitions.Count, StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var topic in topics)
        {
            if (byName.TryGetValue(options.Topic(topic.Name), out var count))
            {
                counts[topic.Name] = count;
            }
        }

        return counts;
    }

    public static byte[] Body(VerifyStepJob job) => JsonSerializer.SerializeToUtf8Bytes(job, RpgJson.Options);

    /// <summary>Null when the value isn't a usable step job (a poison message).</summary>
    public static VerifyStepJob? ParseStepJob(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        try
        {
            var job = JsonSerializer.Deserialize<VerifyStepJob>(body, RpgJson.Options);
            return job is { RulesetVersion.Length: > 0, StepNo: >= 0, Epoch: >= 0 } && job.RunId != Guid.Empty ? job : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Key(VerifyStepJob job) => VerifyTopics.Key(job.RunId, job.StepNo);

    /// <summary>Spec economy-split 3.2: a result's key, the run id (one run's results go to one partition, so one consumer).</summary>
    public static string ResultKey(VerifyStepResult result) => result.RunId.ToString("D");

    public static byte[] ResultBody(VerifyStepResult result) => JsonSerializer.SerializeToUtf8Bytes(result, RpgJson.Options);

    /// <summary>A result as JSON; throws <see cref="JsonException"/> on one that is not usable (the consumer parks it at once).</summary>
    public static VerifyStepResult ParseResult(ReadOnlySpan<byte> body)
    {
        var result = JsonSerializer.Deserialize<VerifyStepResult>(body, RpgJson.Options);
        return result is not null && result.RunId != Guid.Empty && result.Epoch >= 0 && result.StepNo >= 0
               && (result.Kind == StepResultKind.Verdict ? result.Verdict is not null : result.DeadLetterReason is { Length: > 0 })
            ? result
            : throw new JsonException("not a usable step result");
    }

    /// <summary>
    /// The headers of a result (spec economy-split 3.2): a <c>message-id</c> that names the result (UUIDv5 of
    /// <c>runId:epoch:stepNo:kind:gen</c>, so two copies of one result carry one id, and a redriven job's result a new one), its
    /// kind, the schema version, <c>occurred-at</c> (the result's time, unix ms) and the job's trace.
    /// </summary>
    public static Headers ResultHeaders(VerifyStepResult result, string? traceParent)
    {
        var headers = new Headers
        {
            { VerifyTopics.MessageIdHeader, Encoding.UTF8.GetBytes(ResultId(result).ToString("D")) },
            { VerifyTopics.ResultKindHeader, Encoding.UTF8.GetBytes(result.Kind.ToString()) },
            { VerifyTopics.SchemaVersionHeader, "1"u8.ToArray() },
            // The shared host's publication-to-application delay (rpg_verdict_consumer_delay) reads it.
            { Rpg.Contracts.Facts.FactTopics.OccurredAtHeader,
                Encoding.UTF8.GetBytes(result.At.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)) },
        };
        // Spec observability 2.1: the span that made the result (verify.step of this attempt), else the job's own context, so
        // Runs' verdict.apply is the child of the attempt that decided, not of an earlier, retried one.
        if ((Activity.Current?.Id ?? traceParent) is { } trace)
        {
            headers.Add(VerifyTopics.TraceParentHeader, Encoding.UTF8.GetBytes(trace));
        }

        return headers;
    }

    public static Guid ResultId(VerifyStepResult result) =>
        Rpg.Hosting.Facts.DeterministicIds.Of($"{result.RunId:D}:{result.Epoch}:{result.StepNo}:{result.Kind}:{result.RequeueGen}");

    /// <summary>The retry tier for the n-th failed attempt (1-based): 5 s, 30 s, then 120 s for attempt 3 and later.</summary>
    public static RetryTier TierForAttempt(int attempt) =>
        VerifyTopics.RetryTiers[Math.Clamp(attempt, 1, VerifyTopics.RetryTiers.Count) - 1];

    /// <summary>
    /// The headers of a job message: the outbox row id, the attempt count, the reason (dead letters), the due time (retry
    /// topics) and the trace context: the current span's, else <paramref name="traceParent"/> (spec observability O5a: a retried
    /// or dead-lettered job stays in its battle's trace even when the worker records no spans).
    /// </summary>
    public static Headers Headers(string? messageId, int attempt, string? reason = null, DateTimeOffset? notBefore = null,
        string? traceParent = null)
    {
        var headers = new Headers();
        if (messageId is not null)
        {
            headers.Add(VerifyTopics.MessageIdHeader, Encoding.UTF8.GetBytes(messageId));
        }

        headers.Add(VerifyTopics.AttemptHeader, Encoding.UTF8.GetBytes(attempt.ToString(CultureInfo.InvariantCulture)));
        if (reason is not null)
        {
            headers.Add(VerifyTopics.ReasonHeader, Encoding.UTF8.GetBytes(reason));
        }

        if (notBefore is { } due)
        {
            headers.Add(VerifyTopics.NotBeforeHeader,
                Encoding.UTF8.GetBytes(due.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
        }

        if ((Activity.Current?.Id ?? traceParent) is { } trace)
        {
            headers.Add(VerifyTopics.TraceParentHeader, Encoding.UTF8.GetBytes(trace));
        }

        return headers;
    }

    public static string? Header(Headers? headers, string name) =>
        headers is not null && headers.TryGetLastBytes(name, out var bytes) && bytes is not null ? Encoding.UTF8.GetString(bytes) : null;

    public static int Attempt(Headers? headers) =>
        int.TryParse(Header(headers, VerifyTopics.AttemptHeader), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>The due time of a retry message; null when it has none (it is then due at once).</summary>
    public static DateTimeOffset? NotBefore(Headers? headers) =>
        long.TryParse(Header(headers, VerifyTopics.NotBeforeHeader), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : null;

    /// <summary>A copy of <paramref name="headers"/> with <paramref name="name"/> replaced (or added).</summary>
    public static Headers With(Headers? headers, string name, string value)
    {
        var copy = new Headers();
        foreach (var header in headers ?? [])
        {
            if (header.Key != name)
            {
                copy.Add(header.Key, header.GetValueBytes());
            }
        }

        copy.Add(name, Encoding.UTF8.GetBytes(value));
        return copy;
    }

    /// <summary>
    /// The partition the producer's <see cref="KeyPartitioner"/> picks for a key: the Java client's
    /// <c>toPositive(murmur2(key)) % partitions</c>. The stale-step sweeper uses it to find where a step's job can be (F20);
    /// <c>PartitionerTests</c> checks it against the broker.
    /// </summary>
    public static int Partition(string key, int partitions) =>
        (int)((Murmur2(Encoding.UTF8.GetBytes(key)) & 0x7fffffff) % partitions);

    /// <summary>Kafka's murmur2 (org.apache.kafka.common.utils.Utils.murmur2), seed 0x9747b28c.</summary>
    public static int Murmur2(ReadOnlySpan<byte> data)
    {
        const uint m = 0x5bd1e995;
        const int r = 24;
        var length = data.Length;
        var h = 0x9747b28c ^ (uint)length;
        var length4 = length / 4;
        for (var i = 0; i < length4; i++)
        {
            var i4 = i * 4;
            var k = (uint)(data[i4] | (data[i4 + 1] << 8) | (data[i4 + 2] << 16) | (data[i4 + 3] << 24));
            k *= m;
            k ^= k >> r;
            k *= m;
            h *= m;
            h ^= k;
        }

        var tail = length4 * 4;
        switch (length % 4)
        {
            case 3:
                h ^= (uint)data[tail + 2] << 16;
                goto case 2;
            case 2:
                h ^= (uint)data[tail + 1] << 8;
                goto case 1;
            case 1:
                h ^= data[tail];
                h *= m;
                break;
        }

        h ^= h >> 13;
        h *= m;
        h ^= h >> 15;
        return (int)h;
    }
}
