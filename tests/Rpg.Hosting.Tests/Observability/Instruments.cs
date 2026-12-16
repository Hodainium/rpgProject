using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace Rpg.Hosting.Tests.Observability;

/// <summary>One instrument as Prometheus sees it: its base name and every series name the exporter makes of it.</summary>
public sealed record ExportedInstrument(string Meter, string Instrument, string BaseName, IReadOnlyList<string> SeriesNames);

/// <summary>
/// Spec observability 6.1: every instrument the services publish (the gateway's too, spec api-gateway 5.1), collected with a <see cref="MeterListener"/> over their
/// metrics classes (never by grepping source), and named the way OpenTelemetry's Prometheus exporter names them: dots to
/// underscores, the unit appended (<c>s</c> → <c>_seconds</c>, <c>By</c> → <c>_bytes</c>), counters <c>_total</c>, histograms
/// <c>_bucket</c>, <c>_sum</c>, <c>_count</c>.
/// </summary>
public static class Instruments
{
    private static readonly string[] Meters =
    [
        Rpg.GameServerApi.Observability.RpgMetrics.MeterName,
        Rpg.VerifierWorker.WorkerMetrics.MeterName,
        Rpg.EconomyApi.EconomyMetrics.MeterName,
        Rpg.Inbox.InboxMetrics.MeterName,
        Rpg.Challenges.ChallengeMetrics.MeterName,
        Rpg.Analytics.AnalyticsMetrics.MeterName,
        Rpg.Gateway.Observability.GatewayMetrics.MeterName,
        Rpg.Hosting.Facts.FactMetrics.MeterName,
        Rpg.Hosting.Telemetry.TraceExportMetrics.MeterName,
        Rpg.Hosting.Retention.RetentionMetrics.MeterName,
    ];

    public static IReadOnlyList<ExportedInstrument> All() => Lazy.Value;

    private static readonly Lazy<IReadOnlyList<ExportedInstrument>> Lazy = new(Collect);

    private static IReadOnlyList<ExportedInstrument> Collect()
    {
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var factory = services.GetRequiredService<IMeterFactory>();
        var found = new List<Instrument>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (Meters.Contains(instrument.Meter.Name))
            {
                lock (found)
                {
                    found.Add(instrument);
                }
            }
        };
        listener.Start();

        // The metrics classes create their instruments in their constructors; FactMetrics' are static.
        _ = new Rpg.GameServerApi.Observability.RpgMetrics(factory, new Rpg.GameServerApi.Observability.BuildInfo());
        _ = new Rpg.VerifierWorker.WorkerMetrics(factory);
        _ = new Rpg.EconomyApi.EconomyMetrics(factory);
        _ = new Rpg.Inbox.InboxMetrics(factory);
        _ = new Rpg.Challenges.ChallengeMetrics(factory);
        _ = new Rpg.Analytics.AnalyticsMetrics(factory);
        _ = new Rpg.Gateway.Observability.GatewayMetrics(factory, new Rpg.Gateway.Observability.BuildInfo());
        _ = new Rpg.Hosting.Telemetry.TraceExportMetrics(factory, exportEnabled: true);   // every service, from AddRpgTelemetry
        RuntimeHelpers.RunClassConstructor(typeof(Rpg.Hosting.Facts.FactMetrics).TypeHandle);   // published at Start if already run
        RuntimeHelpers.RunClassConstructor(typeof(Rpg.Hosting.Retention.RetentionMetrics).TypeHandle);   // static too
        lock (found)
        {
            return [.. found.Select(Export).DistinctBy(i => i.BaseName).OrderBy(i => i.BaseName, StringComparer.Ordinal)];
        }
    }

    private static ExportedInstrument Export(Instrument instrument)
    {
        var name = instrument.Name.Replace('.', '_');
        var unit = instrument.Unit switch
        {
            null or "" => null,
            "s" => "seconds",
            "By" => "bytes",
            var other => throw new InvalidOperationException(
                $"{instrument.Name}: unit '{other}' has no mapping here; add how the Prometheus exporter names it"),
        };
        if (unit is not null && !name.EndsWith("_" + unit, StringComparison.Ordinal))
        {
            name += "_" + unit;
        }

        var type = instrument.GetType();
        var generic = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        IReadOnlyList<string> series =
            generic == typeof(Counter<>) || generic == typeof(ObservableCounter<>) ? [name + "_total"]
            : generic == typeof(Histogram<>) ? [name + "_bucket", name + "_sum", name + "_count"]
            : [name];   // gauges and up-down counters
        var baseName = generic == typeof(Counter<>) || generic == typeof(ObservableCounter<>) ? name + "_total" : name;
        return new ExportedInstrument(instrument.Meter.Name, instrument.Name, baseName, series);
    }
}
