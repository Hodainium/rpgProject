using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Rpg.Contracts.Serialization;
using Rpg.EconomyApi;
using Rpg.Economy;
using Rpg.Economy.Cards;
using Rpg.Hosting.Migrations;
using Rpg.Hosting.Outbox;
using Rpg.Hosting.Redis;
using Rpg.Hosting.Telemetry;

// Spec economy-split E1: the Economy service on :5400. Its own database (ConnectionStrings:Economy, economy-postgres), the run fact
// topics from Kafka, tokens from the same Keycloak realm, its catalog cache in a Redis of its own (spec read-optimization RS1). It never connects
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
builder.Services.AddOptions<EconomyOptions>().BindConfiguration(EconomyOptions.Section)
    .Validate(o => o.GiftExpiry > TimeSpan.Zero, "Economy:GiftExpiry must be positive (spec data-retention DR15).")
    .ValidateOnStart();
builder.Services.AddOptions<CardOptions>().BindConfiguration(CardOptions.Section)
    .Validate(o => o.MaxPacksPerBuy >= 1, "Cards:MaxPacksPerBuy must be at least 1 (spec pack-shop 3.4).")
    .ValidateOnStart();
builder.Services.AddOptions<MonitorOptions>().BindConfiguration(MonitorOptions.Section);
builder.Services.AddSettlementOptions();
// Spec player-inbox 3.2, 3.7: gifts' text limits and senders, and the cap of one grant.
builder.Services.AddOptions<EconomyGiftOptions>().BindConfiguration(EconomyGiftOptions.Section)
    .PostConfigure(o => o.Senders = o.Senders.Length == 0 ? EconomyGiftOptions.DefaultSenders : o.Senders)
    .Validate(o => o.MaxTitle >= 1 && o.MaxBody >= 1 && o.Senders.Length >= 1, "EconomyGifts: MaxTitle and MaxBody at least 1, one sender or more.")
    .ValidateOnStart();
builder.Services.AddOptions<EconomyGrantOptions>().BindConfiguration(EconomyGrantOptions.Section)
    // At most 1,000,000: a claim of up to 100 gifts sums their gems in an int (review round 3).
    .Validate(o => o.MaxAmount is >= 1 and <= 1_000_000, "EconomyGrants:MaxAmount must be 1 to 1,000,000.")
    .ValidateOnStart();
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

// The catalogs' copies in Economy's own Redis (spec read-optimization RS1, 2.4); Redis never decides.
builder.Services.AddRedisConnection("rpg-economy");
builder.Services.AddSingleton<CacheBreaker>();
builder.Services.AddSingleton<Catalogs>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Catalogs>());   // constructed, so listening, before the connection starts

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

// E15: the economy facts. Each change writes its fact to economy_outbox in its own transaction; the shared relay publishes them
// to economy.facts (which Economy creates) with its own producer. Kafka down: the facts wait (F27), nothing else does.
builder.Services.AddOptions<OutboxOptions>().BindConfiguration(OutboxOptions.Section);
builder.Services.AddSingleton<EconomyKafka>();
builder.Services.AddSingleton<IOutboxKafka>(sp => sp.GetRequiredService<EconomyKafka>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<EconomyKafka>());   // before the relay: stopped after it
builder.Services.AddSingleton<IOutboxMetrics>(sp => sp.GetRequiredService<EconomyMetrics>());
builder.Services.AddSingleton(sp => new OutboxStore(sp.GetRequiredService<NpgsqlDataSource>(),
    sp.GetRequiredService<EconomyMigrations>(), EconomyFactWriter.OutboxTable));
builder.Services.AddSingleton(EconomyOutbox.Routing);
builder.Services.AddSingleton<IOutboxSink, KafkaOutboxSink>();
builder.Services.AddSingleton<OutboxRelay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxRelay>());

// E3, E8, E14: payouts from run.verified and the run locks from run.facts, through the shared consumer host.
builder.Services.AddSingleton<RunFactsHandler>();
builder.Services.AddFactConsumer(RunFactsHandler.Settings);
builder.Services.AddSingleton<RunLockFactsHandler>();
builder.Services.AddFactConsumer(RunFactsHandler.LockSettings);   // never paused with settlement
// Spec challenges J12: the grants of challenge.facts, paused with the payouts (Settlement:Enabled, one money switch).
builder.Services.AddSingleton<ChallengeGrantsHandler>();
builder.Services.AddFactConsumer(ChallengeGrantsHandler.Settings);

