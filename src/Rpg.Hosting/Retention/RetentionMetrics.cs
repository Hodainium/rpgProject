using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace Rpg.Hosting.Retention;

/// <summary>
/// Spec data-retention 5: the retention instruments, shared by every service that hosts <see cref="RetentionHost"/> (exported by
/// the shared telemetry setup). Labels are the service, the rule, the result and the table: fixed sets, never a player, run or
/// event id.
/// </summary>
public static class RetentionMetrics
{
    public const string MeterName = "Rpg.Retention";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> RowsTotal = Meter.CreateCounter<long>("rpg.retention_rows",
        description: "What each retention rule did (or, under Retention:DryRun, would do), per result.");

    private static readonly Histogram<double> Pass = Meter.CreateHistogram<double>("rpg.retention_pass", unit: "s",
        description: "Time per retention rule per pass.",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.5, 1, 5, 10, 30, 60, 120] });

    private static readonly ConcurrentDictionary<(string Service, string Rule), long> Backlogs = new();
    private static readonly ConcurrentDictionary<(string Service, string Rule), double> Successes = new();
    private static readonly ConcurrentDictionary<(string Service, string Table), long> TableSizes = new();

    static RetentionMetrics()
    {
        Meter.CreateObservableGauge("rpg.retention_backlog", () => Backlogs.Select(b =>
                new Measurement<long>(b.Value, Label("service", b.Key.Service), Label("rule", b.Key.Rule))),
            description: "Rows or runs a retention rule still has to do (counted up to 100,000).");
        Meter.CreateObservableGauge("rpg.retention_last_success_timestamp", () => Successes.Select(s =>
                new Measurement<double>(s.Value, Label("service", s.Key.Service), Label("rule", s.Key.Rule))), unit: "s",
            description: "Unix time of a retention rule's last complete pass (RetentionStalled).");
        Meter.CreateObservableGauge("rpg.db_table_bytes", () => TableSizes.Select(t =>
                new Measurement<long>(t.Value, Label("service", t.Key.Service), Label("table", t.Key.Table))),
            description: "pg_total_relation_size of the service's tables named in spec data-retention 1.1, sampled each retention pass.");
    }

    private static KeyValuePair<string, object?> Label(string name, string value) => new(name, value);

    public static void Rows(string service, string rule, string result, long rows)
    {
        if (rows > 0)
        {
            RowsTotal.Add(rows, Label("service", service), Label("rule", rule), Label("result", result));
        }
    }

    public static void PassDuration(string service, string rule, TimeSpan elapsed) =>
        Pass.Record(elapsed.TotalSeconds, Label("service", service), Label("rule", rule));

    public static void Backlog(string service, string rule, long rows) => Backlogs[(service, rule)] = rows;

    public static void Success(string service, string rule, DateTimeOffset at) =>
        Successes[(service, rule)] = at.ToUnixTimeMilliseconds() / 1000.0;

    public static void TableSize(string service, string table, long bytes) => TableSizes[(service, table)] = bytes;

    /// <summary>Tests: the last backlog a rule reported, or null.</summary>
    public static long? LastBacklog(string service, string rule) => Backlogs.TryGetValue((service, rule), out var rows) ? rows : null;

    /// <summary>Tests: the last size sampled for a table, or null.</summary>
    public static long? LastTableSize(string service, string table) =>
        TableSizes.TryGetValue((service, table), out var bytes) ? bytes : null;
}
