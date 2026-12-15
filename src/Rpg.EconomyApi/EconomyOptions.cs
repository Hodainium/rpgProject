using System.Diagnostics;
using Npgsql;
using Rpg.Contracts.Economy;
using Rpg.Economy;
using Rpg.Hosting.Migrations;

namespace Rpg.EconomyApi;

/// <summary>Configuration section <c>Economy</c> (spec economy-rewards 3.7, card-collection 3.5).</summary>
public sealed class EconomyOptions
{
    public const string Section = "Economy";

    /// <summary>The most one rule can pay: a plain whole number (not x100).</summary>
    public int MaxRewardAmount { get; set; } = RewardRules.DefaultMaxAmount;

    /// <summary>Spec card-collection 3.5: the most a pack can cost in gems, and the most a craft can cost in dust.</summary>
    public int MaxPackPrice { get; set; } = 100_000;

    public int MaxCardCost { get; set; } = 100_000;

    /// <summary>Rewards applied at startup, only for challenges that have none yet (a demo or e2e starting point).</summary>
    public RewardRuleRequest[] SeedRules { get; set; } = [];

    /// <summary>A JSON file shaped like configuration (<c>Economy:SeedRules</c>), loaded last (spec economy-rewards 8.1).</summary>
    public string? SeedFile { get; set; }

    /// <summary>
    /// Spec data-retention DR15: a gift not claimed this long after it was sent can no longer be claimed (409 1705, nothing paid).
    /// The Inbox's <c>Inbox:MailExpiry</c> has the same value; Economy alone decides.
    /// </summary>
    public TimeSpan GiftExpiry { get; set; } = TimeSpan.FromDays(30);
}

/// <summary>Economy's own keys of the <c>Retention</c> section (spec data-retention DR8; the shared keys are <c>RetentionOptions</c>).</summary>
public sealed class EconomyRetentionOptions
{
    /// <summary>How long an account request (a client retry's stored answer) is kept after it was made.</summary>
    public TimeSpan RequestKeep { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How long an ended run lock is kept after its run ended.</summary>
    public TimeSpan RunLockKeep { get; set; } = TimeSpan.FromHours(24);
}

/// <summary>Configuration section <c>Cards</c> (spec card-collection 3.5).</summary>
public sealed class CardOptions
{
    public const string Section = "Cards";

    /// <summary><c>infra/economy/card_catalog.json</c>, exported from content by the Godot tool.</summary>
    public string? CatalogFile { get; set; }

    /// <summary><c>infra/economy/card_economy.json</c>: placeholder rates and packs, filled only where no row exists.</summary>
    public string? SeedFile { get; set; }

    /// <summary>The most packs one buy may ask for (spec pack-shop 3.4).</summary>
    public int MaxPacksPerBuy { get; set; } = 10;
}

/// <summary>
/// Configuration section <c>Settlement</c>: the payout switch and the Development clock offset (spec settlement-outbox 3.7,
/// economy-challenges 1.2; Economy's since spec economy-split E3). What a boss pays is a server-owned rule, not configuration.
/// </summary>
public sealed class SettlementOptions
{
    public const string Section = "Settlement";

    /// <summary>False pauses the payouts (user 2026-12-07): the facts wait on <c>run.verified</c> and are paid once it is back on.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Added to a battle's receipt for the cycle key and <c>ends_at</c>. Honoured in Development only.</summary>
    public TimeSpan CycleClockOffset { get; set; } = TimeSpan.Zero;
}

/// <summary>Configuration section <c>EconomyRuns</c>: the consumer of the run facts (payouts and run locks, spec economy-split 2.2).</summary>
public sealed class EconomyRunsOptions
{
    public const string Section = "EconomyRuns";

    /// <summary>The consumer span's source (upload → job → worker → verdict apply → ActionVerified → payout, spec economy-split 5).</summary>
    public static readonly ActivitySource Source = new("Rpg.EconomyApi.RunFacts");

