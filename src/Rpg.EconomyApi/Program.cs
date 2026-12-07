using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Rpg.Contracts.Serialization;
using Rpg.EconomyApi;
using Rpg.Economy.Cards;
using Rpg.Hosting.Migrations;

// Spec economy-split E1: the Economy service on :5400. Its own database (ConnectionStrings:Economy, economy-postgres), the run fact
// topics from Kafka, tokens from the same Keycloak realm, its caches under economy: in the shared Redis (E17). It never connects
// to the Runs database (the one-time copy aside, --copy-from); Runs calls it (run start, fence) and it asks Runs only for a run
// lock's orphan check (E8). Nothing here connects during startup: the service starts while its dependencies are down.
var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration[$"{EconomyOptions.Section}:SeedFile"] is { Length: > 0 } seedFile)
{
    // Spec economy-rewards 8.1: a JSON file shaped like configuration (Economy:SeedRules), loaded last.
    builder.Configuration.AddJsonFile(Path.GetFullPath(seedFile, builder.Environment.ContentRootPath), optional: false);
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.ConfigureHttpJsonOptions(o => RpgJson.Apply(o.SerializerOptions));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<PostgresUnavailableHandler>();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Economy")
    ?? throw new InvalidOperationException("ConnectionStrings:Economy is not configured.")));
builder.Services.AddSingleton<EconomyMigrations>();
builder.Services.AddHostedService<StartupMigration<EconomyMigrations>>();
builder.Services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.Section);
builder.Services.AddOptions<EconomyOptions>().BindConfiguration(EconomyOptions.Section);
builder.Services.AddOptions<CardOptions>().BindConfiguration(CardOptions.Section)
    .Validate(o => o.MaxPacksPerBuy >= 1, "Cards:MaxPacksPerBuy must be at least 1 (spec pack-shop 3.4).")
    .ValidateOnStart();
builder.Services.AddOptions<MonitorOptions>().BindConfiguration(MonitorOptions.Section);
builder.Services.AddOptions<SettlementOptions>().BindConfiguration(SettlementOptions.Section);
// Spec economy-challenges 1.2: the clock offset is a Development tool, ignored (loudly) anywhere else.
builder.Services.AddOptions<SettlementOptions>().PostConfigure<IHostEnvironment, ILoggerFactory>((options, environment, logs) =>
{
    if (options.CycleClockOffset != TimeSpan.Zero && !environment.IsDevelopment())
    {
        logs.CreateLogger("Settlement").LogWarning(
            "Settlement:CycleClockOffset ({Offset}) is ignored outside Development (environment: {Environment})",
            options.CycleClockOffset, environment.EnvironmentName);
        options.CycleClockOffset = TimeSpan.Zero;
    }
});
builder.Services.AddOptions<EconomyRunsOptions>().BindConfiguration(EconomyRunsOptions.Section)
    .Validate(o => o.MaxBatch >= 1 && o.MaxAttempts >= 1, "EconomyRuns: MaxBatch and MaxAttempts at least 1.")
    .ValidateOnStart();
builder.Services.AddOptions<RunsOptions>().BindConfiguration(RunsOptions.Section)
    .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) && o.Timeout > TimeSpan.Zero && o.OrphanAfter > TimeSpan.Zero
                   && (string.IsNullOrWhiteSpace(o.TokenEndpoint) || Uri.TryCreate(o.TokenEndpoint, UriKind.Absolute, out _)),
        "Runs: BaseUrl an absolute URL, TokenEndpoint empty or absolute, Timeout and OrphanAfter positive.")
    .ValidateOnStart();

builder.Services.AddSingleton<EconomyMetrics>();
builder.Services.AddSingleton<IAuthMetrics>(sp => sp.GetRequiredService<EconomyMetrics>());
builder.Services.AddPlayerAuth();

// E17: the caches; Redis never decides.
builder.Services.AddSingleton<EconomyRedis>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EconomyRedis>());
builder.Services.AddSingleton<WalletCache>();
builder.Services.AddSingleton<CatalogCache>();

