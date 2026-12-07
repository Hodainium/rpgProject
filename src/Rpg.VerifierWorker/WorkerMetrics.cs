using System.Diagnostics.Metrics;
using Rpg.Contracts.Battle;

namespace Rpg.VerifierWorker;

/// <summary>
/// The worker's instruments (spec battle-verify 5). Labels are small fixed sets: never battle, run, player, character or
/// ability ids.
/// </summary>
public sealed class WorkerMetrics
{
    public const string MeterName = "Rpg.VerifierWorker";

    private readonly Counter<long> _jobs;
    private readonly Counter<long> _rejections;
    private readonly Histogram<double> _replayDuration;
    private readonly Histogram<double> _latency;
    private readonly Histogram<double> _godotCpu;
    private readonly Histogram<double> _godotMemory;
    // Spec run-verify 5.
    private readonly Counter<long> _stepJobs;
    private readonly Counter<long> _stepMismatches;
    private readonly Histogram<double> _stepDuration;
    // Spec kafka-jobs 5.1 (added in the baseline commit, on RabbitMQ).
    private readonly Counter<long> _rebalances;
    private readonly Counter<long> _watchdogTrips;
    private readonly Counter<long> _commitFailures;
    private readonly Histogram<double> _retryHold;
    // Spec kafka-jobs 5.1 (added 2026-12-01): a slot's time per job outside the Godot process, in three parts.
    private readonly Histogram<double> _outsideGodot;
    private readonly Histogram<double> _slotHandback;
    private readonly Histogram<double> _slotIdle;
    // Spec economy-split 5: the claim check and the transactions.
    private readonly Histogram<double> _stepInput;
    private readonly Counter<long> _transactions;
    private readonly Histogram<double> _transactionTime;
    private int _pausedPartitions;
    private int _busySlots;

