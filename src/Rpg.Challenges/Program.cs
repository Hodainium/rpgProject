using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Rpg.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Migrations;
using Rpg.Hosting.Outbox;

// Spec challenges J2 (slice 4j): the Challenges service on :5300. Its own database (ConnectionStrings:Challenges,
// challenges-postgres), the verified run facts from Kafka (run.verified), tokens from the same Keycloak realm, its own outbox to
// challenge.facts. It calls no other service and never connects to another service's database; the game reaches it through the
// API's ChallengesProxy (J13). Nothing here connects during startup: the service starts while its dependencies are down.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.ConfigureHttpJsonOptions(o => RpgJson.Apply(o.SerializerOptions));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<PostgresUnavailableHandler>();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Challenges")
    ?? throw new InvalidOperationException("ConnectionStrings:Challenges is not configured.")));
builder.Services.AddSingleton<ChallengeMigrations>();
builder.Services.AddHostedService<StartupMigration<ChallengeMigrations>>();
builder.Services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.Section);
builder.Services.AddOptions<ChallengeOptions>().BindConfiguration(ChallengeOptions.Section)
    .Validate(o => o.WeeklyCount >= 0 && o.WeeklyPartySize >= 1 && o.MaxBatch >= 1 && o.MaxAttempts >= 1 && o.BatchWait >= TimeSpan.Zero
                   && o.MonitorInterval > TimeSpan.Zero && o.DownBackoffStart > TimeSpan.Zero && o.DownBackoffMax >= o.DownBackoffStart,
        "Challenges: WeeklyCount 0 or more, WeeklyPartySize, MaxBatch and MaxAttempts at least 1, MonitorInterval and the backoff positive.")
    .ValidateOnStart();

builder.Services.AddSingleton<ChallengeMetrics>();
builder.Services.AddSingleton<IAuthMetrics>(sp => sp.GetRequiredService<ChallengeMetrics>());
builder.Services.AddPlayerAuth();

builder.Services.AddSingleton<ChallengeStore>();
builder.Services.AddSingleton<ChallengeSeeder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChallengeSeeder>());

// J12, J14: ChallengeCompleted is written to challenge_outbox in the transaction that records the completion; the shared relay
// publishes it to challenge.facts (which Challenges creates) with Challenges' own producer. Kafka down: the facts wait (F8).
builder.Services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.Section);
builder.Services.AddSingleton<ChallengeKafka>();
builder.Services.AddSingleton<IOutboxKafka>(sp => sp.GetRequiredService<ChallengeKafka>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChallengeKafka>());   // before the relay: stopped after it
builder.Services.AddSingleton<IOutboxMetrics>(sp => sp.GetRequiredService<ChallengeMetrics>());
builder.Services.AddSingleton(sp => new OutboxStore(sp.GetRequiredService<NpgsqlDataSource>(),
    sp.GetRequiredService<ChallengeMigrations>(), ChallengeFactsHandler.OutboxTable));
builder.Services.AddSingleton(ChallengeOutbox.Routing);
builder.Services.AddSingleton<IOutboxSink, KafkaOutboxSink>();
builder.Services.AddSingleton<OutboxRelay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxRelay>());

// J1, J14: the consumer loop, parking and redrive are shared (Rpg.Hosting); the handler is Challenges' (2.2).
builder.Services.AddSingleton<ChallengeFactsHandler>();
builder.Services.AddFactConsumer(sp =>
{
    var options = sp.GetRequiredService<IOptions<ChallengeOptions>>().Value;
    return new FactConsumerSettings<ChallengeFactsHandler>
    {
        Name = "challenges",
        ConsumerGroup = ChallengeConsumers.Group,
        Topics = [FactTopics.RunVerified],
        ClientId = "rpg-challenges",
        DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
        Migrations = sp.GetRequiredService<ChallengeMigrations>(),
        Metrics = sp.GetRequiredService<ChallengeMetrics>(),
        ParkedTable = "challenge_parked_events",
        DeadLetterTopic = ChallengeConsumers.DeadLetter,
        DeadLetterClientId = "rpg-challenges-dlq",
        Source = ChallengeOptions.Source,
        SpanName = "challenges.count",
        Enabled = options.ConsumerEnabled,
        MaxBatch = options.MaxBatch,
        BatchWait = options.BatchWait,
        MaxAttempts = options.MaxAttempts,
        DownBackoffStart = options.DownBackoffStart,
        DownBackoffMax = options.DownBackoffMax,
    };
});
builder.Services.AddSingleton<ChallengeMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChallengeMonitor>());

// Readiness: Postgres only (3.9). Kafka down only delays counting and the grants; every read is still served.
string[] ready = [ChallengeHealth.ReadyTag];
builder.Services.AddHealthChecks()
    .AddCheck<ChallengePostgresCheck>("postgres", HealthStatus.Unhealthy, ready, TimeSpan.FromSeconds(3));

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("rpg-challenges"))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddMeter("System.Runtime")
        .AddMeter(ChallengeMetrics.MeterName)
        .AddMeter(FactMetrics.MeterName)   // rpg_fact_messages_published: the challenge facts the sink produced
        .AddPrometheusExporter())
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/metrics"))
            .AddSource(ChallengeOptions.Source.Name)
            .AddSource(OutboxRelay.Source.Name)
            .AddSource("Npgsql");
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            tracing.AddOtlpExporter();
        }
    });

var app = builder.Build();
app.Services.GetRequiredService<ChallengeMetrics>();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseServiceTokenGuard();   // spec challenges J13, F24: a service client's token is no player's here (403 1304)

app.MapChallengeHealth();
app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();
app.MapChallengeEndpoints();

app.Run();
return Environment.ExitCode;   // 1 when a migration refused (Rpg.Hosting MigrationRefusal)

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