    /// <summary>Off: the consumer does not run (tests that drive the handler themselves). <c>Settlement:Enabled</c> false stops it too.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Off: the run-lock consumer (<c>rpg-economy-locks</c> on <c>run.facts</c>) does not run. Settlement never stops it.</summary>
    public bool LocksEnabled { get; set; } = true;

    /// <summary>Facts gathered per poll, handled in one transaction.</summary>
    public int MaxBatch { get; set; } = 200;

    public TimeSpan BatchWait { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Attempts before a fact failing for its content is parked.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Whether the consumer runs: its own switch and settlement's.</summary>
    public static bool Runs(EconomyRunsOptions options, SettlementOptions settlement) => options.Enabled && settlement.Enabled;
}

/// <summary>
/// Configuration section <c>Runs</c>: how Economy reaches Runs for a run lock's orphan check (spec economy-split E8, E11:
/// <c>GET /internal/v1/runs/{runId}</c> with the <c>rpg-economy</c> client's token, role <c>runs-status</c>).
/// </summary>
public sealed class RunsOptions
{
    public const string Section = "Runs";

    /// <summary>Runs' base URL (the API), e.g. <c>http://127.0.0.1:5000</c>.</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:5000";

    /// <summary>How long the orphan check may take; past it, Runs counts as unreachable and the dust is refused (F13).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// A lock whose <c>RunStarted</c> has not arrived for this long is checked with Runs when a dust meets it, and dropped on Runs'
    /// 404 (E8). 2 minutes since PR 4b (user 2026-12-07; was 10): it must stay well above Runs' <c>Economy:RunWriteTimeout</c>
    /// (20 s), the most Runs' start transaction may take, so a run that is still being written never loses its lock.
    /// </summary>
    public TimeSpan OrphanAfter { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The realm's token endpoint. Empty = no token is sent (tests with a stand-in Runs).</summary>
    public string TokenEndpoint { get; set; } = "";

    public string ClientId { get; set; } = "rpg-economy";

    /// <summary>The confidential client's secret (user-secrets, an environment variable or <c>infra/.env</c>; never committed for
    /// the player realm).</summary>
    public string ClientSecret { get; set; } = "";
}

/// <summary>Configuration section <c>Monitors</c>: how often the gauges are recomputed from Postgres.</summary>
public sealed class MonitorOptions
{
    public const string Section = "Monitors";

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>Economy's migrations: the embedded <c>Migrations/NNNN_name.sql</c> files, applied by the shared runner.</summary>
public sealed class EconomyMigrations(NpgsqlDataSource dataSource, ILogger<EconomyMigrations> logger)
    : EmbeddedMigrationRunner(dataSource, Scripts, LockKey, logger)
{
    /// <summary>"rpg-econ" in ASCII: another database than the API's, but a distinct key costs nothing.</summary>
    private const long LockKey = 0x7270672D65636F6E;

    public static IReadOnlyList<(string Name, string Sql)> Scripts { get; } =
        LoadScripts(typeof(EconomyMigrations).Assembly, "Rpg.EconomyApi.Migrations.");
}

/// <summary>The settlement options' registration, shared with the worker suite's payout harness (one rule, tested once).</summary>
public static class SettlementRegistration
{
    /// <summary><c>Settlement</c> bound; spec economy-challenges 1.2: the clock offset is a Development tool, ignored (loudly) anywhere else.</summary>
    public static IServiceCollection AddSettlementOptions(this IServiceCollection services)
    {
        services.AddOptions<SettlementOptions>().BindConfiguration(SettlementOptions.Section);
        services.AddOptions<SettlementOptions>().PostConfigure<IHostEnvironment, ILoggerFactory>((options, environment, logs) =>
        {
            if (options.CycleClockOffset != TimeSpan.Zero && !environment.IsDevelopment())
            {
                logs.CreateLogger("Settlement").LogWarning(
                    "Settlement:CycleClockOffset ({Offset}) is ignored outside Development (environment: {Environment})",
                    options.CycleClockOffset, environment.EnvironmentName);
                options.CycleClockOffset = TimeSpan.Zero;
            }
        });
        return services;
    }
}