// E8, E11: Runs, for a run lock's orphan check, with Economy's own client-credentials token.
builder.Services.AddHttpClient(ClientCredentialsTokens.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddHttpClient(RunsClient.HttpClientName);
builder.Services.AddSingleton<RunsTokens>();
builder.Services.AddSingleton<RunsClient>();
builder.Services.AddSingleton<EconomyAccounts>();
builder.Services.AddSingleton<AccountSchema>(sp => sp.GetRequiredService<EconomyAccounts>());

// The account, card and reward code (Rpg.Economy) over Economy's own tables.
builder.Services.AddSingleton<CardStore>();
builder.Services.AddSingleton<CardSeedState>();
builder.Services.AddHostedService<CardSeeder>();
builder.Services.AddHostedService<RewardRuleSeeder>();
builder.Services.AddSingleton<PackRefunds>();
builder.Services.AddSingleton<WalletStore>();
builder.Services.AddSingleton<RunLocks>();
builder.Services.AddHostedService<EconomyMonitor>();
builder.Services.AddSingleton<EconomyLagMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EconomyLagMonitor>());

// E3, E8, E14: payouts from run.verified and the run locks from run.facts, through the shared consumer host.
builder.Services.AddSingleton<RunFactsHandler>();
builder.Services.AddFactConsumer(RunFactsHandler.Settings);
builder.Services.AddSingleton<RunLockFactsHandler>();
builder.Services.AddFactConsumer(RunFactsHandler.LockSettings);   // never paused with settlement

// Readiness: Postgres is required; Redis only degrades it. Kafka is not: without it payouts wait, and every request is served.
string[] ready = [EconomyHealth.ReadyTag];
builder.Services.AddHealthChecks()
    .AddCheck<EconomyPostgresCheck>("postgres", HealthStatus.Unhealthy, ready, TimeSpan.FromSeconds(3))
    .AddCheck<CatalogSeededCheck>("catalog", HealthStatus.Unhealthy, ready)
    .AddCheck<EconomyRedisCheck>("redis", HealthStatus.Degraded, ready, TimeSpan.FromSeconds(1));
builder.Services.Configure<HealthCheckPublisherOptions>(o =>
{
    o.Delay = TimeSpan.FromSeconds(2);
    o.Period = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<IHealthCheckPublisher, EconomyHealthPublisher>();

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("rpg-economy"))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddMeter("System.Runtime")
        .AddMeter(EconomyMetrics.MeterName)
        .AddPrometheusExporter())
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/metrics"))
            .AddHttpClientInstrumentation()
            .AddSource(EconomyRunsOptions.Source.Name)
            .AddSource("Npgsql");
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            tracing.AddOtlpExporter();
        }
    });

var app = builder.Build();

// E12, 2.6: the one-time copy from the Runs database, instead of serving.
if (CopyCommand.Requested(args))
{
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Rpg.EconomyApi.Copy");
    try
    {
        var copySource = CopyCommand.SourceFrom(args, app.Configuration)!;
        await CopyCommand.RunAsync(copySource, app.Services.GetRequiredService<NpgsqlDataSource>(),
            app.Services.GetRequiredService<EconomyMigrations>(), TimeProvider.System, logger, CancellationToken.None);
        return 0;
    }
    catch (CopyRefusedException ex)
    {
        logger.LogError("The copy was refused: {Reason}", ex.Message);
        return 2;
    }
}

app.Services.GetRequiredService<EconomyMetrics>();
app.Services.GetRequiredService<CatalogCache>().Start();   // before the hosted services start the Redis connection
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseServiceTokenGuard();   // spec player-auth A6: a service client's token is no player's here either (but /internal/**)

app.MapEconomyHealth();
app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();
app.MapCardEndpoints();
app.MapEconomyEndpoints();

app.Run();
return 0;

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
