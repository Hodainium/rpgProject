using System.Diagnostics.Metrics;
using Rpg.Hosting.Facts;

namespace Rpg.Hosting.Tests;

/// <summary>
/// User 2026-12-07 (economy-split PR 3 review): every fact counter counts what a transaction committed. Inside a
/// <see cref="FactTally"/> the counts wait for its commit; a tally disposed without one (rolled back) counts nothing.
/// Each test uses its own fact type, so other tests' facts never mix in.
/// </summary>
public class FactTallyTests
{
    private sealed class Probe : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly string _type;
        private long _written, _rows, _skipped, _final;

        public Probe(string type)
        {
            _type = type;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == FactMetrics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var mine = false;
                foreach (var tag in tags)
                {
                    mine |= tag.Value as string == _type;
                }

                if (!mine)
                {
                    return;
                }

                switch (instrument.Name)
                {
                    case "rpg.facts_written": Interlocked.Add(ref _written, value); break;
                    case "rpg.fact_rows_written": Interlocked.Add(ref _rows, value); break;
                    case "rpg.facts_skipped": Interlocked.Add(ref _skipped, value); break;
                    case "rpg.final_facts": Interlocked.Add(ref _final, value); break;
                }
            });
            _listener.Start();
        }

        public (long Written, long Rows, long Skipped, long Final) Counts => (_written, _rows, _skipped, _final);

        public void Dispose() => _listener.Dispose();
    }

    private static string NewType() => "TallyTest" + Guid.NewGuid().ToString("N");

    [Fact]
    public void InsideATally_NothingCounts_UntilItCommits()
    {
        var type = NewType();
        using var probe = new Probe(type);
        using (var tally = FactTally.Begin())
        {
            FactMetrics.RowWritten(type, 3);
            FactMetrics.RowSkipped(type);
            FactMetrics.FinalFact("rejected", type);
            Assert.Equal((0, 0, 0, 0), probe.Counts);

            tally.Commit();
        }

        Assert.Equal((3, 1, 1, 1), probe.Counts);
    }

    [Fact]
    public void ATallyDisposedWithoutCommit_CountsNothing_AndTheNextOneStartsClean()
    {
        var type = NewType();
        using var probe = new Probe(type);
        using (FactTally.Begin())
        {
            FactMetrics.RowWritten(type, 5);   // the transaction then rolls back
        }

        using (var next = FactTally.Begin())
        {
            FactMetrics.RowWritten(type, 1);
            next.Commit();
        }

        Assert.Equal((1, 1, 0, 0), probe.Counts);
    }

    [Fact]
    public void ADiscard_DropsWhatWasRolledBackToASavepoint()
    {
        var type = NewType();
        using var probe = new Probe(type);
        using (var tally = FactTally.Begin())
        {
            FactMetrics.RowWritten(type, 2);
            tally.Discard();
            FactMetrics.RowSkipped(type);
            tally.Commit();
        }

        Assert.Equal((0, 0, 1, 0), probe.Counts);
    }

    [Fact]
    public async Task ANestedTally_JoinsTheOuter_WhichOwnsTheCommit_AcrossAwaits()
    {
        var type = NewType();
        using var probe = new Probe(type);
        using (var outer = FactTally.Begin())
        {
            await WriteInAnInnerTallyAsync(type);
            Assert.Equal((0, 0, 0, 0), probe.Counts);   // the inner commit leaves it to the outer one
            outer.Commit();
        }

        Assert.Equal((4, 1, 0, 0), probe.Counts);
    }

    private static async Task WriteInAnInnerTallyAsync(string type)
    {
        await Task.Yield();
        using var inner = FactTally.Begin();
        FactMetrics.RowWritten(type, 4);
        inner.Commit();
    }

    [Fact]
    public void OutsideATally_ItCountsAtOnce()
    {
        var type = NewType();
        using var probe = new Probe(type);
        FactMetrics.RowWritten(type, 1);
        Assert.Equal((1, 1, 0, 0), probe.Counts);
    }
}
