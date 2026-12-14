using Npgsql;
using Rpg.Hosting.Migrations;

namespace Rpg.Analytics;

/// <summary>Configuration section <c>Analytics</c> (spec game-analytics 3.8).</summary>
public sealed class AnalyticsOptions
{
    public const string Section = "Analytics";

    /// <summary>How often the materialized views are refreshed (G7).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Attempts before a message that fails for a non-deterministic content reason is parked (G8).</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>The human floor of the review flags' timing hint (G16), client clock.</summary>
    public int FastGapMs { get; set; } = 150;

    /// <summary>The most messages one poll batch gathers (G8).</summary>
    public int MaxBatch { get; set; } = 500;

    /// <summary>How long a poll batch keeps gathering after its first message (G8).</summary>
    public TimeSpan BatchWait { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>The consumer group (prefixed with <c>Kafka:TopicPrefix</c>). A rebuild resets its offsets (2.5).</summary>
    public string ConsumerGroup { get; set; } = "rpg-analytics";

    /// <summary>The backoff of a down failure starts here and doubles (G8).</summary>
    public TimeSpan DownBackoffStart { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The backoff of a down failure never exceeds this (G8).</summary>
    public TimeSpan DownBackoffMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the lag, parked and refresh-age gauges are read.</summary>
    public TimeSpan MonitorInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Off: no fact is consumed (tests that drive the projector themselves, or read lag).</summary>
    public bool ConsumerEnabled { get; set; } = true;

    /// <summary>Off: <c>economy.facts</c> is not consumed (spec analytics-economy 3.5; tests that drive the projector themselves).</summary>
    public bool EconomyConsumerEnabled { get; set; } = true;

    /// <summary>Off: <c>challenge.facts</c> is not consumed (spec analytics-economy 3.5).</summary>
    public bool ChallengesConsumerEnabled { get; set; } = true;

    /// <summary>Off: the views are only refreshed on request (tests).</summary>
    public bool RefreshEnabled { get; set; } = true;

    /// <summary>The entries per board and scope a rebuild keeps (G17): the top of each board.</summary>
    public int LeaderboardSize { get; set; } = 100;

    /// <summary>
    /// The TTL of every board key, renewed by each rebuild (it is set on the temporary key, which RENAME carries over): a board
    /// whose scope no longer has entries in Postgres (a rebuilt analytics database) is never rebuilt again and expires.
    /// </summary>
    public TimeSpan LeaderboardTtl { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// The prefix of every Redis key of this service (3.7: <c>analytics:</c>). Tests give each instance its own, since they
    /// share one Redis.
    /// </summary>
    public string RedisKeyPrefix { get; set; } = "analytics:";

    /// <summary>Spec live-dashboard L7, F10: how long one <c>/now</c> snapshot is served to every caller of this process.</summary>
    public TimeSpan NowSnapshotTtl { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>L7: "active players" and "battles" count what was received this long ago at most.</summary>
    public TimeSpan ActiveWindow { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>L7, F3: an Active run counts as in progress with a start or an action received this long ago at most.</summary>
    public TimeSpan RunInProgressWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>L7: the rollbacks tile's window.</summary>
    public TimeSpan RollbackWindow { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Spec live-dashboard L3, L18: the folder of the built dashboard (<c>web-dashboard/dist</c>; the image's
    /// <c>/app/dashboard</c>); relative paths are under the content root. Empty, or not a folder: no site and no
    /// <c>dashboard-config</c>, the API as before (F15).
    /// </summary>
    public string DashboardPath { get; set; } = "";

    /// <summary>L18: what <c>GET /api/v1/analytics/dashboard-config</c> answers.</summary>
    public DashboardOptions Dashboard { get; set; } = new();
}

/// <summary>The analytics database's migrations (spec 3.4): <c>Migrations/NNNN_name.sql</c>, applied by the shared runner.</summary>
public sealed class AnalyticsMigrations(NpgsqlDataSource dataSource, ILogger<AnalyticsMigrations> logger)
    : EmbeddedMigrationRunner(dataSource, Scripts, LockKey, logger)
{
    /// <summary>"rpg-anly" in ASCII: another database than the API's, but a distinct key costs nothing.</summary>
    private const long LockKey = 0x7270672D616E6C79;

    public static IReadOnlyList<(string Name, string Sql)> Scripts { get; } =
        LoadScripts(typeof(AnalyticsMigrations).Assembly, "Rpg.Analytics.Migrations.");
}
