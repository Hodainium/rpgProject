using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Rpg.Analytics;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Lake;
using Rpg.Hosting.Migrations;
using Rpg.Hosting.Telemetry;

// Spec game-analytics G1: the Analytics service on :5200. Its own database (ConnectionStrings:Analytics, analytics-postgres),
// the fact topics from Kafka, tokens from the same Keycloak realm. It never connects to the Runs database, and nothing in Runs
// calls it (F6). Nothing here connects during startup: the service starts while its dependencies are down.
var builder = WebApplication.CreateBuilder(args);

// Spec data-lake DL13: a one-shot check of the fact archive (tools/lake.sh check), then exit; no part of the service starts.
if (args.Contains(LakeCheckCommand.Option))
{
    return await LakeCheckCommand.RunAsync(builder.Configuration, Console.Out, CancellationToken.None);
}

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
    .Validate(o => o.MaxAttempts >= 1 && o.MaxBatch >= 1 && o.RefreshInterval > TimeSpan.Zero && o.FastGapMs >= 0
                   && o.LeaderboardSize >= 1 && o.LeaderboardTtl > TimeSpan.Zero && !string.IsNullOrEmpty(o.RedisKeyPrefix)
                   && o.NowSnapshotTtl >= TimeSpan.Zero && o.ActiveWindow > TimeSpan.Zero && o.RunInProgressWindow > TimeSpan.Zero
                   && o.RollbackWindow > TimeSpan.Zero,
        "Analytics: MaxAttempts, MaxBatch and LeaderboardSize at least 1, RefreshInterval and LeaderboardTtl positive, FastGapMs not negative, RedisKeyPrefix set, NowSnapshotTtl not negative, the /now windows positive.")
    .Validate(o => o.Dashboard.Problem() is null, "Analytics:Dashboard: Authority and GrafanaUrl absolute http(s) URLs (or empty), ClientId set.")
    .ValidateOnStart();

builder.Services.AddSingleton<AnalyticsMetrics>();
builder.Services.AddSingleton<IAuthMetrics>(sp => sp.GetRequiredService<AnalyticsMetrics>());
builder.Services.AddPlayerAuth();

// G9, G17: Redis holds the leaderboards only, and never decides (F4): it degrades readiness, never fails it.
builder.Services.AddSingleton<AnalyticsRedis>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AnalyticsRedis>());
builder.Services.AddSingleton<Leaderboards>();
builder.Services.AddSingleton<NowSnapshots>();   // spec live-dashboard L7, F10: one snapshot per process at most every 5 s
builder.Services.AddSingleton<LiveFeed>();
builder.Services.AddSingleton<FactProjector>();
// Spec economy-split E14: the consumer loop, parking and redrive are shared (Rpg.Hosting); the projector is analytics' handler.
builder.Services.AddFactConsumer(sp =>
{
    var options = sp.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
    return new FactConsumerSettings<FactProjector>
    {
        Name = "analytics",
        ConsumerGroup = options.ConsumerGroup,
        Topics = [FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified],
        ClientId = "rpg-analytics",
        DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
        Migrations = sp.GetRequiredService<AnalyticsMigrations>(),
        Metrics = sp.GetRequiredService<AnalyticsMetrics>(),
        OffsetsTable = AnalyticsRetention.OffsetsTable,
        DeadLetterTopic = FactTopics.AnalyticsDeadLetter,
        DeadLetterClientId = "rpg-analytics-dlq",
        Source = AnalyticsMetrics.Source,
        SpanName = "analytics.project",
        Enabled = options.ConsumerEnabled,
        MaxBatch = options.MaxBatch,
        BatchWait = options.BatchWait,
        MaxAttempts = options.MaxAttempts,
        DownBackoffStart = options.DownBackoffStart,
        DownBackoffMax = options.DownBackoffMax,
    };
});
// Spec analytics-economy AE2, AE3 (slice 4k): one group per topic on the same host, each with its own parked table; the dead-letter
// topic, batching, attempts and backoff are the run consumer's.
builder.Services.AddSingleton<EconomyFactProjector>();
builder.Services.AddSingleton<ChallengeFactProjector>();
builder.Services.AddFactConsumer(sp => TableConsumer<EconomyFactProjector>(sp, "analytics-economy", AnalyticsConsumers.EconomyGroup,
    EconomyFactTopics.EconomyFacts, EconomyFactProjector.ParkedTable, o => o.EconomyConsumerEnabled));
