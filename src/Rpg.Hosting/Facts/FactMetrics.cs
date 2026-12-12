using System.Diagnostics.Metrics;

namespace Rpg.Hosting.Facts;

/// <summary>
/// The fact instruments of spec game-analytics 5.1, shared by every service that writes or publishes facts (in Rpg.Hosting
/// since spec economy-split E14: the outbox's Kafka sink counts what it publishes). Hosts export them with <c>AddMeter(FactMetrics.MeterName)</c>. Labels are the fact type only, a fixed set.
/// The written, skipped and final-fact counters count what a transaction committed (user 2026-12-07): inside a
/// <see cref="FactTally"/> they wait for its <see cref="FactTally.Commit"/>, so a rolled-back transaction counts nothing.
/// Outside one they count at once (no fact writer of Runs' is outside one).
/// </summary>
public static class FactMetrics
{
    public const string MeterName = "Rpg.Facts";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Written = Meter.CreateCounter<long>("rpg.facts_written",
        description: "Facts written to the outbox, one per action for RunActionAccepted and ActionVerified (duplicates not counted).");

    private static readonly Counter<long> Skipped = Meter.CreateCounter<long>("rpg.facts_skipped",
        description: "Fact rows skipped by ON CONFLICT (G5): retries and repeated aggregator passes.");

    private static readonly Counter<long> Rows = Meter.CreateCounter<long>("rpg.fact_rows_written",
        description: "Outbox rows the facts took (one per upload or prefix advance for actions): the relay's share (F11).");

    private static readonly Counter<long> Published = Meter.CreateCounter<long>("rpg.fact_messages_published",
        description: "Kafka messages the sink produced for facts, republishes included (F12).");

    private static readonly Counter<long> Final = Meter.CreateCounter<long>("rpg.final_facts",
        description: "Runs' final facts written (spec economy-split E19, 5): one per ended run, RunVerified or RunRejected.");

    private static readonly Histogram<double> FinalDelay = Meter.CreateHistogram<double>("rpg.run_final_delay", unit: "s",
        description: "Spec run-completion 5: from a run's end to its final fact, once per run: how long players wait at the end.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [1, 2, 5, 10, 20, 30, 60, 120, 300, 900, 3600, 86400] });

    private static readonly Counter<long> Unreadable = Meter.CreateCounter<long>("rpg.verdict_facts_unreadable",
        description: "Verified battles whose stored verdict's facts did not read: their ActionVerified carries no Facts and they are not paid (spec economy-split, runbook).");

    private static KeyValuePair<string, object?> Type(string type) => new("type", type);

    /// <summary>A stored verdict's facts did not read (counted once its transaction commits).</summary>
    public static void VerdictFactsUnreadable() => FactTally.Record(() => Unreadable.Add(1));

    /// <param name="fact">verified | rejected.</param>
    /// <param name="reason">none (verified) | replay | operator.</param>
    public static void FinalFact(string fact, string reason) => FactTally.Record(() =>
        Final.Add(1, new KeyValuePair<string, object?>("fact", fact), new KeyValuePair<string, object?>("reason", reason)));

    /// <param name="fact">verified | rejected.</param>
    /// <param name="status">won | lost | abandoned | rejected: the run's status when its final fact was claimed.</param>
    public static void RunFinalDelay(string fact, string status, double seconds) => FactTally.Record(() =>
        FinalDelay.Record(seconds, new KeyValuePair<string, object?>("final", fact), new KeyValuePair<string, object?>("status", status)));

    public static void RowWritten(string type, int facts) => FactTally.Record(() =>
    {
        Rows.Add(1, Type(type));
        Written.Add(facts, Type(type));
    });

    public static void RowSkipped(string type) => FactTally.Record(() => Skipped.Add(1, Type(type)));

    public static void MessagesPublished(string type, int messages) => Published.Add(messages, Type(type));
}

/// <summary>
/// The fact counters of one transaction, recorded only once it commits (user 2026-12-07: every fact counter after the commit).
/// The writer of a transaction that writes facts opens one before it and commits it after its own commit:
/// <code>
/// using var facts = FactTally.Begin();
/// ... RunFacts writes in the transaction ...
/// await transaction.CommitAsync(ct);
/// facts.Commit();
/// </code>
/// Disposed without <see cref="Commit"/> (the transaction threw or rolled back), it drops what it held. It flows with the async
/// call (an <see cref="AsyncLocal{T}"/>), so the static fact writers need no parameter. A tally opened inside another joins it:
/// the outermost one owns the commit.
/// </summary>
public sealed class FactTally : IDisposable
{
    private static readonly AsyncLocal<FactTally?> CurrentTally = new();

    private readonly FactTally? _owner;
    private readonly List<Action> _pending = [];
    private bool _closed;

    private FactTally(FactTally? owner) => _owner = owner;

    /// <summary>Opens the tally of the transaction about to start (or joins the one already open).</summary>
    public static FactTally Begin()
    {
        if (CurrentTally.Value is { _closed: false } open)
        {
            return new FactTally(open);
        }

        var tally = new FactTally(null);
        CurrentTally.Value = tally;
        return tally;
    }

    /// <summary>Runs <paramref name="action"/> now, or when the open tally commits (dropped if it never does).</summary>
    public static void OnCommit(Action action) => Record(action);

    /// <summary>Counts now, or when the open tally commits.</summary>
    internal static void Record(Action count)
    {
        if (CurrentTally.Value is { _closed: false } open)
        {
            lock (open._pending)
            {
                open._pending.Add(count);
            }
        }
        else
        {
            count();
        }
    }

    /// <summary>The transaction committed: records what it held. A joined tally leaves that to its owner.</summary>
    public void Commit()
    {
        if (_owner is not null || _closed)
        {
            return;
        }

        Action[] counts;
        lock (_pending)
        {
            counts = [.. _pending];
            _pending.Clear();
        }

        foreach (var count in counts)
        {
            count();
        }
    }

    /// <summary>Drops what was held since the last commit (work rolled back to a savepoint). The owner's only.</summary>
    public void Discard()
    {
        if (_owner is null)
        {
            lock (_pending)
            {
                _pending.Clear();
            }
        }
    }

    public void Dispose()
    {
        if (_owner is not null || _closed)
        {
            return;
        }

        Discard();
        _closed = true;
        if (ReferenceEquals(CurrentTally.Value, this))
        {
            CurrentTally.Value = null;
        }
    }
}
