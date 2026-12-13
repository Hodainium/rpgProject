using System.Diagnostics.Metrics;

namespace Rpg.Hosting.Telemetry;

/// <summary>
/// Spec observability PR 3 (D11, user 2026-12-13): <c>rpg_trace_export_enabled</c>, 1 when the service sends its spans to an
/// OTLP endpoint, 0 when export is off (<see cref="RpgTelemetry.EndpointKey"/> unset). Export is opt-in, so the
/// <c>TracesNotExported</c> alert reads it to judge only the services that should be in Tempo's span metrics.
/// Created by <see cref="RpgTelemetry.AddRpgTelemetry"/> as metrics instrumentation, so it lives as long as the meter provider.
/// </summary>
public sealed class TraceExportMetrics
{
    public const string MeterName = "Rpg.Hosting.Telemetry";

    public TraceExportMetrics(IMeterFactory meterFactory, bool exportEnabled)
    {
        var meter = meterFactory.Create(MeterName);
        var value = exportEnabled ? 1 : 0;
        meter.CreateObservableGauge("rpg.trace_export_enabled", () => value,
            description: "1 when this service exports its spans over OTLP (Tempo), 0 when export is off");
    }
}