    public WorkerMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _stepJobs = meter.CreateCounter<long>("rpg.step_jobs", description: "Step jobs handled, by result (spec run-verify 5).");
        _stepMismatches = meter.CreateCounter<long>("rpg.step_mismatches", description: "Rejected steps by mismatch reason.");
        _stepDuration = meter.CreateHistogram<double>("rpg.step_duration", unit: "s",
            description: "Time of the Godot process of one step, by kind.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.5, 1, 1.5, 2, 2.25, 2.5, 2.75, 3, 3.5, 4, 5, 7.5, 10, 20, 40, 90] });
        _rebalances = meter.CreateCounter<long>("rpg.kafka_rebalances", description: "Partition assignment changes, by event (assigned | revoked | lost).");
        meter.CreateObservableGauge("rpg.kafka_paused_partitions", () => Volatile.Read(ref _pausedPartitions),
            description: "Partitions paused right now (a running job each, or the slots are full).");
        meter.CreateObservableGauge("rpg.verifier_busy_slots", () => Volatile.Read(ref _busySlots),
            description: "Slots running a job right now (e2e's worker-stop waits for one).");
        _watchdogTrips = meter.CreateCounter<long>("rpg.slot_watchdog_trips", description: "Slots past their deadline (spec kafka-jobs F19).");
        _commitFailures = meter.CreateCounter<long>("rpg.kafka_commit_failures", description: "Offset commits that failed (spec kafka-jobs F4, F6).");
        _retryHold = meter.CreateHistogram<double>("rpg.retry_hold", unit: "s",
            description: "Time a retry message actually waited, by tier, against its tier's delay.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 4, 5, 6, 10, 25, 30, 35, 60, 115, 120, 125, 180, 300] });
        _outsideGodot = meter.CreateHistogram<double>("rpg.step_outside_godot", unit: "s",
            description: "A job that ran Godot: its time in the processor outside the Godot process (Postgres reads, the verdict transaction).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5] });
        _slotHandback = meter.CreateHistogram<double>("rpg.slot_handback", unit: "s",
            description: "A job ended in its slot to the poll loop done with it (offset committed, sought, partition resumed or held).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5] });
        _slotIdle = meter.CreateHistogram<double>("rpg.slot_idle", unit: "s",
            description: "A slot freed to its next job starting (includes time with no job waiting: read it beside the backlog).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60] });
        _stepInput = meter.CreateHistogram<double>("rpg.step_input", unit: "s",
            description: "Asking Runs for a step's input, by outcome (ok | not_ready | gone | not_found | unreadable | unavailable; spec economy-split E4).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10] });
        _transactions = meter.CreateCounter<long>("rpg.worker_transactions",
            description: "Kafka transactions of the worker (a finished job or a moved retry), by outcome (committed | aborted | fenced; spec economy-split E6).");
        _transactionTime = meter.CreateHistogram<double>("rpg.worker_transaction", unit: "s",
            description: "One worker transaction, begin to commit (or abort).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 5, 15] });
        _jobs = meter.CreateCounter<long>("rpg.verify_jobs", description: "Verify jobs handled, by result.");
        _rejections = meter.CreateCounter<long>("rpg.battle_rejections", description: "Rejected battles by mismatch reason.");
        _replayDuration = meter.CreateHistogram<double>("rpg.verify_replay_duration", unit: "s",
            description: "Time of the Godot process, by result.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.5, 1, 2, 5, 10, 20, 40, 60] });
        _latency = meter.CreateHistogram<double>("rpg.verify_latency", unit: "s",
            description: "Submitted to verdict committed.",
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries = [1, 2, 5, 10, 30, 60, 120, 300, 900],
            });
        _godotCpu = meter.CreateHistogram<double>("rpg.verify_godot_cpu_time", unit: "s",
            description: "CPU time (user + system) of one Godot replay process.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.5, 1, 2, 5, 10, 20, 40, 60] });
        _godotMemory = meter.CreateHistogram<double>("rpg.verify_godot_peak_memory", unit: "By",
            description: "Peak working set of one Godot replay process.",
            advice: new InstrumentAdvice<double>
            {
                HistogramBucketBoundaries = [64e6, 128e6, 256e6, 384e6, 512e6, 768e6, 1024e6, 2048e6],
            });
    }

    /// <summary>What one Godot replay cost, by result (verified | rejected | error), when it could be sampled.</summary>
    public void GodotUsage(string result, ReplayUsage? usage)
    {
        if (usage is null)
        {
            return;
        }

        var tag = new KeyValuePair<string, object?>("result", result);
        _godotCpu.Record(usage.CpuTime.TotalSeconds, tag);
        _godotMemory.Record(usage.PeakMemoryBytes, tag);
    }

    /// <summary>result: verified | rejected | duplicate | retry | dead_lettered | wrong_ruleset.</summary>
    public void Job(string result) => _jobs.Add(1, new KeyValuePair<string, object?>("result", result));

    public void Rejection(MismatchReason reason) =>
        _rejections.Add(1, new KeyValuePair<string, object?>("reason", reason.ToString()));

    /// <summary>result: verified | rejected | error.</summary>
    public void ReplayDuration(string result, TimeSpan duration) =>
        _replayDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("result", result));

    public void Latency(TimeSpan latency) => _latency.Record(Math.Max(0, latency.TotalSeconds));

    /// <summary>result: verified | rejected | malformed | duplicate | superseded | runner_error | retry | dead_letter | ruleset | postponed | run_gone.</summary>
    public void StepJob(string result) => _stepJobs.Add(1, new KeyValuePair<string, object?>("result", result));

    public void StepDuration(string kind, TimeSpan duration) =>
        _stepDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("kind", kind));

    public void StepOutsideGodot(TimeSpan time) => _outsideGodot.Record(Math.Max(0, time.TotalSeconds));

    public void SlotHandback(TimeSpan time) => _slotHandback.Record(Math.Max(0, time.TotalSeconds));

    public void SlotIdle(TimeSpan time) => _slotIdle.Record(Math.Max(0, time.TotalSeconds));

    /// <summary>event: assigned | revoked | lost.</summary>
    public void Rebalance(string what, int partitions)
    {
        if (partitions > 0)
        {
            _rebalances.Add(1, new KeyValuePair<string, object?>("event", what));   // one per callback that moved partitions
        }
    }

    public void PausedPartitions(int count) => Volatile.Write(ref _pausedPartitions, count);

    public void BusySlots(int count) => Volatile.Write(ref _busySlots, count);

    public void WatchdogTrip() => _watchdogTrips.Add(1);

    public void CommitFailure() => _commitFailures.Add(1);

    /// <summary>tier: 5s | 30s | 120s.</summary>
    public void RetryHold(string tier, TimeSpan held) =>
        _retryHold.Record(Math.Max(0, held.TotalSeconds), new KeyValuePair<string, object?>("tier", tier));

    public void StepMismatch(Rpg.Contracts.Runs.StepMismatchReason reason) =>
        _stepMismatches.Add(1, new KeyValuePair<string, object?>("reason", reason.ToString()));


    /// <summary>outcome: ok | not_ready | gone | not_found | unreadable | unavailable.</summary>
    public void StepInput(string outcome, TimeSpan elapsed) => _stepInput.Record(elapsed.TotalSeconds,
        new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>One transaction and its time (an abandoned one, the tests' crash, is counted as aborted).</summary>
    public void WorkerTransaction(TransactionOutcome outcome, TimeSpan elapsed)
    {
        _transactions.Add(1, new KeyValuePair<string, object?>("outcome", outcome switch
        {
            TransactionOutcome.Committed => "committed",
            TransactionOutcome.Fenced => "fenced",
            TransactionOutcome.Refused => "refused",
            _ => "aborted",
        }));
        _transactionTime.Record(elapsed.TotalSeconds);
    }
}
