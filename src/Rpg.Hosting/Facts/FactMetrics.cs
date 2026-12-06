using System.Diagnostics.Metrics;

namespace Rpg.Hosting.Facts;

/// <summary>
/// The fact instruments of spec game-analytics 5.1, shared by every service that writes or publishes facts (in Rpg.Hosting
/// since spec economy-split E14: the outbox's Kafka sink counts what it publishes). Hosts export them with <c>AddMeter(FactMetrics.MeterName)</c>. Labels are the fact type only, a fixed set.
/// The written and skipped counters count inserts inside the caller's transaction: one that later rolls back still counted
/// (rare: a failed commit), so they are an upper bound; the outbox table is the exact count.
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

    private static KeyValuePair<string, object?> Type(string type) => new("type", type);

    public static void RowWritten(string type, int facts)
    {
        Rows.Add(1, Type(type));
        Written.Add(facts, Type(type));
    }

    public static void RowSkipped(string type) => Skipped.Add(1, Type(type));

    public static void MessagesPublished(string type, int messages) => Published.Add(messages, Type(type));
}
