using System.Diagnostics.Metrics;
using Rpg.Hosting.Facts;

namespace Rpg.GameServerApi.Observability;

/// <summary>
/// Spec economy-split 5: what Runs measures now that it serves step inputs and applies the workers' verdicts. The settlement,
/// fan-in and run-verdict instruments moved here from the worker with the code that feeds them, under the same names (each
/// service exports its own job label, so a dashboard that summed them over jobs still reads the same).
/// </summary>
public sealed partial class RpgMetrics : IFactConsumerMetrics
{
    private Counter<long> _stepInputs = null!;
    private Histogram<double> _pickupDelay = null!;
    private Histogram<double> _verdictApply = null!;
    private Histogram<double> _endToEnd = null!;
    private Histogram<double> _stepWait = null!;
    private Counter<long> _verdictDuplicates = null!;
    private Counter<long> _fanin = null!;
    private Counter<long> _floorsVerified = null!;
    private Counter<long> _runVerdicts = null!;
    private Counter<long> _ledgerTransitions = null!;
    private Counter<long> _settlements = null!;
    private Counter<long> _marks = null!;
    private Counter<long> _ruleLookups = null!;
    // The verdict consumer (the shared host's instruments, spec economy-split E14).
    private Counter<long> _verdictEvents = null!;
    private Histogram<double> _verdictProcess = null!;
    private Histogram<int> _verdictBatch = null!;
    private Histogram<double> _verdictDelay = null!;
    private Counter<long> _verdictCommitFailures = null!;
    private Counter<long> _verdictDlqFailures = null!;
    private long _verdictsParked = -1;

