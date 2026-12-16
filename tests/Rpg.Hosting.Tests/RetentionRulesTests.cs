namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec data-retention F11: no retention rule names a record table. Every rule of every service lists the tables it deletes from
/// or clears (<see cref="RetentionRule.Tables"/>); each must be one of the operational, derived or dedupe tables of 1.1 below, so a
/// rule on a new table fails here until that table is added on purpose. Here, not in Rpg.Contracts.Tests (the spec's place):
/// that suite references no service, and the rules live in the services.
/// </summary>
public sealed class RetentionRulesTests
{
    /// <summary>Spec 1.1's tables a rule may touch; every other table (ledgers, runs, marks, completions, gifts...) is the record.</summary>
    private static readonly HashSet<string> Purgeable = new(StringComparer.Ordinal)
    {
        // Runs (DR1-DR3): a final run's checkpoints (two columns of the record table run_actions, cleared, never its rows), its
        // steps (the Rejected ones kept by the rule) and a rollback's voided tail
        "run_actions.snapshot", "run_actions.verified_snapshot", "run_steps", "run_actions_voided", "battle_sessions_voided",
        // Economy (DR5, DR8)
        "account_requests", "run_locks", "economy_processed_events",
        // Challenges (DR5, DR7)
        "challenge_progress", "challenge_processed_events",
        // Inbox (DR5, DR11, DR15; inbox_gift_claims only answers "was this gift's claim seen", for as long as its mail lives)
        "inbox_prompts", "inbox_processed_events", "inbox_mail", "inbox_gift_claims",
        // Analytics (DR5, DR9: its data never expires)
        "processed_events",
    };

    /// <summary>Record tables of 1.1, named so a mistake reads plainly in the failure (the allow-list above is the guard).</summary>
    private static readonly string[] Record =
    [
        "runs", "run_floors", "run_actions", "battle_sessions", "run_rollbacks", "players", "parked_verdicts",
        "gifts", "wallets", "gem_ledger", "dust_ledger", "completion_marks", "card_holdings", "pack_openings", "pack_pity",
        "challenge_completions", "challenge_catalogs", "challenge_weeks", "challenge_days",
        "gem_credits", "gifts_sent", "gifts_expired",
    ];

    public static TheoryData<string, RetentionRule> Rules()
    {
        var data = new TheoryData<string, RetentionRule>();
        var retention = new RetentionOptions();
        foreach (var rule in Rpg.GameServerApi.Runs.RunRetention.Rules(() => new Rpg.GameServerApi.Runs.RunRetentionOptions(),
                     () => TimeSpan.Zero))
        {
            data.Add("runs", rule);
        }

        foreach (var rule in Rpg.EconomyApi.EconomyRetention.Rules(() => retention, () => new Rpg.EconomyApi.EconomyRetentionOptions(),
                     () => new Rpg.EconomyApi.EconomyOptions()))
        {
            data.Add("economy", rule);
        }

        foreach (var rule in Rpg.Challenges.ChallengeRetention.Rules(() => retention, () => TimeSpan.Zero))
        {
            data.Add("challenges", rule);
        }

        foreach (var rule in Rpg.Inbox.InboxRetention.Rules(() => new Rpg.Inbox.InboxOptions()))
        {
            data.Add("inbox", rule);
        }

        foreach (var rule in Rpg.Analytics.AnalyticsRetention.Rules(() => retention))
        {
            data.Add("analytics", rule);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void NoRule_TouchesARecordTable(string service, RetentionRule rule)
    {
        // A column is allowed by name ("run_actions.snapshot"); otherwise its table must be purgeable as a whole.
        var record = rule.Tables.Where(t => !Purgeable.Contains(t) && !Purgeable.Contains(t.Split('.')[0])).ToList();
        Assert.True(record.Count == 0,
            $"{service}/{rule.Name} touches {string.Join(", ", record)}: not a table spec data-retention 1.1 lets a rule delete from " +
            $"or clear{(record.Any(t => Record.Contains(t.Split('.')[0])) ? " (it is a record table)" : "")}");
    }

    /// <summary>A rule that deletes or clears names what it touches; only an additive rule (gift expiry: it marks and writes a fact) names none.</summary>
    [Theory]
    [MemberData(nameof(Rules))]
    public void EveryRule_NamesWhatItTouches_OrAddsOnly(string service, RetentionRule rule)
    {
        Assert.True(rule.Tables.Count > 0 || rule.Result == RetentionResults.Expired,
            $"{service}/{rule.Name} names no table but reports {rule.Result}");
    }
}
