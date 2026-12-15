using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Hosting.Retention;

namespace Rpg.Analytics;

/// <summary>
/// Analytics' retention (spec data-retention DR9, DR5): its projections, views and leaderboards never expire (an operator archives
/// them by hand if the database ever grows too large); only <c>processed_events</c> is deleted after <c>Retention:ProcessedKeep</c>,
/// once the watermark (DR6) guards every group without it.
/// </summary>
public static class AnalyticsRetention
{
    public const string Service = "analytics";

    /// <summary>Spec data-retention DR6: the table of every Analytics group's watermark (migration 0007).</summary>
    public const string OffsetsTable = "consumer_offsets";

    /// <summary>Q3: Analytics' size is reported, never purged.</summary>
    public static readonly IReadOnlyList<string> MeasuredTables =
        ["runs", "actions", "battles", "gem_credits", "pack_openings", "processed_events"];

    public static IReadOnlyList<RetentionRule> Rules(Func<RetentionOptions> retention) =>
        [RetentionRules.ProcessedEvents("processed_events", () => retention().ProcessedKeep)];

    public static IServiceCollection AddAnalyticsRetention(this IServiceCollection services) => services.AddRetention(sp =>
    {
        var retention = sp.GetRequiredService<IOptionsMonitor<RetentionOptions>>();
        return new RetentionSettings
        {
            Service = Service,
            DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
            Migrations = sp.GetRequiredService<AnalyticsMigrations>(),
            Rules = Rules(() => retention.CurrentValue),
            MeasuredTables = MeasuredTables,
        };
    });
}
