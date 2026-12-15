using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Economy;
using Rpg.Hosting.Retention;

namespace Rpg.EconomyApi;

/// <summary>
/// Economy's retention (spec data-retention DR5, DR8, DR15), run by the shared <see cref="RetentionHost"/>. Never purged: the
/// ledgers, marks, holdings, wallets, pack openings and pity, gifts (DR8: the account's record).
/// </summary>
public static class EconomyRetention
{
    public const string Service = "economy";

    /// <summary>The tables of spec 1.1 whose size Economy reports (<c>rpg_db_table_bytes</c>).</summary>
    public static readonly IReadOnlyList<string> MeasuredTables =
    [
        "wallet_ledger", "card_ledger", "pack_ledger", "completion_marks", "pack_openings", "gifts", "account_requests", "run_locks",
        EconomyFactWriter.OutboxTable, "economy_processed_events",
    ];

    /// <summary>The rules, in the order a pass runs them. Each window is read at the pass, so a configuration reload applies.</summary>
    public static IReadOnlyList<RetentionRule> Rules(Func<RetentionOptions> retention, Func<EconomyRetentionOptions> economy,
        Func<EconomyOptions> options) =>
    [
        GiftExpiry(() => options().GiftExpiry),
        RetentionRules.DeleteOlderThan("account_requests", "account_requests", "created_at", () => economy().RequestKeep),
        RetentionRules.DeleteOlderThan("run_locks", "run_locks", "ended_at", () => economy().RunLockKeep),
        RetentionRules.ProcessedEvents("economy_processed_events", () => retention().ProcessedKeep),
    ];

    /// <summary>
    /// DR15: each unclaimed gift past <c>Economy:GiftExpiry</c> gets <c>expired_at</c> and, in the same transaction, one
    /// <c>GiftExpired</c> fact in <c>economy_outbox</c> (Analytics counts it). It only records the expiry: the claim refuses a gift by
    /// its age, whether this rule ran yet or not. Locks each gift with <c>SKIP LOCKED</c>, as the claim locks it (F13).
    /// </summary>
    public static RetentionRule GiftExpiry(Func<TimeSpan> expiry) => new("gift_expiry",
        async (context, ct) =>
        {
            var expired = new List<(Guid Gift, Guid Player, int Gems, DateTimeOffset SentAt)>();
            await using (var mark = context.Command(
                             """
                             WITH due AS (
                               SELECT gift_id FROM gifts WHERE claimed_at IS NULL AND expired_at IS NULL AND created_at <= $1
                               ORDER BY created_at LIMIT $2 FOR UPDATE SKIP LOCKED)
                             UPDATE gifts g SET expired_at = $3 FROM due WHERE g.gift_id = due.gift_id
                             RETURNING g.gift_id, g.player_id, g.gems, g.created_at
                             """, (context.Now - expiry()).ToUniversalTime(), context.BatchSize, context.Now.ToUniversalTime()))
            await using (var reader = await mark.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    expired.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetFieldValue<DateTimeOffset>(3)));
                }
            }

            foreach (var (gift, player, gems, sentAt) in expired)
            {
                await EconomyFactWriter.WriteAsync(context.Connection, context.Transaction, EconomyFactWriter.OutboxTable,
                    EconomyFactIds.GiftExpired(gift), EconomyFactTypes.GiftExpired, player, Guid.Empty,
                    new GiftExpired(gift, gems, sentAt, context.Now), context.Now, ct);
            }

            return expired.Count;
        },
        (context, ct) => context.CountAsync(
            """
            SELECT count(*) FROM (SELECT 1 FROM gifts WHERE claimed_at IS NULL AND expired_at IS NULL AND created_at <= $1 LIMIT $2) AS e
            """, ct, (context.Now - expiry()).ToUniversalTime(), context.BacklogCap))
    {
        Tables = [],
        Result = RetentionResults.Expired,
    };

    /// <summary>Registers the host with Economy's rules and options.</summary>
    public static IServiceCollection AddEconomyRetention(this IServiceCollection services)
    {
        services.AddOptions<EconomyRetentionOptions>().BindConfiguration(RetentionOptions.Section)
            .Validate(o => o.RequestKeep > TimeSpan.Zero && o.RunLockKeep > TimeSpan.Zero,
                "Retention: RequestKeep and RunLockKeep positive.")
            .ValidateOnStart();
        return services.AddRetention(sp =>
        {
            var retention = sp.GetRequiredService<IOptionsMonitor<RetentionOptions>>();
            var economy = sp.GetRequiredService<IOptionsMonitor<EconomyRetentionOptions>>();
            var options = sp.GetRequiredService<IOptionsMonitor<EconomyOptions>>();
            return new RetentionSettings
            {
                Service = Service,
                DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
                Migrations = sp.GetRequiredService<EconomyMigrations>(),
                Rules = Rules(() => retention.CurrentValue, () => economy.CurrentValue, () => options.CurrentValue),
                MeasuredTables = MeasuredTables,
            };
        });
    }
}
