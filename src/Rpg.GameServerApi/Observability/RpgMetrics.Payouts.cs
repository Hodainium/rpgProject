using System.Diagnostics.Metrics;
using Rpg.Hosting.Facts;

namespace Rpg.GameServerApi.Observability;

/// <summary>
/// Spec economy-split 5 (PR 3): the payout consumer's instruments, <c>rpg_economy_*</c>, here while it is hosted by the API; they
/// move with it to Economy in PR 4. Labels are small fixed sets: never a player, card, boss or challenge id.
/// </summary>
public sealed partial class RpgMetrics
{
    private Counter<long> _payouts = null!;
    private Counter<long> _gemsPaid = null!;
    private Histogram<double> _payoutDelay = null!;
    private EconomyRunsConsumerMetrics _economyRuns = null!;

    private void CreatePayoutInstruments(Meter meter)
    {
        _payouts = meter.CreateCounter<long>("rpg.economy_payouts",
            description: "Verified battles the payout consumer looked at, by result (granted | already_marked | no_rule | retired | expired | bad_id | no_facts | no_reward).");
        _gemsPaid = meter.CreateCounter<long>("rpg.economy_gems_paid", description: "Gems paid for verified battles.");
        _payoutDelay = meter.CreateHistogram<double>("rpg.economy_payout_delay", unit: "s",
            description: "From a battle's ActionVerified (its occurred-at) to its payout committed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300] });
        _economyRuns = new EconomyRunsConsumerMetrics(meter);
    }

    /// <summary>The payout consumer's shared-host instruments (spec economy-split E14), <c>rpg_economy_consumer_*</c>.</summary>
    public IFactConsumerMetrics EconomyRuns => _economyRuns;

    /// <param name="result">granted | already_marked | no_rule | retired | expired | bad_id | no_facts | no_reward.</param>
    public void Payout(string result, long gems, TimeSpan? delay)
    {
        _payouts.Add(1, new KeyValuePair<string, object?>("result", result));
        if (gems > 0)
        {
            _gemsPaid.Add(gems);
        }

        if (delay is { } elapsed)
        {
            _payoutDelay.Record(Math.Max(0, elapsed.TotalSeconds));
        }
    }

    private sealed class EconomyRunsConsumerMetrics : IFactConsumerMetrics
    {
        private readonly Counter<long> _events;
        private readonly Histogram<double> _process;
        private readonly Histogram<int> _batch;
        private readonly Histogram<double> _delay;
        private readonly Counter<long> _commitFailures;
        private readonly Counter<long> _dlqFailures;
        private long _parked = -1;

        public EconomyRunsConsumerMetrics(Meter meter)
        {
            _events = meter.CreateCounter<long>("rpg.economy_consumer_events",
                description: "Run facts the payout consumer handled, by topic, type and result.");
            _process = meter.CreateHistogram<double>("rpg.economy_consumer_process", unit: "s",
                description: "One handled batch of run facts, by mode (batch | single).");
            _batch = meter.CreateHistogram<int>("rpg.economy_consumer_batch_size", description: "Run facts per handled batch.");
            _delay = meter.CreateHistogram<double>("rpg.economy_consumer_delay", unit: "s",
                description: "From a run fact's change to its handling by the payout consumer.");
            _commitFailures = meter.CreateCounter<long>("rpg.economy_consumer_commit_failures",
                description: "Offset commits of the payout consumer that failed.");
            _dlqFailures = meter.CreateCounter<long>("rpg.economy_consumer_dlq_failures",
                description: "Parked run facts whose copy on economy-runs.dlq was not produced (economy_parked_events holds them).");
            meter.CreateObservableGauge("rpg.economy_runs_parked",
                () => Interlocked.Read(ref _parked) is var rows and >= 0
                    ? [new Measurement<long>(rows)]
                    : Array.Empty<Measurement<long>>(),
                description: "Rows in economy_parked_events (run facts waiting for a redrive).");
        }

        public void Event(string topic, string type, string result) => _events.Add(1, new KeyValuePair<string, object?>("topic", topic),
            new KeyValuePair<string, object?>("type", type), new KeyValuePair<string, object?>("result", result));

        public void Process(string mode, TimeSpan elapsed) => _process.Record(elapsed.TotalSeconds,
            new KeyValuePair<string, object?>("mode", mode));

        public void BatchSize(int messages) => _batch.Record(messages);

        public void EndToEnd(string topic, TimeSpan delay) => _delay.Record(Math.Max(0, delay.TotalSeconds));

        public void CommitFailure() => _commitFailures.Add(1);

        public void DlqFailure() => _dlqFailures.Add(1);

        public void SetParked(long rows) => Interlocked.Exchange(ref _parked, rows);
    }
}