    private void CreateVerdictInstruments(Meter meter)
    {
        _stepInputs = meter.CreateCounter<long>("rpg.step_input_requests",
            description: "Step inputs asked for by the workers, by outcome (ok | not_ready | gone | not_found).");
        _pickupDelay = meter.CreateHistogram<double>("rpg.step_pickup_delay", unit: "s",
            description: "A step job's latest write to its input being served to a worker: outbox, broker and backlog, without Godot time (spec kafka-jobs 5.1), by attempt (first | retry).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 120, 300] });
        _verdictApply = meter.CreateHistogram<double>("rpg.verdict_apply", unit: "s",
            description: "Applying one worker result in Runs, by result.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5] });
        _endToEnd = meter.CreateHistogram<double>("rpg.verify_end_to_end", unit: "s",
            description: "A step from its creation to its verdict applied, by step kind.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 2, 5, 10, 30, 60, 120, 300, 900] });
        _stepWait = meter.CreateHistogram<double>("rpg.step_queue_wait", unit: "s",
            description: "A step's creation to its verdict committed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 2, 5, 10, 30, 60, 120, 300, 900] });
        _verdictDuplicates = meter.CreateCounter<long>("rpg.verdict_duplicates",
            description: "Worker results the step guard dropped (decided already). Near 0 with transactions; a batch Runs retries message by message after a failure also counts the results it had already applied.");
        _fanin = meter.CreateCounter<long>("rpg.fanin", description: "Aggregator runs by result.");
        _floorsVerified = meter.CreateCounter<long>("rpg.floor_verified", description: "Floors whose log became verified.");
        _runVerdicts = meter.CreateCounter<long>("rpg.run_verdicts", description: "Runs the verifier decided, by result (won | rejected).");
        _ledgerTransitions = meter.CreateCounter<long>("rpg.ledger_transitions", description: "Ledger rows moved to released or voided.");
        _settlements = meter.CreateCounter<long>("rpg.settlements", description: "Settlements by result (spec settlement-outbox 5).");
        _marks = meter.CreateCounter<long>("rpg.completion_marks", description: "Completion marks a settlement touched, by result (spec economy-challenges 5).");
        _ruleLookups = meter.CreateCounter<long>("rpg.reward_rule_lookups", description: "Reward-rule lookups per beaten boss, by result (spec economy-rewards 5).");

        _verdictEvents = meter.CreateCounter<long>("rpg.verdict_consumer_events",
            description: "Results the verdict consumer handled, by kind and result (spec economy-split E5).");
        _verdictProcess = meter.CreateHistogram<double>("rpg.verdict_consumer_process", unit: "s",
            description: "One handled batch of results, by mode (batch | single).");
        _verdictBatch = meter.CreateHistogram<int>("rpg.verdict_consumer_batch_size", description: "Results per handled batch.");
        _verdictDelay = meter.CreateHistogram<double>("rpg.verdict_consumer_delay", unit: "s",
            description: "From a result's publication to its application.");
        _verdictCommitFailures = meter.CreateCounter<long>("rpg.verdict_consumer_commit_failures",
            description: "Offset commits of the verdict consumer that failed.");
        _verdictDlqFailures = meter.CreateCounter<long>("rpg.verdict_consumer_dlq_failures",
            description: "Parked results whose copy on verify.verdicts.dlq was not produced (parked_verdicts holds them).");
        meter.CreateObservableGauge("rpg.verdicts_parked",
            () => Interlocked.Read(ref _verdictsParked) is var rows and >= 0
                ? [new Measurement<long>(rows)]
                : Array.Empty<Measurement<long>>(),
            description: "Rows in parked_verdicts (results waiting for a redrive).");
    }

    /// <summary>outcome: ok | not_ready | gone | not_found.</summary>
    public void StepInputRequest(string outcome) => _stepInputs.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void StepPickupDelay(TimeSpan delay, bool retry) => _pickupDelay.Record(Math.Max(0, delay.TotalSeconds),
        new KeyValuePair<string, object?>("attempt", retry ? "retry" : "first"));

    public void VerdictApply(string result, TimeSpan elapsed) => _verdictApply.Record(elapsed.TotalSeconds,
        new KeyValuePair<string, object?>("result", result));

    /// <summary>kind: genesis | segment | battle | end.</summary>
    public void VerifyEndToEnd(string kind, TimeSpan elapsed) => _endToEnd.Record(Math.Max(0, elapsed.TotalSeconds),
        new KeyValuePair<string, object?>("kind", kind));

    public void StepQueueWait(TimeSpan wait) => _stepWait.Record(Math.Max(0, wait.TotalSeconds));

    public void VerdictDuplicate() => _verdictDuplicates.Add(1);

    public void Fanin(string result) => _fanin.Add(1, new KeyValuePair<string, object?>("result", result));

    public void FloorsVerified(int count)
    {
        if (count > 0)
        {
            _floorsVerified.Add(count);
        }
    }

    /// <summary>result: won | rejected.</summary>
    public void RunVerdict(string result) => _runVerdicts.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>to: pending | released | voided; the gems moved.</summary>
    public void LedgerTransition(string to, long gems)
    {
        if (gems > 0)
        {
            _ledgerTransitions.Add(gems, new KeyValuePair<string, object?>("to", to));
        }
    }

    public void Settlement(string result) => _settlements.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>result: new | existing.</summary>
    public void CompletionMarks(string result, int count)
    {
        if (count > 0)
        {
            _marks.Add(count, new KeyValuePair<string, object?>("result", result));
        }
    }

    /// <summary>result: found | missing | retired | expired.</summary>
    public void RewardRuleLookups(string result, int count)
    {
        if (count > 0)
        {
            _ruleLookups.Add(count, new KeyValuePair<string, object?>("result", result));
        }
    }

    // ---- IFactConsumerMetrics: the verdict consumer --------------------------------------------------------------------

    void IFactConsumerMetrics.Event(string topic, string type, string result) => _verdictEvents.Add(1,
        new KeyValuePair<string, object?>("kind", type), new KeyValuePair<string, object?>("result", result));

    void IFactConsumerMetrics.Process(string mode, TimeSpan elapsed) => _verdictProcess.Record(elapsed.TotalSeconds,
        new KeyValuePair<string, object?>("mode", mode));

    void IFactConsumerMetrics.BatchSize(int messages) => _verdictBatch.Record(messages);

    void IFactConsumerMetrics.EndToEnd(string topic, TimeSpan delay) => _verdictDelay.Record(Math.Max(0, delay.TotalSeconds));

    void IFactConsumerMetrics.CommitFailure() => _verdictCommitFailures.Add(1);

    void IFactConsumerMetrics.DlqFailure() => _verdictDlqFailures.Add(1);

    void IFactConsumerMetrics.SetParked(long rows) => Interlocked.Exchange(ref _verdictsParked, rows);
}
