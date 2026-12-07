using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Auth;
using Rpg.GameServerApi.Battle;
using Rpg.GameServerApi.Cards;
using Rpg.GameServerApi.Economy;
using Rpg.GameServerApi.Health;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Ops;
using Rpg.GameServerApi.Outbox;
using Rpg.GameServerApi.Presence;
using Rpg.GameServerApi.RateLimiting;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.GameServerApi.Uploads;
using Rpg.Hosting.Auth;

var builder = WebApplication.CreateBuilder(args);
// Spec economy-rewards 8.1: Economy:SeedFile names a JSON file shaped like configuration (Economy:SeedRules), loaded last.
if (builder.Configuration["Economy:SeedFile"] is { Length: > 0 } seedFile)
{
    builder.Configuration.AddJsonFile(Path.GetFullPath(seedFile, builder.Environment.ContentRootPath), optional: false);
}

var buildInfo = new BuildInfo();

builder.Services.AddSingleton(buildInfo);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.ConfigureHttpJsonOptions(o => RpgJson.Apply(o.SerializerOptions));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<PostgresUnavailableHandler>();
// A malformed body is a 400 ProblemDetails in every environment (Development would otherwise throw).
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

// Dependencies. None of these connect during startup, so the server starts even when the stack is down.
builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.")));
builder.Services.AddSingleton<RedisConnection>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RedisConnection>());
// Spec kafka-jobs: the verification jobs' broker (Kafka API; Redpanda locally).
builder.Services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.Section);
builder.Services.AddSingleton<KafkaConnection>();
builder.Services.AddSingleton<IOutboxKafka>(sp => sp.GetRequiredService<KafkaConnection>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<KafkaConnection>());

// Runs (spec server-authority Part A). Migrations run in the background and again before the first query.
builder.Services.AddOptions<SeedOptions>().BindConfiguration(SeedOptions.Section)
    .Validate(o => o.Secret.Length >= 32, "Seeds:Secret must be at least 32 characters (user-secrets in development).")
    .ValidateOnStart();
builder.Services.AddOptions<RulesetOptions>().BindConfiguration(RulesetOptions.Section);
builder.Services.AddSingleton<MigrationRunner>();
builder.Services.AddHostedService<Rpg.Hosting.Migrations.StartupMigration<MigrationRunner>>();
builder.Services.AddSingleton<FloorSeeds>();
builder.Services.AddSingleton<RulesetPolicy>();
builder.Services.AddSingleton<RunStore>();
builder.Services.AddSingleton<RunSummaryCache>();
builder.Services.AddOptions<MonitorOptions>().BindConfiguration(MonitorOptions.Section);
builder.Services.AddHostedService<RunsInProgressMonitor>();

// Part B: bearer tokens (spec player-auth: Keycloak's, checked locally against its JWKS), the action log, battle sessions,
// presence and rate limits.
builder.Services.AddSingleton<IAuthMetrics>(sp => sp.GetRequiredService<RpgMetrics>());
builder.Services.AddPlayerAuth();
builder.Services.AddOptions<RunOptions>().BindConfiguration(RunOptions.Section);
builder.Services.AddOptions<RunVerifyOptions>().BindConfiguration(RunVerifyOptions.Section);
builder.Services.AddSingleton<BattleSessionCache>();
// Slice 3 (spec battle-verify): the queue and backlog gauges. Slice 4 (spec settlement-outbox): the outbox relay carries
// verify jobs to Kafka (spec kafka-jobs; its only job since spec drop-kafka); the wallet read model.
builder.Services.AddSingleton<BattleVerifyMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BattleVerifyMonitor>());
// Spec economy-split E14: the relay, store and sink are shared (Rpg.Hosting); the table is migrated by Runs' runner and the
// routing (the run fact topics, the step jobs) is Runs' own.
builder.Services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.Section);
builder.Services.AddSingleton<IOutboxMetrics>(sp => sp.GetRequiredService<RpgMetrics>());
builder.Services.AddSingleton(sp => new OutboxStore(sp.GetRequiredService<NpgsqlDataSource>(),
    sp.GetRequiredService<MigrationRunner>()));
builder.Services.AddSingleton(RunsOutbox.Routing);
builder.Services.AddSingleton<IOutboxSink, KafkaOutboxSink>();
builder.Services.AddSingleton<OutboxRelay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxRelay>());
builder.Services.AddSingleton<OutboxMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxMonitor>());
// Spec kafka-jobs 4.1 (F20): writes a step's job again only when it is provably gone from Kafka.
builder.Services.AddOptions<StaleStepOptions>().BindConfiguration(StaleStepOptions.Section);
builder.Services.AddSingleton<StaleStepSweeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StaleStepSweeper>());
// Spec economy-split E4, E5: the verifier pool is stateless. Runs serves each step's input (the internal endpoint) and applies
// the workers' results from verify.verdicts (the shared consumer host, its own parked table and dead-letter topic).
builder.Services.AddStepVerification();
// Spec economy-split E3 (PR 3): Economy pays verified battles from run.verified (group rpg-economy-runs). Hosted here until
// Economy is its own service (PR 4).
builder.Services.AddRunPayouts();
// Spec game-analytics G12: the one-time, throttled backfill of the run facts before the cutover (started by an operator).
builder.Services.AddOptions<BackfillOptions>().BindConfiguration(BackfillOptions.Section)
    .Validate(o => o.BatchRuns >= 1 && o.MaxUnpublished >= 0 && o.Interval > TimeSpan.Zero && o.IdlePoll > TimeSpan.Zero
                   && o.CutoverMargin >= TimeSpan.Zero && o.MaxOutboxAge >= TimeSpan.Zero,
        "Backfill: BatchRuns at least 1, IdlePoll positive, the rest not negative.")
    .ValidateOnStart();
