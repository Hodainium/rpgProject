using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Rpg.Hosting.Telemetry;

/// <summary>
/// Spec observability (PR 1 review, user 2026-12-12): the one telemetry setup every service runs, so the API's "no trace
/// backend" test (F1) covers the code all six run and they cannot drift. Shared: trace ids on console log lines (O6), the
/// service resource, exemplars on histograms (O4), ASP.NET Core metrics and spans (the health and metrics probes left out),
/// the runtime meter, the Prometheus scrape endpoint, <c>rpg_trace_export_enabled</c> (PR 3), and OTLP export to Tempo only when <see cref="EndpointKey"/> is set
/// (O2). Each service adds its own meters, sources and instrumentation through <paramref name="metrics"/> and
/// <paramref name="tracing"/>.
/// </summary>
public static class RpgTelemetry
{
    /// <summary>The OpenTelemetry standard variable; unset or blank = no trace export.</summary>
    public const string EndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>True when the service sends its spans to an OTLP endpoint (Tempo).</summary>
    public static bool ExportsTraces(IConfiguration configuration) => !string.IsNullOrWhiteSpace(configuration[EndpointKey]);

    public static OpenTelemetryBuilder AddRpgTelemetry(this WebApplicationBuilder builder, string serviceName,
        Action<MeterProviderBuilder> metrics, Action<TracerProviderBuilder> tracing, string? serviceVersion = null,
        string? serviceInstanceId = null)
    {
        builder.Logging.AddTraceIds();
        var export = ExportsTraces(builder.Configuration);
        return builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName, serviceVersion: serviceVersion, serviceInstanceId: serviceInstanceId))
            .WithMetrics(m =>
            {
                m.SetExemplarFilter(ExemplarFilterType.TraceBased)   // O4: a histogram point links to its trace
                    .AddAspNetCoreInstrumentation()
                    .AddMeter("System.Runtime")
                    .AddMeter(TraceExportMetrics.MeterName)   // PR 3: rpg_trace_export_enabled, for TracesNotExported
                    .AddMeter(Retention.RetentionMetrics.MeterName)   // spec data-retention 5: rpg_retention_*, rpg_db_table_bytes
                    .AddInstrumentation(sp => new TraceExportMetrics(sp.GetRequiredService<IMeterFactory>(), export));
                metrics(m);
                m.AddPrometheusExporter();
            })
            .WithTracing(t =>
            {
                t.AddAspNetCoreInstrumentation(o => o.Filter = IsTraced);
                tracing(t);
                if (export)
                {
                    t.AddOtlpExporter();
                }
            });
    }

    /// <summary>Every request but the probes: <c>/health</c> and the Prometheus scrape.</summary>
    public static bool IsTraced(HttpContext context) =>
        !context.Request.Path.StartsWithSegments("/health") && !context.Request.Path.StartsWithSegments("/metrics");
}
