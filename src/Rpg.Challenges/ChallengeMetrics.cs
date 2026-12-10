using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Rpg.Hosting.Outbox;

namespace Rpg.Challenges;

/// <summary>
/// The Challenges service's instruments (spec challenges 5). Labels are small fixed sets: a fact type, a result, a criterion type,
/// a tab, a cycle, a group; never a challenge, enemy, class, player or week id.
/// </summary>
public sealed class ChallengeMetrics : IAuthMetrics, IFactConsumerMetrics, IOutboxMetrics
{
    public const string MeterName = "Rpg.Challenges";

    private static readonly KeyValuePair<string, object?> Kafka = new("destination", OutboxDestination.Kafka);

    private readonly Counter<long> _facts;
    private readonly Counter<long> _increments;
    private readonly Counter<long> _completions;
    private readonly Histogram<double> _batchSeconds;
    private readonly Histogram<double> _factDelay;
    private readonly Histogram<int> _batch;
    private readonly Histogram<double> _consumerDelay;
    private readonly Counter<long> _commitFailures;
    private readonly Counter<long> _dlqFailures;
    private readonly Counter<long> _reads;
    private readonly Counter<long> _admin;
    private readonly Counter<long> _authRejected;
    private readonly Counter<long> _authForbidden;
    private readonly Counter<long> _redrives;
    private readonly Counter<long> _outboxPublished;
    private readonly Histogram<double> _outboxPublishDuration;
    private readonly ConcurrentDictionary<string, long> _lag = new();
    private long _parked = -1;
    private volatile OutboxCounts? _outbox;   // one reference: never read half written

