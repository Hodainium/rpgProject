using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Rpg.Analytics;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Migrations;
using Rpg.Verification;

// Spec game-analytics G1: the Analytics service on :5200. Its own database (ConnectionStrings:Analytics, analytics-postgres),
// the fact topics from Kafka, tokens from the same Keycloak realm. It never connects to the Runs database, and nothing in Runs
// calls it (F6). Nothing here connects during startup: the service starts while its dependencies are down.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.ConfigureHttpJsonOptions(o => RpgJson.Apply(o.SerializerOptions));
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Analytics")
    ?? throw new InvalidOperationException("ConnectionStrings:Analytics is not configured.")));
builder.Services.AddSingleton<AnalyticsMigrations>();
builder.Services.AddHostedService<StartupMigration<AnalyticsMigrations>>();
builder.Services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.Section);
builder.Services.AddOptions<AnalyticsOptions>().BindConfiguration(AnalyticsOptions.Section)
    .Validate(o => o.MaxAttempts >= 1 && o.MaxBatch >= 1 && o.RefreshInterval > TimeSpan.Zero && o.FastGapMs >= 0,
        "Analytics: MaxAttempts and MaxBatch at least 1, RefreshInterval positive, FastGapMs not negative.")
    .ValidateOnStart();

builder.Services.AddSingleton<AnalyticsMetrics>();
builder.Services.AddSingleton<IAuthMetrics>(sp => sp.GetRequiredService<AnalyticsMetrics>());
builder.Services.AddPlayerAuth();

builder.Services.AddSingleton<FactProjector>();
builder.Services.AddSingleton<FactParking>();
builder.Services.AddSingleton<FactRedrive>();
builder.Services.AddSingleton<FactConsumer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FactConsumer>());
builder.Services.AddSingleton<ViewRefresher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ViewRefresher>());
builder.Services.AddSingleton<AnalyticsMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AnalyticsMonitor>());

// Readiness: both dependencies are required (without them nothing is projected or served).
string[] ready = [AnalyticsHealth.ReadyTag];
builder.Services.AddHealthChecks()
    .AddCheck<AnalyticsPostgresCheck>("postgres", HealthStatus.Unhealthy, ready, TimeSpan.FromSeconds(3))
    .AddCheck<AnalyticsKafkaCheck>("kafka", HealthStatus.Unhealthy, ready);

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("rpg-analytics"))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddMeter("System.Runtime")
        .AddMeter(AnalyticsMetrics.MeterName)
        .AddPrometheusExporter())
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/metrics"))
            .AddSource(AnalyticsMetrics.Source.Name)
            .AddSource("Npgsql");
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            tracing.AddOtlpExporter();
        }
    });

var app = builder.Build();
app.Services.GetRequiredService<AnalyticsMetrics>();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapAnalyticsHealth();
app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();
app.MapAnalyticsEndpoints();

app.Run();

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
