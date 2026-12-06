using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics 5.1: the analytics instruments (meter <c>Rpg.Analytics</c>). Labels are topic, fact type, result, mode
/// and view: small fixed sets. Never a player, run, item, character, move or encounter id.
/// </summary>
public sealed class AnalyticsMetrics : IAuthMetrics, IFactConsumerMetrics
{
    public const string MeterName = "Rpg.Analytics";

    /// <summary>The consumer's spans (<c>analytics.project</c>) and the refresher's.</summary>
    public static readonly ActivitySource Source = new("Rpg.Analytics");

    private readonly Counter<long> _events;
    private readonly Histogram<double> _process;
    private readonly Histogram<long> _batchSize;
    private readonly Histogram<double> _endToEnd;
    private readonly Histogram<double> _refresh;
    private readonly Counter<long> _commitFailures;
    private readonly Counter<long> _authRejected;
    private readonly Counter<long> _authForbidden;
    private readonly Counter<long> _dlqFailures;
    private readonly Counter<long> _redisErrors;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lag = new(StringComparer.Ordinal);
    private long _parked = -1;
    private long _refreshedAtTicks;   // 0: never
    private readonly long _startedAtTicks = DateTime.UtcNow.Ticks;   // the age while never refreshed, so the stale alert fires

    public AnalyticsMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _events = meter.CreateCounter<long>("rpg.analytics_events",
            description: "Every consumed fact message, by topic, type and result (processed, duplicate, parked, ignored, unused).");
        _process = meter.CreateHistogram<double>("rpg.analytics_process", unit: "s",
            description: "One projection transaction: a poll batch, or one message of a batch retried one by one (G8).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5] });
        _batchSize = meter.CreateHistogram<long>("rpg.analytics_batch_size",
            description: "Messages per poll batch (G8).",
            advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = [1, 10, 50, 100, 250, 500] });
        _endToEnd = meter.CreateHistogram<double>("rpg.analytics_end_to_end", unit: "s",
            description: "From the change (occurred-at header) to the projection commit: outbox, relay, broker and consumer.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300, 1800] });
        _refresh = meter.CreateHistogram<double>("rpg.analytics_refresh", unit: "s",
            description: "One REFRESH MATERIALIZED VIEW CONCURRENTLY, by view.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30] });
        _commitFailures = meter.CreateCounter<long>("rpg.kafka_commit_failures",
            description: "Offset commits that failed (a lost partition: the next owner projects those messages again, G8).");
        _authRejected = meter.CreateCounter<long>("rpg.auth_rejected", description: "Requests refused 401, by reason.");
        _authForbidden = meter.CreateCounter<long>("rpg.auth_forbidden", description: "Requests refused 403 (1302), by role.");
        _dlqFailures = meter.CreateCounter<long>("rpg.analytics_dlq_failures",
            description: "Parked events whose copy on analytics.dlq could not be produced (parked_events still holds them).");
        _redisErrors = meter.CreateCounter<long>("rpg.analytics_redis_errors",
            description: "Leaderboard calls to Redis that failed or were skipped while it was unavailable, by op (write, rebuild, read).");
        meter.CreateObservableGauge("rpg.analytics_consumer_lag",
            () => _lag.Select(kv => new Measurement<long>(kv.Value, new KeyValuePair<string, object?>("topic", kv.Key))),
            description: "End offset minus the group's committed offset, summed over the topic's partitions.");
        meter.CreateObservableGauge("rpg.analytics_parked_events", ObserveParked, description: "Rows in parked_events.");
        meter.CreateObservableGauge("rpg.analytics_refresh_age", ObserveRefreshAge, unit: "s",
            description: "Seconds since the last complete refresh of the views (the API's asOf); since the start while never refreshed.");
    }

    private IEnumerable<Measurement<long>> ObserveParked()
    {
        var parked = Interlocked.Read(ref _parked);
        return parked >= 0 ? [new Measurement<long>(parked)] : [];   // unknown until the monitor's first read
    }

    private IEnumerable<Measurement<double>> ObserveRefreshAge()
    {
        var ticks = Interlocked.Read(ref _refreshedAtTicks);
        var since = ticks > 0 ? ticks : _startedAtTicks;
        return [new Measurement<double>((DateTime.UtcNow - new DateTime(since, DateTimeKind.Utc)).TotalSeconds)];
    }

    public void Event(string topic, string type, string result, long count = 1) => _events.Add(count,
        new KeyValuePair<string, object?>("topic", topic),
        // The type header comes from the message: only the known types are labels (a fixed set), anything else is "unknown".
        new KeyValuePair<string, object?>("type", Rpg.Contracts.Facts.FactTypes.All.Contains(type) ? type : "unknown"),
        new KeyValuePair<string, object?>("result", result));

    void IFactConsumerMetrics.Event(string topic, string type, string result) => Event(topic, type, result);

    /// <param name="mode">batch | single.</param>
    public void Process(string mode, TimeSpan elapsed) =>
        _process.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("mode", mode));

    public void BatchSize(int messages) => _batchSize.Record(messages);

    public void EndToEnd(string topic, TimeSpan delay) =>
        _endToEnd.Record(Math.Max(0, delay.TotalSeconds), new KeyValuePair<string, object?>("topic", topic));

    public void Refreshed(string view, TimeSpan elapsed) =>
        _refresh.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("view", view));

    public void CommitFailure() => _commitFailures.Add(1);

    public void DlqFailure() => _dlqFailures.Add(1);

    /// <param name="op">write | rebuild | read (G17, F4).</param>
    public void RedisError(string op) => _redisErrors.Add(1, new KeyValuePair<string, object?>("op", op));

    public void SetLag(string topic, long messages) => _lag[topic] = messages;

    public void SetParked(long rows) => Interlocked.Exchange(ref _parked, rows);

    public void SetRefreshedAt(DateTimeOffset? at) => Interlocked.Exchange(ref _refreshedAtTicks, at?.UtcTicks ?? 0);

    public void AuthRejected(string reason) => _authRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void AuthForbidden(string role) => _authForbidden.Add(1, new KeyValuePair<string, object?>("role", role));
}