    public ChallengeMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _facts = meter.CreateCounter<long>("rpg.challenge_facts",
            description: "Verified run facts the Challenges consumer read, by type and result (counted | duplicate | before_cutover | no_match | parked).");
        _increments = meter.CreateCounter<long>("rpg.challenge_increments", description: "Counter changes, by criterion type.");
        _completions = meter.CreateCounter<long>("rpg.challenge_completions",
            description: "Tiers completed, by tab, cycle and whether they paid (a retired rule completes unpaid).");
        _batchSeconds = meter.CreateHistogram<double>("rpg.challenge_consume_batch", unit: "s",
            description: "One handled batch of facts, by mode (batch | single).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 5] });
        _factDelay = meter.CreateHistogram<double>("rpg.challenge_fact_delay", unit: "s",
            description: "From a verified fact's change (occurred-at) to its counting committed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300] });
        _batch = meter.CreateHistogram<int>("rpg.challenge_consumer_batch_size", description: "Facts per handled batch.");
        _consumerDelay = meter.CreateHistogram<double>("rpg.challenge_consumer_delay", unit: "s",
            description: "From a fact's change to its handling by the consumer, whatever it did.");
        _commitFailures = meter.CreateCounter<long>("rpg.challenge_consumer_commit_failures", description: "Offset commits that failed.");
        _dlqFailures = meter.CreateCounter<long>("rpg.challenge_consumer_dlq_failures",
            description: "Parked facts whose copy on challenges.dlq was not produced (challenge_parked_events holds them).");
        _reads = meter.CreateCounter<long>("rpg.challenge_reads", description: "GET /api/v1/challenges, by result.");
        _admin = meter.CreateCounter<long>("rpg.challenge_admin", description: "Admin writes, by kind (catalog | reward | week) and result.");
        _authRejected = meter.CreateCounter<long>("rpg.auth_rejected", description: "Requests refused 401, by reason (spec player-auth 5).");
        _authForbidden = meter.CreateCounter<long>("rpg.auth_forbidden", description: "Requests refused 403 by the role they lacked.");
        _redrives = meter.CreateCounter<long>("rpg.redrives", description: "Parked rows put back to work by an operator, by target.");
        meter.CreateObservableGauge("rpg.challenge_parked",
            () => Interlocked.Read(ref _parked) is var rows and >= 0 ? [new Measurement<long>(rows)] : Array.Empty<Measurement<long>>(),
            description: "Rows in challenge_parked_events (facts waiting for a redrive).");
        meter.CreateObservableGauge("rpg.challenge_consumer_lag",
            () => _lag.Select(kv => new Measurement<long>(kv.Value, new KeyValuePair<string, object?>("group", kv.Key))),
            description: "Messages the Challenges consumer group has not committed yet, by group.");

        // The shared outbox gauges (spec economy-split PR 5 names); the scrape's job tells the services apart (J14).
        _outboxPublished = meter.CreateCounter<long>("rpg.outbox_published",
            description: "Outbox rows the relay handled, by destination, type and result.");
        _outboxPublishDuration = meter.CreateHistogram<double>("rpg.outbox_publish_duration", unit: "s",
            description: "One relay publish, by destination.");
        meter.CreateObservableGauge("rpg.outbox_pending",
            () => _outbox is { } o ? [new Measurement<long>(o.Pending, Kafka)] : Array.Empty<Measurement<long>>(),
            description: "challenge_outbox rows not yet published and not dead-lettered.");
        meter.CreateObservableGauge("rpg.outbox_oldest_unpublished_age",
            () => _outbox is { } o ? [new Measurement<double>(o.OldestAge, Kafka)] : Array.Empty<Measurement<double>>(),
            unit: "s", description: "Age of the oldest unpublished challenge_outbox row (0 when none).");
        meter.CreateObservableGauge("rpg.outbox_dead_lettered",
            () => _outbox is { } o ? [new Measurement<long>(o.Dead, Kafka)] : Array.Empty<Measurement<long>>(),
            description: "challenge_outbox rows dead-lettered (a missing topic, an unreadable row) and waiting for a human.");
    }

    // ---- IFactConsumerMetrics (the shared host) ---------------------------------------------------------------------

    /// <summary>rpg_challenge_facts_total{type, result}: one topic, so the topic is not a label.</summary>
    public void Event(string topic, string type, string result) => _facts.Add(1, new KeyValuePair<string, object?>("type", type),
        new KeyValuePair<string, object?>("result", result));

    public void Process(string mode, TimeSpan elapsed) => _batchSeconds.Record(elapsed.TotalSeconds,
        new KeyValuePair<string, object?>("mode", mode));

    public void BatchSize(int messages) => _batch.Record(messages);

    public void EndToEnd(string topic, TimeSpan delay) => _consumerDelay.Record(Math.Max(0, delay.TotalSeconds));

    public void CommitFailure() => _commitFailures.Add(1);

    public void DlqFailure() => _dlqFailures.Add(1);

    public void SetParked(long rows) => Interlocked.Exchange(ref _parked, rows);

    // ---- the service's own ------------------------------------------------------------------------------------------

    /// <param name="criterion">A <c>CriterionTypes</c> value.</param>
    public void Increment(string criterion) => _increments.Add(1, new KeyValuePair<string, object?>("criterion", criterion));

    public void Completion(string tab, string cycle, bool paid) => _completions.Add(1, new KeyValuePair<string, object?>("tab", tab),
        new KeyValuePair<string, object?>("cycle", cycle), new KeyValuePair<string, object?>("paid", paid ? "true" : "false"));

    public void FactDelay(TimeSpan delay) => _factDelay.Record(Math.Max(0, delay.TotalSeconds));

    /// <param name="result">ok | no_catalog.</param>
    public void Read(string result) => _reads.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <param name="kind">catalog | reward | week.</param>
    /// <param name="result">ok | invalid | unpinned.</param>
    public void Admin(string kind, string result) => _admin.Add(1, new KeyValuePair<string, object?>("kind", kind),
        new KeyValuePair<string, object?>("result", result));

    public void Redriven(long rows) => _redrives.Add(rows, new KeyValuePair<string, object?>("target", "challenges"));

    public void SetConsumerLag(string group, long messages) => _lag[group] = messages;

    public void AuthRejected(string reason) => _authRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void AuthForbidden(string role) => _authForbidden.Add(1, new KeyValuePair<string, object?>("role", role));

    // ---- IOutboxMetrics (the shared relay) --------------------------------------------------------------------------

    public void OutboxPublished(string destination, string type, string result) => _outboxPublished.Add(1,
        new KeyValuePair<string, object?>("destination", destination), new KeyValuePair<string, object?>("type", type),
        new KeyValuePair<string, object?>("result", result));

    public void OutboxPublishDuration(string destination, TimeSpan duration) => _outboxPublishDuration.Record(duration.TotalSeconds,
        new KeyValuePair<string, object?>("destination", destination));

    public void SetOutbox(long pending, double oldestAgeSeconds, long deadLettered) =>
        _outbox = new OutboxCounts(pending, Math.Max(0, oldestAgeSeconds), deadLettered);

    private sealed record OutboxCounts(long Pending, double OldestAge, long Dead);
}
