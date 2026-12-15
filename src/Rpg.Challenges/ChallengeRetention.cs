using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Hosting.Retention;

namespace Rpg.Challenges;

/// <summary>
/// Challenges' retention (spec data-retention DR5, DR7), run by the shared <see cref="RetentionHost"/>. Kept for ever: the
/// completions (the tier a cycle reached), the catalogs, rules, weeks and days.
/// </summary>
public static class ChallengeRetention
{
    public const string Service = "challenges";

    /// <summary>The longest cycle that closes (a week): <c>Retention:ProcessedKeep</c> may not be shorter (spec 3.3).</summary>
    public static readonly TimeSpan LongestClosingCycle = TimeSpan.FromDays(7);

    public static readonly IReadOnlyList<string> MeasuredTables =
        ["challenge_progress", "challenge_completions", ChallengeFactsHandler.OutboxTable, "challenge_processed_events"];

    public static IReadOnlyList<RetentionRule> Rules(Func<RetentionOptions> retention, Func<TimeSpan> clockOffset) =>
    [
        ClosedCycles(clockOffset),
        RetentionRules.ProcessedEvents("challenge_processed_events", () => retention().ProcessedKeep),
    ];

    /// <summary>
    /// DR7, hard close: the counters of every daily and weekly cycle before the current one (by the cycle clock, the handler's:
    /// <c>Challenges:CycleClockOffset</c> in Development) are deleted. The handler writes no counter of a closed cycle (<c>late</c>),
    /// so a deleted counter never comes back. Keys are compared as text within their own shape (ISO weeks and dates sort as text);
    /// <c>once</c> and any other key are left.
    /// </summary>
    public static RetentionRule ClosedCycles(Func<TimeSpan> clockOffset)
    {
        const string Closed =
            """
            cycle_key <> 'once' AND ((cycle_key ~ '^\d{4}-W\d{2}$' AND cycle_key < $1) OR (cycle_key ~ '^\d{4}-\d{2}-\d{2}$' AND cycle_key < $2))
            """;
        return new RetentionRule("closed_cycles",
            (context, ct) =>
            {
                var at = context.Now + clockOffset();
                return context.ExecuteAsync(
                    $"""
                    DELETE FROM challenge_progress WHERE ctid IN (
                      SELECT ctid FROM challenge_progress WHERE {Closed} LIMIT $3 FOR UPDATE SKIP LOCKED)
                    """, ct, ChallengeWeeks.WeekKey(at), ChallengeWeeks.DayKey(at), context.BatchSize);
            },
            (context, ct) =>
            {
                var at = context.Now + clockOffset();
                return context.CountAsync($"SELECT count(*) FROM (SELECT 1 FROM challenge_progress WHERE {Closed} LIMIT $3) AS c", ct,
                    ChallengeWeeks.WeekKey(at), ChallengeWeeks.DayKey(at), context.BacklogCap);
            })
        {
            Tables = ["challenge_progress"],
        };
    }

    /// <summary>Registers the host with Challenges' rules, and the startup check of spec 3.3.</summary>
    public static IServiceCollection AddChallengeRetention(this IServiceCollection services)
    {
        services.AddRetention(sp =>
        {
            var retention = sp.GetRequiredService<IOptionsMonitor<RetentionOptions>>();
            var handler = sp.GetRequiredService<ChallengeFactsHandler>();
            return new RetentionSettings
            {
                Service = Service,
                DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
                Migrations = sp.GetRequiredService<ChallengeMigrations>(),
                Rules = Rules(() => retention.CurrentValue, () => handler.ClockOffset),
                MeasuredTables = MeasuredTables,
            };
        });
        // Spec 3.3 (user 2026-12-14): a closed cycle's counter goes no later than the receipts of its facts, so a duplicate of one
        // of them meets its receipt while the counter lives. Only the once counters rely on the watermark past ProcessedKeep.
        services.AddOptions<RetentionOptions>()
            .Validate(o => o.ProcessedKeep >= LongestClosingCycle,
                "Retention:ProcessedKeep must be at least 7 days in Challenges (the longest cycle that closes, a week), so a closed "
                + "cycle's counter is deleted no later than the receipts of its facts. Raise Retention:ProcessedKeep.")
            .ValidateOnStart();
        return services;
    }
}