// Spec data-retention DR5, DR8, DR11, DR15: the shared retention job over Economy's own rules.
builder.Services.AddEconomyRetention();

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

// Spec observability: the shared setup (trace ids in logs, exemplars, OTLP to Tempo when configured) plus this service's own.
builder.AddRpgTelemetry("rpg-economy",
    metrics => metrics
        .AddHttpClientInstrumentation()
        .AddMeter(EconomyMetrics.MeterName)
        .AddMeter(FactMetrics.MeterName),   // rpg_fact_messages_published: the economy facts the sink produced
    tracing => tracing
        .AddHttpClientInstrumentation()
        .AddRedisInstrumentation()
        .ConfigureRedisInstrumentation((sp, instrumentation) =>
            sp.GetRequiredService<RedisConnection>().WhenConnected(m => instrumentation.AddConnection(m)))
        .AddSource(EconomyRunsOptions.Source.Name)
        .AddSource(OutboxRelay.Source.Name)
        .AddSource("Npgsql"));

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
    catch (CopyMarkerException ex)
    {
        logger.LogError("{Reason}", ex.Message);
        return 3;
    }
}

// PR 6 (E12): confirms a copy made before the marker existed, so Runs' migration 0023 may drop its economy tables.
if (CopyCommand.Requested(args, CopyCommand.MarkArgument))
{
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Rpg.EconomyApi.Copy");
    try
    {
        var copySource = CopyCommand.SourceFrom(args, app.Configuration, CopyCommand.MarkArgument)!;
        await CopyCommand.MarkCopiedAsync(copySource, app.Services.GetRequiredService<NpgsqlDataSource>(), TimeProvider.System, logger,
            CancellationToken.None);
        return 0;
    }
    catch (CopyRefusedException ex)
    {
        logger.LogError("The confirmation was refused: {Reason}", ex.Message);
        return 2;
    }
    catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or ArgumentException)
    {
        // Unreachable, a failed login, or no right to create the marker's table in Runs (see CopyCommand.MarkerDdl).
        logger.LogError("The confirmation failed, nothing was marked: {Reason}", ex.Message);
        return 3;
    }
}

// PR 6 (E12): the operator throws a Runs database's economy data away (no copy), so Runs' migration 0023 may drop it.
if (CopyCommand.Requested(args, CopyCommand.DiscardArgument))
{
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Rpg.EconomyApi.Copy");
    try
    {
        var copySource = CopyCommand.SourceFrom(args, app.Configuration, CopyCommand.DiscardArgument)!;
        var confirm = Array.IndexOf(args, CopyCommand.DiscardConfirmArgument);
        await CopyCommand.MarkDiscardedAsync(copySource, confirm >= 0 && confirm + 1 < args.Length ? args[confirm + 1] : null,
            app.Services.GetRequiredService<NpgsqlDataSource>(), TimeProvider.System, logger, CancellationToken.None);
        return 0;
    }
    catch (CopyRefusedException ex)
    {
        logger.LogError("The discard was refused: {Reason}", ex.Message);
        return 2;
    }
    catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or ArgumentException)
    {
        logger.LogError("The discard failed, nothing was marked: {Reason}", ex.Message);
        return 3;
    }
}

app.Services.GetRequiredService<EconomyMetrics>().WatchPayoutsPaused(() => !EconomyRunsOptions.Runs(
    app.Services.GetRequiredService<IOptions<EconomyRunsOptions>>().Value, app.Services.GetRequiredService<IOptions<SettlementOptions>>().Value));
app.Services.GetRequiredService<EconomyMetrics>().WatchGrantsPaused(() => !ChallengeGrantsHandler.Runs(
    app.Services.GetRequiredService<IOptions<EconomyGrantOptions>>().Value, app.Services.GetRequiredService<IOptions<SettlementOptions>>().Value));
// Once the host has started: a measurement taken before OpenTelemetry's meter listener is there is dropped.
app.Lifetime.ApplicationStarted.Register(app.Services.GetRequiredService<EconomyMetrics>().Cache.PrecreateSeries);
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
app.MapGiftEndpoints();   // spec player-inbox 2.2, 2.3
app.MapGemGrant();   // Development only (spec economy-split PR 4b)

app.Run();
return Environment.ExitCode;   // 1 when a migration refused (Rpg.Hosting MigrationRefusal); a constant here would hide it

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
