namespace Rpg.Hosting.Retention;

/// <summary>
/// Configuration section <c>Retention</c> (spec data-retention 3.3), the same keys in every service that hosts
/// <see cref="RetentionHost"/>. A service's own windows (Runs' <c>RunCompactAfter</c>, Economy's <c>RequestKeep</c>) live in the
/// same section, bound to an options class of its own.
/// </summary>
public sealed class RetentionOptions
{
    public const string Section = "Retention";

    /// <summary>DR13: true pauses every rule: each pass only counts what it would touch (metrics and one log line) and changes nothing.</summary>
    public bool DryRun { get; set; }

    /// <summary>Off: the host does not run (tests that run a pass themselves).</summary>
    public bool Enabled { get; set; } = true;

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    public int BatchSize { get; set; } = 500;

    public TimeSpan BatchPause { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>A rule stops its pass once this is spent (F10: retention yields to live traffic, the backlog waits).</summary>
    public TimeSpan PassBudget { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>DR5: how long a consumer's processed-event rows are kept. At least 7 days (and, in Challenges, a week: 3.3).</summary>
    public TimeSpan ProcessedKeep { get; set; } = TimeSpan.FromDays(7);

    /// <summary>The validation every host runs at startup (3.3): every window positive, <see cref="ProcessedKeep"/> at least 7 days.</summary>
    public static bool Valid(RetentionOptions o) =>
        o.Interval > TimeSpan.Zero && o.BatchSize >= 1 && o.BatchPause >= TimeSpan.Zero && o.PassBudget > TimeSpan.Zero
        && o.ProcessedKeep >= TimeSpan.FromDays(7);

    public const string ValidMessage =
        "Retention: Interval and PassBudget positive, BatchSize at least 1, BatchPause 0 or more, ProcessedKeep at least 7 days.";
}
