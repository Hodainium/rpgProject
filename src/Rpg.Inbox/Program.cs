using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Migrations;
using Rpg.Inbox;

// Spec player-inbox I1 (slice 4e): the Inbox service on :5500. Its own database (ConnectionStrings:Inbox, inbox-postgres), the
// economy facts from Kafka, tokens from the same Keycloak realm. It publishes nothing (no outbox), calls no other service and never
// connects to another service's database; the game reaches it through the API's InboxProxy. Nothing here connects during startup:
// the service starts while its dependencies are down.
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.ConfigureHttpJsonOptions(o => RpgJson.Apply(o.SerializerOptions));
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<PostgresUnavailableHandler>();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Inbox")
    ?? throw new InvalidOperationException("ConnectionStrings:Inbox is not configured.")));
builder.Services.AddSingleton<InboxMigrations>();
builder.Services.AddHostedService<StartupMigration<InboxMigrations>>();
builder.Services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.Section);
builder.Services.AddOptions<InboxOptions>().BindConfiguration(InboxOptions.Section)
    .PostConfigure(o => o.Senders = o.Senders.Length == 0 ? InboxOptions.DefaultSenders : o.Senders)
    .Validate(o => o.MaxMail >= 1 && o.PromptRetention > TimeSpan.Zero && o.ProcessedRetention > TimeSpan.Zero && o.MaxTitle >= 1 && o.MaxBody >= 1 && o.Senders.Length >= 1
                   && o.MaxBatch >= 1 && o.MaxAttempts >= 1 && o.BatchWait >= TimeSpan.Zero && o.MonitorInterval > TimeSpan.Zero
                   && o.SweepInterval > TimeSpan.Zero && o.DownBackoffStart > TimeSpan.Zero && o.DownBackoffMax >= o.DownBackoffStart,
        "Inbox: MaxMail, MaxTitle, MaxBody, MaxBatch and MaxAttempts at least 1, one sender or more, PromptRetention, ProcessedRetention, MonitorInterval, SweepInterval and the backoff positive.")
    .ValidateOnStart();

builder.Services.AddSingleton<InboxMetrics>();
builder.Services.AddSingleton<IAuthMetrics>(sp => sp.GetRequiredService<InboxMetrics>());
builder.Services.AddPlayerAuth();

builder.Services.AddSingleton<InboxStore>();
builder.Services.AddSingleton<InboxFactsHandler>();
builder.Services.AddSingleton<InboxChallengeFactsHandler>();
// Spec economy-split E14: the consumer loop, parking and redrive are shared (Rpg.Hosting); the handler is the Inbox's (2.1). Two
// groups (spec challenges 2.5): economy.facts, and challenge.facts (4j); one parked table and one dead-letter topic for both.
builder.Services.AddFactConsumer(sp => InboxConsumer<InboxFactsHandler>(sp, "inbox", InboxConsumers.EconomyGroup,
    EconomyFactTopics.EconomyFacts, "rpg-inbox"));
builder.Services.AddFactConsumer(sp => InboxConsumer<InboxChallengeFactsHandler>(sp, "inbox-challenges", InboxConsumers.ChallengesGroup,
    ChallengeFactTopics.ChallengeFacts, "rpg-inbox-challenges"));

static FactConsumerSettings<T> InboxConsumer<T>(IServiceProvider sp, string name, string group, string topic, string clientId)
    where T : InboxFactsHandler
{
    var options = sp.GetRequiredService<IOptions<InboxOptions>>().Value;
    return new FactConsumerSettings<T>
    {
        Name = name,
        ConsumerGroup = group,
        Topics = [topic],
        ClientId = clientId,
        DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
        Migrations = sp.GetRequiredService<InboxMigrations>(),
        Metrics = sp.GetRequiredService<InboxMetrics>(),
        ParkedTable = "inbox_parked_events",
        DeadLetterTopic = InboxConsumers.DeadLetter,
        DeadLetterClientId = clientId + "-dlq",
        Source = InboxMetrics.Source,
        SpanName = "inbox.apply",
        Enabled = options.ConsumerEnabled,
        MaxBatch = options.MaxBatch,
        BatchWait = options.BatchWait,
        MaxAttempts = options.MaxAttempts,
        DownBackoffStart = options.DownBackoffStart,
        DownBackoffMax = options.DownBackoffMax,
    };
}

builder.Services.AddSingleton<InboxMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<InboxMonitor>());

// Readiness: Postgres only (3.7). Kafka down only delays new prompts and mail; every read and write is still served.
string[] ready = [InboxHealth.ReadyTag];
builder.Services.AddHealthChecks()
    .AddCheck<InboxPostgresCheck>("postgres", HealthStatus.Unhealthy, ready, TimeSpan.FromSeconds(3));

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("rpg-inbox"))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddMeter("System.Runtime")
        .AddMeter(InboxMetrics.MeterName)
        .AddPrometheusExporter())
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/health") && !ctx.Request.Path.StartsWithSegments("/metrics"))
            .AddSource(InboxMetrics.Source.Name)
            .AddSource("Npgsql");
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            tracing.AddOtlpExporter();
        }
    });

var app = builder.Build();
app.Services.GetRequiredService<InboxMetrics>();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseServiceTokenGuard();   // spec player-auth A6, I11: a service client's token is no player's here either (403 1304)

app.MapInboxHealth();
app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();
app.MapInboxEndpoints();

app.Run();

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
