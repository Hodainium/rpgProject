using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Rpg.Inbox;

/// <summary>
/// The Inbox's instruments (spec player-inbox 5). Labels are small fixed sets: a fact type, a result, an endpoint, a group;
/// never a player, message, gift, challenge or event id.
/// </summary>
public sealed class InboxMetrics : IAuthMetrics, IFactConsumerMetrics
{
    public const string MeterName = "Rpg.Inbox";

    /// <summary>The consumer span's source (change → relay → consumer in one trace, spec game-analytics 5.2).</summary>
    public static readonly ActivitySource Source = new("Rpg.Inbox.Facts");

    private readonly Counter<long> _facts;
    private readonly Histogram<double> _factDelay;
    private readonly Counter<long> _promptsAcked;
    private readonly Counter<long> _mailRead;
    private readonly Counter<long> _mailDeleted;
    private readonly Counter<long> _reads;
    private readonly Counter<long> _adminSends;
    private readonly Counter<long> _authRejected;
    private readonly Counter<long> _authForbidden;
    private readonly Counter<long> _redrives;
    private readonly Histogram<double> _process;
    private readonly Histogram<int> _batch;
    private readonly Counter<long> _commitFailures;
    private readonly Counter<long> _dlqFailures;
    private readonly ConcurrentDictionary<string, long> _lag = new();
    private long _parked = -1;

    public InboxMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _facts = meter.CreateCounter<long>("rpg.inbox_facts",
            description: "Facts the Inbox consumed, by type and result (prompt | mail | claimed | duplicate | before_cutover | ignored | parked).");
        _factDelay = meter.CreateHistogram<double>("rpg.inbox_fact_delay", unit: "s",
            description: "From a fact's change (occurred-at) to its prompt or mail committed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300] });
        _promptsAcked = meter.CreateCounter<long>("rpg.inbox_prompts_acked", description: "Prompts acknowledged by players.");
        _mailRead = meter.CreateCounter<long>("rpg.inbox_mail_read", description: "Mail marked read by players.");
        _mailDeleted = meter.CreateCounter<long>("rpg.inbox_mail_deleted", description: "Mail deleted by players or by the cap.");
        _reads = meter.CreateCounter<long>("rpg.inbox_reads", description: "Inbox reads, by endpoint (summary | prompts | mail) and result.");
        _adminSends = meter.CreateCounter<long>("rpg.inbox_admin_sends", description: "Text mail sent by operators, by result.");
        _authRejected = meter.CreateCounter<long>("rpg.auth_rejected", description: "Requests refused 401, by reason (spec player-auth 5).");
        _authForbidden = meter.CreateCounter<long>("rpg.auth_forbidden", description: "Requests refused 403 by the role they lacked.");
        _redrives = meter.CreateCounter<long>("rpg.redrives", description: "Parked rows put back to work by an operator, by target.");
        _process = meter.CreateHistogram<double>("rpg.inbox_consumer_process", unit: "s",
            description: "One handled batch of facts, by mode (batch | single).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.001, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 5] });
        _batch = meter.CreateHistogram<int>("rpg.inbox_consumer_batch_size", description: "Facts per handled batch.");
        _commitFailures = meter.CreateCounter<long>("rpg.inbox_consumer_commit_failures", description: "Offset commits that failed.");
        _dlqFailures = meter.CreateCounter<long>("rpg.inbox_consumer_dlq_failures",
            description: "Parked facts whose copy on inbox.dlq was not produced (inbox_parked_events holds them).");
        meter.CreateObservableGauge("rpg.inbox_parked",
            () => Interlocked.Read(ref _parked) is var rows and >= 0 ? [new Measurement<long>(rows)] : Array.Empty<Measurement<long>>(),
            description: "Rows in inbox_parked_events (facts waiting for a redrive).");
        meter.CreateObservableGauge("rpg.inbox_consumer_lag",
            () => _lag.Select(kv => new Measurement<long>(kv.Value, new KeyValuePair<string, object?>("group", kv.Key))),
            description: "Messages the Inbox's consumer groups have not committed yet, by group.");
    }

    // ---- IFactConsumerMetrics (the shared host) ---------------------------------------------------------------------

    /// <summary>rpg_inbox_facts_total{type, result}: the topic is not a label (one per group, and the type names it).</summary>
    public void Event(string topic, string type, string result) => _facts.Add(1, new KeyValuePair<string, object?>("type", type),
        new KeyValuePair<string, object?>("result", result));

    public void Process(string mode, TimeSpan elapsed) => _process.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("mode", mode));

    public void BatchSize(int messages) => _batch.Record(messages);

    /// <summary>Unused: the host calls it for <c>processed</c> only, and the handler's results are its own (it records <see cref="FactDelay"/>).</summary>
    public void EndToEnd(string topic, TimeSpan delay)
    {
    }

    public void CommitFailure() => _commitFailures.Add(1);

    public void DlqFailure() => _dlqFailures.Add(1);

    public void SetParked(long rows) => Interlocked.Exchange(ref _parked, rows);

    // ---- the Inbox's own --------------------------------------------------------------------------------------------

    public void FactDelay(TimeSpan delay) => _factDelay.Record(Math.Max(0, delay.TotalSeconds));

    public void PromptsAcked(int count)
    {
        if (count > 0)
        {
            _promptsAcked.Add(count);
        }
    }

    public void MailRead(int count)
    {
        if (count > 0)
        {
            _mailRead.Add(count);
        }
    }

    public void MailDeleted(int count)
    {
        if (count > 0)
        {
            _mailDeleted.Add(count);
        }
    }

    /// <param name="endpoint">summary | prompts | mail.</param>
    /// <param name="result">ok | invalid.</param>
    public void Read(string endpoint, string result) => _reads.Add(1, new KeyValuePair<string, object?>("endpoint", endpoint),
        new KeyValuePair<string, object?>("result", result));

    /// <param name="result">sent | duplicate | invalid | forbidden | reused.</param>
    public void AdminSend(string result, int count = 1)
    {
        if (count > 0)
        {
            _adminSends.Add(count, new KeyValuePair<string, object?>("result", result));
        }
    }

    public void Redriven(long rows) => _redrives.Add(rows, new KeyValuePair<string, object?>("target", "inbox"));

    /// <param name="group">The unprefixed group name: never an id.</param>
    public void SetConsumerLag(string group, long messages) => _lag[group] = messages;

    public void AuthRejected(string reason) => _authRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void AuthForbidden(string role) => _authForbidden.Add(1, new KeyValuePair<string, object?>("role", role));
}
