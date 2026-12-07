using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Rpg.VerifierWorker;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddVerifierWorker();
// The host waits for the running jobs: the consumer's grace period (Verifier:ShutdownGrace) plus a margin.
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(115));  // a step replay's timeout (90 s) plus a margin
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("rpg-verifier-worker", serviceInstanceId: Environment.MachineName))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddMeter("System.Runtime")
        .AddHttpClientInstrumentation()
        .AddMeter(WorkerMetrics.MeterName)
        .AddPrometheusExporter())
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/metrics"))
            .AddHttpClientInstrumentation()   // the input request continues the job's trace (spec economy-split 5)
            .AddSource(WorkerTrace.Source.Name);
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            tracing.AddOtlpExporter();
        }
    });

var app = builder.Build();

// Instantiate the instruments so they are registered before the first scrape.
app.Services.GetRequiredService<WorkerMetrics>();

app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();
app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" }));
// Ready = the ruleset version is known and the consumers are attached (spec battle-verify 5). Runs being down does not make the
// worker unready: its jobs wait on the retry tiers (spec economy-split F17).
app.MapGet("/health/ready", (WorkerState state) => state.Ready
    ? Results.Ok(new { status = "Healthy", ruleset = state.RulesetVersion })
    : Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable));

app.Run();
