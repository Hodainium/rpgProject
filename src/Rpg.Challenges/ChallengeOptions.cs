using System.Diagnostics;
using Npgsql;
using Rpg.Hosting.Migrations;

namespace Rpg.Challenges;

/// <summary>Configuration section <c>Challenges</c> (spec challenges 3.9).</summary>
public sealed class ChallengeOptions
{
    public const string Section = "Challenges";

    /// <summary>The consumer span's source (run.verified fact → counted → ChallengeCompleted).</summary>
    public static readonly ActivitySource Source = new("Rpg.Challenges.Facts");

    /// <summary>J8: the entries drawn from the weekly pool each week (the ones marked <c>always</c> come on top).</summary>
    public int WeeklyCount { get; set; } = 3;

    /// <summary>Spec daily-challenges DC5: the entries drawn from the daily pool each day.</summary>
    public int DailyCount { get; set; } = 3;

    /// <summary>J9: the classes drawn for The Week's Party.</summary>
    public int WeeklyPartySize { get; set; } = 4;

    /// <summary>Off: the consumer does not run (tests that drive the handler themselves).</summary>
    public bool ConsumerEnabled { get; set; } = true;

    /// <summary>Facts gathered per poll, handled in one transaction (as 4b).</summary>
    public int MaxBatch { get; set; } = 500;

    public TimeSpan BatchWait { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Attempts before a fact failing for its content is parked.</summary>
    public int MaxAttempts { get; set; } = 3;

    public TimeSpan DownBackoffStart { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan DownBackoffMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the monitor reads the lag, the parked rows and the outbox.</summary>
    public TimeSpan MonitorInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// <c>infra/challenges/challenge_catalog.json</c> (the Godot export, a <c>ChallengeCatalogRequest</c>): written as version 1 only
    /// when no catalog exists. Empty: no seed.
    /// </summary>
    public string? SeedCatalog { get; set; }

    /// <summary><c>infra/challenges/reward_rules.json</c>: rules written only when the table is empty. Empty: no seed.</summary>
    public string? SeedRewardRules { get; set; }

    /// <summary>Added to a fact's deciding time and to the read's clock (the week and the day). Honoured in Development only (as 4d).</summary>
    public TimeSpan CycleClockOffset { get; set; } = TimeSpan.Zero;
}

/// <summary>Challenges' migrations: the embedded <c>Migrations/NNNN_name.sql</c> files, applied by the shared runner.</summary>
public sealed class ChallengeMigrations(NpgsqlDataSource dataSource, ILogger<ChallengeMigrations> logger)
    : EmbeddedMigrationRunner(dataSource, Scripts, LockKey, logger)
{
    /// <summary>"rpg-chal" in ASCII (J14).</summary>
    private const long LockKey = 0x7270672D6368616C;

    public static IReadOnlyList<(string Name, string Sql)> Scripts { get; } =
        LoadScripts(typeof(ChallengeMigrations).Assembly, "Rpg.Challenges.Migrations.");
}