builder.Services.AddSingleton<FactBackfill>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FactBackfill>());
builder.Services.AddSingleton<FinalFactBackfill>();   // spec economy-split E19: RunRejected for runs rejected before PR 3
builder.Services.AddHostedService(sp => sp.GetRequiredService<FinalFactBackfill>());
builder.Services.AddOptions<EconomyOptions>().BindConfiguration(EconomyOptions.Section);
builder.Services.AddHostedService<RewardRuleSeeder>();
builder.Services.AddSingleton<WalletStore>();
// Spec card-collection: the card catalog, the account's cards, pack opening, dust and craft.
builder.Services.AddOptions<CardOptions>().BindConfiguration(CardOptions.Section)
    .Validate(o => o.MaxPacksPerBuy >= 1, "Cards:MaxPacksPerBuy must be at least 1 (spec pack-shop 3.4).")
    .ValidateOnStart();
builder.Services.AddSingleton<Rpg.Economy.Cards.CardStore>();
builder.Services.AddSingleton<CatalogCache>();
builder.Services.AddSingleton<CardSeedState>();
builder.Services.AddHostedService<CardSeeder>();
builder.Services.AddHostedService<CardsOwnedMonitor>();
builder.Services.AddSingleton<PackRefunds>();   // spec pack-shop 2.5: POST /packs/refunds (the Open packs page), no timer
builder.Services.AddSingleton<WalletCache>();
builder.Services.AddSingleton<PresenceTracker>();
builder.Services.AddHostedService<PresenceMonitor>();
builder.Services.AddOptions<RateLimitOptions>().BindConfiguration(RateLimitOptions.Section);
builder.Services.AddSingleton<RateLimiter>();
// Spec upload-compression: request decompression and per-endpoint body limits.
builder.Services.AddUploads();

// Readiness policy (spec project-skeleton, section 4): Postgres and Kafka are required, Redis only degrades.
string[] ready = [HealthEndpoints.ReadyTag];
builder.Services.AddHealthChecks()
    .AddCheck<PostgresHealthCheck>("postgres", HealthStatus.Unhealthy, ready, TimeSpan.FromSeconds(2))
    .AddCheck<RedisHealthCheck>("redis", HealthStatus.Degraded, ready, TimeSpan.FromSeconds(1))
    .AddCheck<KafkaHealthCheck>("kafka", HealthStatus.Unhealthy, ready, TimeSpan.FromSeconds(1));
builder.Services.Configure<HealthCheckPublisherOptions>(o =>
{
    o.Delay = TimeSpan.FromSeconds(2);
    o.Period = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<RpgMetrics>();
builder.Services.AddSingleton<IHealthCheckPublisher, DependencyHealthPublisher>();

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(BuildInfo.ServiceName, serviceVersion: buildInfo.Version))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddMeter("System.Runtime")
        .AddMeter(RpgMetrics.MeterName)
        .AddMeter(FactMetrics.MeterName)   // spec game-analytics 5.1
        .AddPrometheusExporter())
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/metrics"))
            .AddHttpClientInstrumentation()
            .AddSource(OutboxRelay.Source.Name)
            .AddSource(VerdictConsumerOptions.Source.Name)
            .AddSource(EconomyRunsOptions.Source.Name)
            .AddSource("Npgsql")  // Npgsql's built-in ActivitySource
            // Spec server-authority 5: Redis spans. The multiplexer connects in the background, so attach it then.
            .AddRedisInstrumentation()
            .ConfigureRedisInstrumentation((sp, instrumentation) =>
                sp.GetRequiredService<RedisConnection>().WhenConnected(m => instrumentation.AddConnection(m)));
        // No trace backend in compose yet (slice 6); export only when an OTLP endpoint is configured.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            tracing.AddOtlpExporter();
        }
    });

var app = builder.Build();
Rpg.Verification.RunFacts.Logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Rpg.Verification.RunFacts");   // unreadable verdict facts

// Instantiate the custom instruments so they are registered before the first scrape.
app.Services.GetRequiredService<RpgMetrics>();

app.UseExceptionHandler();
app.UseStatusCodePages();
// Spec upload-compression 2.3: routing first, so the upload gate knows each endpoint's body limit; authentication and
// authorization before the gate (neither reads the body), so an anonymous request is refused before anything is inflated;
// then the gate, request decompression and the bounded body read, before the endpoints read the body.
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
// Spec economy-split E11 (player-auth A6): the verifier's service account lives in the player realm and its token passes the
// realm's checks (issuer, audience, a uuid sub), so every player endpoint would take it for a player and a run start would
// create a players row for it. Only a token issued to a player client (azp) is a player's; any other is refused 403
// everywhere but /internal/** (Rpg.Hosting's ServiceTokenGuard, shared with Analytics).
app.UseServiceTokenGuard();
app.UsePresence();   // before the upload gate: a refused upload still counts as presence
app.UseUploads();

app.MapHealthEndpoints();
app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();

app.MapGet("/api/v1/info", (BuildInfo build, TimeProvider clock) =>
    new ServerInfoResponse(BuildInfo.ServiceName, build.Version, clock.GetUtcNow()));
app.MapAuthEndpoints();
app.MapRunEndpoints();
app.MapWalletEndpoints();
app.MapRewardRuleEndpoints();
app.MapCardEndpoints();
app.MapPresenceEndpoints();
app.MapRedriveEndpoints();
app.MapRunRejectEndpoints();   // spec economy-split E19
app.MapInternalStepEndpoints();
app.MapBackfillEndpoints();

app.Run();

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
