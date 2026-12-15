using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Hosting.Retention;

namespace Rpg.Inbox;

/// <summary>
/// The Inbox's retention (spec data-retention DR11, DR15; player-inbox I12), run by the shared <see cref="RetentionHost"/>: the sweep
/// the Inbox's monitor did until this slice (acknowledged prompts, processed-event rows, the same windows) and mail expiry.
/// </summary>
public static class InboxRetention
{
    public const string Service = "inbox";

    public static readonly IReadOnlyList<string> MeasuredTables =
        ["inbox_prompts", "inbox_mail", "inbox_gift_claims", "inbox_processed_events"];

    public static IReadOnlyList<RetentionRule> Rules(Func<InboxOptions> options) =>
    [
        RetentionRules.DeleteOlderThan("prompts", "inbox_prompts", "acked_at", () => options().PromptRetention, "acked_at IS NOT NULL"),
        // DR15: every message, read or not, claimed or not, soft-deleted or not, 30 days after it was sent.
        RetentionRules.DeleteOlderThan("mail", "inbox_mail", "created_at", () => options().MailExpiry),
        RetentionRules.DeleteOlderThan("gift_claims", "inbox_gift_claims", "claimed_at", () => options().MailExpiry),
        // I12: only a shortcut here (every write is idempotent by its own key), so the Inbox keeps its own window.
        RetentionRules.ProcessedEvents("inbox_processed_events", () => options().ProcessedRetention),
    ];

    public static IServiceCollection AddInboxRetention(this IServiceCollection services) => services.AddRetention(sp =>
    {
        var options = sp.GetRequiredService<IOptionsMonitor<InboxOptions>>();
        return new RetentionSettings
        {
            Service = Service,
            DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
            Migrations = sp.GetRequiredService<InboxMigrations>(),
            Rules = Rules(() => options.CurrentValue),
            MeasuredTables = MeasuredTables,
        };
    });
}
