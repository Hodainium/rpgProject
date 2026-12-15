using Npgsql;
using Rpg.Hosting.Migrations;

namespace Rpg.Inbox;

/// <summary>Configuration section <c>Inbox</c> (spec player-inbox 3.7).</summary>
public sealed class InboxOptions
{
    public const string Section = "Inbox";

    /// <summary>The most mail a player keeps (I12): a new message beyond it deletes the oldest read and claimed one.</summary>
    public int MaxMail { get; set; } = 100;

    /// <summary>How long an acknowledged prompt is kept before the retention job deletes it (I12; spec data-retention DR11).</summary>
    public TimeSpan PromptRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Spec data-retention DR15: every mail message is deleted this long after it was sent, read or not, claimed or not. An unclaimed
    /// gift goes with it: Economy refuses its claim from the same age (<c>Economy:GiftExpiry</c>, the same value; Economy decides).
    /// </summary>
    public TimeSpan MailExpiry { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How long <c>inbox_processed_events</c> rows are kept (I12). Only a shortcut that skips a redelivered fact early: every write is
    /// idempotent by its own key, so a fact older than this handled again changes nothing.
    /// </summary>
    public TimeSpan ProcessedRetention { get; set; } = TimeSpan.FromDays(7);

    public int MaxTitle { get; set; } = 80;

    public int MaxBody { get; set; } = 2_000;

    /// <summary>The senders when none are configured.</summary>
    public static readonly string[] DefaultSenders = ["developers", "support"];

    /// <summary>
    /// Who text mail may say it is from (the admin send, 1702 otherwise). Empty here and <see cref="DefaultSenders"/> after binding
    /// when none are configured: the binder appends to an array's defaults, so configured senders replace them only this way.
    /// </summary>
    public string[] Senders { get; set; } = [];

    /// <summary>Off: no fact is consumed (tests that drive the handler themselves).</summary>
    public bool ConsumerEnabled { get; set; } = true;

    /// <summary>Facts gathered per poll, handled in one transaction (as 4b, G8).</summary>
    public int MaxBatch { get; set; } = 500;

    public TimeSpan BatchWait { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Attempts before a fact failing for its content is parked.</summary>
    public int MaxAttempts { get; set; } = 3;

    public TimeSpan DownBackoffStart { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan DownBackoffMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the gauges (lag, parked rows) are read.</summary>
    public TimeSpan MonitorInterval { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>The Inbox's migrations: the embedded <c>Migrations/NNNN_name.sql</c> files, applied by the shared runner.</summary>
public sealed class InboxMigrations(NpgsqlDataSource dataSource, ILogger<InboxMigrations> logger)
    : EmbeddedMigrationRunner(dataSource, Scripts, LockKey, logger)
{
    /// <summary>"rpg-inbx" in ASCII: another database than the others', but a distinct key costs nothing.</summary>
    private const long LockKey = 0x7270672D696E6278;

    public static IReadOnlyList<(string Name, string Sql)> Scripts { get; } =
        LoadScripts(typeof(InboxMigrations).Assembly, "Rpg.Inbox.Migrations.");
}
