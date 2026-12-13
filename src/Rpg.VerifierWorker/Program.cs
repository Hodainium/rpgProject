using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Rpg.VerifierWorker;
using Rpg.Hosting.Telemetry;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddVerifierWorker();
// The host waits for the running jobs: the consumer's grace period (Verifier:ShutdownGrace) plus a margin.
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(115));  // a step replay's timeout (90 s) plus a margin
// Spec observability: the shared setup (trace ids in logs, exemplars, OTLP to Tempo when configured) plus this service's own.
builder.AddRpgTelemetry("rpg-verifier-worker",
    metrics => metrics
        .AddHttpClientInstrumentation()
        .AddMeter(WorkerMetrics.MeterName),
    tracing => tracing
        .AddHttpClientInstrumentation()   // the input request continues the job's trace (spec economy-split 5)
        .AddSource(WorkerTrace.Source.Name),
    serviceInstanceId: Environment.MachineName);

var app = builder.Build();

// Instantiate the instruments so they are registered before the first scrape.
app.Services.GetRequiredService<WorkerMetrics>();

app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();
// The probes stay out of the request metrics, as in every other service (spec observability: ApiErrorRate would read a worker that is
// not ready yet, answering 503 to its probes, as a failing service).
app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" })).DisableHttpMetrics();
// Ready = the ruleset version is known and the consumers are attached (spec battle-verify 5). Runs being down does not make the
// worker unready: its jobs wait on the retry tiers (spec economy-split F17).
app.MapGet("/health/ready", (WorkerState state) => state.Ready
    ? Results.Ok(new { status = "Healthy", ruleset = state.RulesetVersion })
    : Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable)).DisableHttpMetrics();

app.Run();