builder.Services.AddFactConsumer(sp => TableConsumer<ChallengeFactProjector>(sp, "analytics-challenges",
    AnalyticsConsumers.ChallengesGroup, ChallengeFactTopics.ChallengeFacts, ChallengeFactProjector.ParkedTable,
    o => o.ChallengesConsumerEnabled));
// Spec data-lake DL9: the restore of each group from the fact archive (--restore-from-lake), never part of the running service.
builder.Services.AddSingleton<ILakeRestore, LakeRestore<FactProjector>>();
builder.Services.AddSingleton<ILakeRestore, LakeRestore<EconomyFactProjector>>();
builder.Services.AddSingleton<ILakeRestore, LakeRestore<ChallengeFactProjector>>();
builder.Services.AddOptions<LakeOptions>().BindConfiguration(LakeOptions.Section);
builder.Services.AddSingleton<ViewRefresher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ViewRefresher>());
builder.Services.AddSingleton<AnalyticsMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AnalyticsMonitor>());

// Spec data-retention DR5, DR9: Analytics' data never expires; only its processed-event rows do, on the shared retention job.
builder.Services.AddAnalyticsRetention();

// Readiness: Postgres and Kafka are required (without them nothing is projected or served); Redis only degrades it (the
// leaderboards are then served from Postgres).
string[] ready = [AnalyticsHealth.ReadyTag];
builder.Services.AddHealthChecks()
    .AddCheck<AnalyticsPostgresCheck>("postgres", HealthStatus.Unhealthy, ready, TimeSpan.FromSeconds(3))
    .AddCheck<AnalyticsKafkaCheck>("kafka", HealthStatus.Unhealthy, ready)
    .AddCheck<AnalyticsRedisCheck>("redis", HealthStatus.Degraded, ready);

// Spec observability: the shared setup (trace ids in logs, exemplars, OTLP to Tempo when configured) plus this service's own.
builder.AddRpgTelemetry("rpg-analytics",
    metrics => metrics.AddMeter(AnalyticsMetrics.MeterName),
    tracing => tracing.AddSource(AnalyticsMetrics.Source.Name).AddSource("Npgsql"));

var app = builder.Build();

// Spec data-lake DL9: the restore uses the service's own registrations, then exits; the host never starts, so nothing consumes.
if (args.Contains(LakeRestoreCommand.Option))
{
    await using (app)
    {
        return await AnalyticsRestore.RunAsync(app.Services, Console.Out, CancellationToken.None);
    }
}

app.Services.GetRequiredService<AnalyticsMetrics>();
var dashboard = DashboardSite.Resolve(app);   // spec live-dashboard L3: null without Analytics:DashboardPath

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseDashboardFiles(dashboard);   // anonymous files, never under /api, /health or /metrics
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseServiceTokenGuard();   // spec player-auth A6: a service client's token (the verifier's) is no player here either

app.MapAnalyticsHealth();
app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();
app.MapAnalyticsEndpoints();
app.MapDashboardSite(dashboard);   // dashboard-config and the page fallback, after every API route (F14)

app.Run();
return 0;

static FactConsumerSettings<T> TableConsumer<T>(IServiceProvider sp, string name, string group, string topic, string parkedTable,
    Func<AnalyticsOptions, bool> enabled) where T : TableFactProjector
{
    var options = sp.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
    return new FactConsumerSettings<T>
    {
        Name = name,
        ConsumerGroup = group,
        Topics = [topic],
        ClientId = "rpg-" + name,
        DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
        Migrations = sp.GetRequiredService<AnalyticsMigrations>(),
        Metrics = sp.GetRequiredService<AnalyticsMetrics>().For(parkedTable),
        ParkedTable = parkedTable,
        OffsetsTable = AnalyticsRetention.OffsetsTable,
        DeadLetterTopic = FactTopics.AnalyticsDeadLetter,
        DeadLetterClientId = "rpg-analytics-dlq",
        Source = AnalyticsMetrics.Source,
        SpanName = "analytics.project",
        Enabled = enabled(options),
        MaxBatch = options.MaxBatch,
        BatchWait = options.BatchWait,
        MaxAttempts = options.MaxAttempts,
        DownBackoffStart = options.DownBackoffStart,
        DownBackoffMax = options.DownBackoffMax,
    };
}

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
