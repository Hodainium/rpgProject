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

namespace Rpg.Verification;

/// <summary>Configuration section <c>Kafka</c> (spec kafka-jobs 3), read by the API and the worker.</summary>
public sealed class KafkaOptions
{
    public const string Section = "Kafka";

    public string BootstrapServers { get; set; } = "127.0.0.1:19092";

    /// <summary>Put before every topic and group name (e2e and tests isolate on it); empty in a real deployment.</summary>
    public string TopicPrefix { get; set; } = "";

    /// <summary>The partition count <c>verify.steps</c> is created with (K2). The topic's own count is the truth afterwards.</summary>
    public int Partitions { get; set; } = 64;

    /// <summary>The partition count of each retry topic and the dead-letter topic.</summary>
    public int RetryPartitions { get; set; } = 8;

    /// <summary>1 locally (one broker); a production setting would be 3 with min.insync.replicas=2.</summary>
    public short ReplicationFactor { get; set; } = 1;

    /// <summary>librdkafka's default; never reached by the worker's poll loop (K3). Tests lower it (F5).</summary>
    public int MaxPollIntervalMs { get; set; } = 300000;

    /// <summary>The partition count of each fact topic (spec game-analytics G3): keyed by player id.</summary>
    public int FactPartitions { get; set; } = 12;

    /// <summary>The partition count of <c>analytics.dlq</c>.</summary>
    public int FactDeadLetterPartitions { get; set; } = 4;

    /// <summary>How long a crashed member's partitions wait before they move (K7).</summary>
    public int SessionTimeoutMs { get; set; } = 10000;

    public string Topic(string name) => TopicPrefix + name;

    public string Group(string name) => TopicPrefix + name;
}

/// <summary>
/// One topic Runs creates: its (unprefixed) name, the partitions it is created with, how long messages are kept
/// (<see cref="Forever"/>: <c>retention.ms=-1</c>, the fact topics).
/// </summary>
public sealed record JobTopic(string Name, int Partitions, TimeSpan Retention)
{
    public static readonly TimeSpan Forever = TimeSpan.FromMilliseconds(-1);
}

/// <summary>
/// What the API and the worker share about the job topics (spec kafka-jobs 3): client settings, topic creation, the message
/// value and headers, the retry policy, and the producer's partitioner (so the stale-step sweeper can compute where a key
/// lands). Replaces <c>VerifyMessaging</c> (RabbitMQ).
/// </summary>
public static class VerifyKafka
{
    /// <summary>The producer partitioner named explicitly: the Java client's default, which <see cref="Partition"/> mirrors.</summary>
    public const Partitioner KeyPartitioner = Partitioner.Murmur2Random;

    public static ProducerConfig Producer(KafkaOptions options, string clientId) => new()
    {
        BootstrapServers = options.BootstrapServers,
        ClientId = clientId,
        Acks = Acks.All,
        EnableIdempotence = true,
        MessageTimeoutMs = 10000,   // fits the relay's publish timeout instead of librdkafka's 300 s default
        LingerMs = 0,   // the relay sends one job and awaits its confirm: there is never a second to batch (user, 2026-11-29)
        CompressionType = CompressionType.None,   // jobs are about 200 bytes
        Partitioner = KeyPartitioner,
    };

    /// <summary>
    /// A consumer of one group. <paramref name="instanceId"/> set = static membership (the main consumer, K7); null =
    /// dynamic (the retry consumer, K4). Manual commits only (K6).
    /// </summary>
    public static ConsumerConfig Consumer(KafkaOptions options, string group, string? instanceId, string clientId) => new()
    {
        BootstrapServers = options.BootstrapServers,
        ClientId = clientId,
        GroupId = options.Group(group),
        GroupInstanceId = instanceId,
        EnableAutoCommit = false,
        EnableAutoOffsetStore = false,
        AutoOffsetReset = AutoOffsetReset.Earliest,   // F21: an expired group offset rereads, never skips
        PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
        MaxPollIntervalMs = options.MaxPollIntervalMs,
        SessionTimeoutMs = options.SessionTimeoutMs,
        HeartbeatIntervalMs = Math.Max(1000, options.SessionTimeoutMs / 3),
        FetchMinBytes = 1,          // the broker answers as soon as one job exists (5.3: fair against RabbitMQ's push)
        FetchWaitMaxMs = 100,
    };

    public static AdminClientConfig Admin(KafkaOptions options) => new() { BootstrapServers = options.BootstrapServers };

    /// <summary>Every job topic with the partitions it is created with (spec kafka-jobs 3, "Topics").</summary>
    public static IReadOnlyList<JobTopic> Topics(KafkaOptions options) =>
    [
        new(VerifyTopics.Steps, options.Partitions, TimeSpan.FromDays(7)),
        .. VerifyTopics.RetryTiers.Select(t => new JobTopic(t.Topic, options.RetryPartitions, TimeSpan.FromDays(1))),
        new(VerifyTopics.DeadLetter, options.RetryPartitions, TimeSpan.FromDays(14)),
    ];

    /// <summary>
    /// The fact topics (spec game-analytics G3, G22), kept forever so a new consumer can replay them all, and analytics' parking
    /// topic. Created by the API only, and apart from the job topics: verification never waits on them.
    /// </summary>
    public static IReadOnlyList<JobTopic> FactTopicList(KafkaOptions options) =>
    [
        new(FactTopics.RunActions, options.FactPartitions, JobTopic.Forever),
        new(FactTopics.RunFacts, options.FactPartitions, JobTopic.Forever),
        new(FactTopics.RunVerified, options.FactPartitions, JobTopic.Forever),
        new(FactTopics.AnalyticsDeadLetter, options.FactDeadLetterPartitions, TimeSpan.FromDays(30)),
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
                    Configs = new Dictionary<string, string>
                    {
                        ["retention.ms"] = ((long)t.Retention.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
                        ["cleanup.policy"] = "delete",
                    },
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

    /// <summary>The retry tier for the n-th failed attempt (1-based): 5 s, 30 s, then 120 s for attempt 3 and later.</summary>
    public static RetryTier TierForAttempt(int attempt) =>
        VerifyTopics.RetryTiers[Math.Clamp(attempt, 1, VerifyTopics.RetryTiers.Count) - 1];

    /// <summary>
    /// The headers of a job message: the outbox row id, the attempt count, the reason (dead letters), the due time (retry
    /// topics) and the current trace context.
    /// </summary>
    public static Headers Headers(string? messageId, int attempt, string? reason = null, DateTimeOffset? notBefore = null)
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

        if (Activity.Current?.Id is { } trace)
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
