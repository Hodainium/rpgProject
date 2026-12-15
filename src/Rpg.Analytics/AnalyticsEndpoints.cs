using System.Globalization;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Api.V1;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics 3.6, G13: the read API. It reads only the materialized views (and <c>review_flags</c>), so it is
/// stateless and any replica serves it. Areas and live tiles need <c>analytics-reader</c> (or <c>ops-admin</c>); the flags and
/// the redrive need <c>ops-admin</c>. The leaderboards (G17) are for any signed-in player.
/// </summary>
public static class AnalyticsEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 500;
    public const int DefaultDays = 30;
    public const int MaxDays = 366;
    public const int MaxLiveHours = 48;

    public static void MapAnalyticsEndpoints(this WebApplication app)
    {
        // G13, G17: any signed-in player. Ranked by Redis (rebuilt from Postgres on a miss), details from Postgres.
        app.MapGet("/api/v1/analytics/leaderboards/{board}", async (string board, string? scope, int? limit,
            Leaderboards leaderboards, IOptions<AnalyticsOptions> options, CancellationToken ct) =>
        {
            if (!LeaderboardBoards.All.Contains(board))
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown board",
                    detail: $"board is one of {string.Join(", ", LeaderboardBoards.All)}.");
            }

            var size = options.Value.LeaderboardSize;
            if ((limit ?? Math.Min(DefaultLimit, size)) is not (>= 1 and var rows) || rows > size)
            {
                return BadRequest($"limit is 1-{size} (what a board holds).");
            }

            var where = scope ?? LeaderboardBoards.AllScope;
            if (!await leaderboards.IsKnownScopeAsync(where, ct))
            {
                return BadRequest("scope is all or the id of a character that was ever in a party.");
            }

            return Results.Ok(await leaderboards.ReadAsync(board, where, rows, ct));
        }).RequireAuthorization();

        app.MapGet("/api/v1/analytics/live", async (HttpContext context, int? hours, bool? verified, NpgsqlDataSource data,
            AnalyticsMigrations migrations, AnalyticsMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsAnalyticsReader())
            {
                return Forbidden(metrics, PlayerAuth.AnalyticsReaderRole);
            }

            var window = hours ?? 24;
            if (window is < 1 or > MaxLiveHours)
            {
                return BadRequest($"hours is 1-{MaxLiveHours}.");
            }

            await migrations.EnsureMigratedAsync(ct);
            await using var connection = await data.OpenConnectionAsync(ct);
            var asOf = await AsOfAsync(connection, ct);
            await using var command = new NpgsqlCommand(
                """
                SELECT hour, sum(runs_started)::bigint, sum(runs_won)::bigint, sum(battles)::bigint, sum(items_taken)::bigint
                FROM agg_live_hourly
                WHERE hour > date_trunc('hour', now(), 'UTC') - make_interval(hours => $1) AND (NOT $2 OR verified)
                GROUP BY hour ORDER BY hour DESC
                """, connection);
            command.Parameters.Add(new NpgsqlParameter { Value = window });
            command.Parameters.Add(new NpgsqlParameter { Value = verified ?? true });
            var buckets = new List<LiveBucket>();
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    buckets.Add(new LiveBucket(new DateTimeOffset(reader.GetDateTime(0), TimeSpan.Zero), reader.GetInt64(1),
                        reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
                }
            }

            return Results.Ok(new LiveTilesResponse(asOf, buckets));
        }).RequireAuthorization();

        app.MapGet("/api/v1/analytics/flags", async (HttpContext context, int? limit, NpgsqlDataSource data,
            AnalyticsMigrations migrations, AnalyticsMetrics metrics, IOptions<AnalyticsOptions> options, TimeProvider clock,
            CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return Forbidden(metrics, PlayerAuth.OpsAdminRole);
            }

            if (Limit(limit) is not { } rows)
            {
                return BadRequest($"limit is 1-{MaxLimit}.");
            }

            await migrations.EnsureMigratedAsync(ct);
            await using var connection = await data.OpenConnectionAsync(ct);
            // Spec live-dashboard L10: each player's name beside the id (the join keeps the function's order explicit).
            await using var command = new NpgsqlCommand(
                """
                SELECT f.player_id, f.runs, f.abandoned, f.rollbacks, f.fast_gap_actions, p.display_name
                FROM review_flags($1) f LEFT JOIN players p USING (player_id)
                ORDER BY f.fast_gap_actions DESC, f.rollbacks DESC, f.abandoned DESC, f.player_id LIMIT $2
                """, connection);
            command.Parameters.Add(new NpgsqlParameter { Value = options.Value.FastGapMs });
            command.Parameters.Add(new NpgsqlParameter { Value = rows });
            var flags = new List<ReviewFlagRow>();
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    flags.Add(new ReviewFlagRow(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                        reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
                }
            }

            // Flags are computed live, not from the views: as of now, over the last 7 days.
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return Results.Ok(new AnalyticsPage<ReviewFlagRow>(clock.GetUtcNow(), false, today.AddDays(-7), today, flags));
        }).RequireAuthorization();

        // Spec live-dashboard L7: the live counts, from one shared snapshot per process (F10).
        app.MapGet("/api/v1/analytics/now", async (HttpContext context, NowSnapshots snapshots, AnalyticsMetrics metrics,
            CancellationToken ct) =>
        {
            if (!context.User.IsAnalyticsReader())
            {
                return Forbidden(metrics, PlayerAuth.AnalyticsReaderRole);
            }

            return Results.Ok(await snapshots.GetAsync(ct));
        }).RequireAuthorization();

        // Spec live-dashboard L9: the newest facts across kinds, newest first; no cursor.
        app.MapGet("/api/v1/analytics/feed", async (HttpContext context, int? limit, string? kinds, LiveFeed feed,
            AnalyticsMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsAnalyticsReader())
            {
                return Forbidden(metrics, PlayerAuth.AnalyticsReaderRole);
            }

            if ((limit ?? LiveFeed.DefaultLimit) is not (>= 1 and <= LiveFeed.MaxLimit and var rows))
            {
                return BadRequest($"limit is 1-{LiveFeed.MaxLimit}.");
            }

            if (LiveFeed.ParseKinds(kinds) is not { } wanted)
            {
                return BadRequest($"kinds is a comma-separated list of {string.Join(", ", Enum.GetNames<FeedKind>())}.");
            }

            return Results.Ok(await feed.ReadAsync(rows, wanted, ct));
        }).RequireAuthorization();

        // Spec analytics-economy AE3: the run, economy and challenge parked tables in that order, each by its own handler (an event id
        // is looked up in each); the counts are summed.
        app.MapPost("/api/v1/analytics/admin/redrive", async (HttpContext context, RedriveRequest? request,
            FactRedrive<FactProjector> runs, FactRedrive<EconomyFactProjector> economy, FactRedrive<ChallengeFactProjector> challenges,
            AnalyticsMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return Forbidden(metrics, PlayerAuth.OpsAdminRole);
            }

            var eventId = request?.EventId;
            FactRedriveResult[] results =
                [await runs.RunAsync(eventId, ct), await economy.RunAsync(eventId, ct), await challenges.RunAsync(eventId, ct)];
            return Results.Ok(new RedriveResponse(results.Sum(r => r.Redriven), results.Sum(r => r.StillParked)));
        }).RequireAuthorization();

        app.MapGet("/api/v1/analytics/{area}", async (HttpContext context, string area, bool? verified, string? from,
            string? to, int? limit, NpgsqlDataSource data, AnalyticsMigrations migrations, AnalyticsMetrics metrics,
            TimeProvider clock, CancellationToken ct) =>
        {
            if (!context.User.IsAnalyticsReader())
            {
                return Forbidden(metrics, PlayerAuth.AnalyticsReaderRole);
            }

            if (!AnalyticsAreas.All.Contains(area))
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown area",
                    detail: $"area is one of {string.Join(", ", AnalyticsAreas.All)}.");
            }

            if (Limit(limit) is not { } rows)
            {
                return BadRequest($"limit is 1-{MaxLimit}.");
            }

            if (Window(from, to, clock) is not { } window)
            {
                return BadRequest($"from and to are UTC dates (yyyy-MM-dd), from not after to, at most {MaxDays} days.");
            }

            // Spec analytics-economy AE5: the economy and challenge areas have no split; verified=false gives the same rows.
            var verifiedOnly = EconomyAreas.Contains(area) || (verified ?? true);
            await migrations.EnsureMigratedAsync(ct);
            await using var connection = await data.OpenConnectionAsync(ct);
            var asOf = await AsOfAsync(connection, ct);
            var query = new AreaQuery(connection, window.From, window.To, verifiedOnly, rows);
            return area switch
            {
                AnalyticsAreas.Characters => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT character_id, sum(runs)::bigint, sum(wins)::bigint, sum(ended_runs)::bigint, sum(floors_reached_sum)::bigint
                    FROM agg_characters WHERE {0} GROUP BY character_id ORDER BY 2 DESC, 1 LIMIT $4
                    """, r => new CharacterStat(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)), ct)),
                AnalyticsAreas.Parties => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT party_key, sum(runs)::bigint, sum(wins)::bigint, sum(floors_reached_sum)::bigint
                    FROM agg_parties WHERE {0} GROUP BY party_key ORDER BY 2 DESC, 1 LIMIT $4
                    """, r => new PartyStat(r.GetString(0).Split(',', StringSplitOptions.RemoveEmptyEntries), r.GetInt64(1),
                        r.GetInt64(2), r.GetInt64(3)), ct)),
                AnalyticsAreas.Moves => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT unit_id, ability, sum(uses)::bigint, sum(extra)::bigint, sum(interrupts)::bigint
                    FROM agg_moves WHERE {0} GROUP BY unit_id, ability ORDER BY 3 DESC, 1, 2 LIMIT $4
                    """, r => new MoveStat(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)), ct)),
                AnalyticsAreas.Items => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT item_id, kind, source, character_id, sum(offered)::bigint, sum(taken)::bigint, sum(bought)::bigint,
                           sum(coins_spent)::bigint
                    FROM agg_items WHERE {0} GROUP BY item_id, kind, source, character_id
                    ORDER BY 6 DESC, 5 DESC, 1, 2, 3, 4 LIMIT $4
                    """, r => new ItemStat(r.GetString(0), r.GetString(1), r.GetString(2),
                        r.GetString(3) is { Length: > 0 } character ? character : null, r.GetInt64(4), r.GetInt64(5),
                        r.GetInt64(6), r.GetInt64(7)), ct)),
                AnalyticsAreas.Events => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT event_id, page, choice, sum(chosen)::bigint
                    FROM agg_events WHERE {0} GROUP BY event_id, page, choice ORDER BY 4 DESC, 1, 2, 3 LIMIT $4
                    """, r => new EventDecisionStat(r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt64(3)), ct)),
                AnalyticsAreas.Runs => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT run_structure_id, status, floor_reached, sum(runs)::bigint
                    FROM agg_runs WHERE {0} GROUP BY run_structure_id, status, floor_reached ORDER BY 4 DESC, 1, 2, 3 LIMIT $4
                    """, r => new RunDepthStat(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt64(3)), ct)),
                AnalyticsAreas.Packs => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT pack_id, sum(bought)::bigint, sum(gems_spent)::bigint, sum(opened)::bigint, sum(refunded)::bigint,
                           sum(gems_refunded)::bigint
                    FROM agg_packs WHERE {window} GROUP BY pack_id ORDER BY 2 DESC, 4 DESC, 1 LIMIT $4
                    """, r => new PackStat(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)), ct)),
                AnalyticsAreas.Pulls => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT pack_id, rarity, sum(pulled)::bigint, sum(auto_dusted)::bigint, sum(pity)::bigint
                    FROM agg_pulls WHERE {window} GROUP BY pack_id, rarity ORDER BY 3 DESC, 1, 2 LIMIT $4
                    """, r => new PullStat(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)), ct)),
                AnalyticsAreas.Cards => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT card_id, rarity, sum(pulled)::bigint, sum(auto_dusted)::bigint, sum(dusted)::bigint, sum(crafted)::bigint,
                           sum(dust_gained)::bigint, sum(dust_spent)::bigint
                    FROM agg_cards WHERE {window} GROUP BY card_id, rarity ORDER BY 3 DESC, 6 DESC, 1, 2 LIMIT $4
                    """, r => new CardStat(r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                        r.GetInt64(6), r.GetInt64(7)), ct)),
                AnalyticsAreas.Currency => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT currency, direction, reason, sum(amount)::bigint, sum(changes)::bigint
                    FROM agg_currency WHERE {window} GROUP BY currency, direction, reason ORDER BY 4 DESC, 1, 2, 3 LIMIT $4
                    """, r => new CurrencyFlowStat(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)), ct)),
                // Players: distinct over the whole window, from the base table at read time (not a sum of days).
                AnalyticsAreas.Challenges => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT a.challenge_id, a.tier, sum(a.completions)::bigint,
                           (SELECT count(DISTINCT c.player_id) FROM challenge_completions c
                            WHERE c.challenge_id = a.challenge_id AND c.tier = a.tier
                              AND (c.completed_at AT TIME ZONE 'UTC')::date BETWEEN $1 AND $2),
                           sum(a.amount)::bigint, sum(a.granted)::bigint
                    FROM agg_challenges a WHERE {window} GROUP BY a.challenge_id, a.tier ORDER BY 3 DESC, 1, 2 LIMIT $4
                    """, r => new ChallengeStat(r.GetString(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4),
                        r.GetInt64(5)), ct)),
                // AE8: a snapshot; the window is echoed, not applied.
                AnalyticsAreas.Balances => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    "SELECT currency, accounts, held, p50, p90, max FROM agg_balances ORDER BY accounts DESC, currency LIMIT $4",
                    r => new BalanceStat(r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5)), ct)),
                // One row: the window's sends, claims and expiries (spec data-retention DR15), and the gifts neither claimed nor
                // expired as of now.
                AnalyticsAreas.Gifts => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT COALESCE(sum(sent), 0)::bigint, COALESCE(sum(gems_sent), 0)::bigint, COALESCE(sum(claimed), 0)::bigint,
                           COALESCE(sum(gems_claimed), 0)::bigint, COALESCE(sum(expired), 0)::bigint,
                           COALESCE(sum(gems_expired), 0)::bigint, u.gifts, u.gems
                    FROM (SELECT count(*) AS gifts, COALESCE(sum(g.gems), 0)::bigint AS gems FROM gifts_sent g
                          WHERE NOT EXISTS (SELECT 1 FROM gem_credits c WHERE c.reason = 'gift_claim' AND c.gift_id = g.gift_id)
                            AND NOT EXISTS (SELECT 1 FROM gifts_expired e WHERE e.gift_id = g.gift_id)) u
                    LEFT JOIN agg_gifts a ON {window}
                    GROUP BY u.gifts, u.gems LIMIT $4
                    """, r => new GiftStat(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                        r.GetInt64(6), r.GetInt64(7)), ct)),
                _ => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT encounter_id, outcome, sum(battles)::bigint
                    FROM agg_encounters WHERE {0} GROUP BY encounter_id, outcome ORDER BY 3 DESC, 1, 2 LIMIT $4
                    """, r => new EncounterStat(r.GetString(0), r.GetString(1), r.GetInt64(2)), ct)),
            };
        }).RequireAuthorization();
    }

    /// <summary>The areas of spec analytics-economy (AE5: no verified split).</summary>
    private static readonly HashSet<string> EconomyAreas =
    [
        AnalyticsAreas.Packs, AnalyticsAreas.Pulls, AnalyticsAreas.Cards, AnalyticsAreas.Currency, AnalyticsAreas.Challenges,
        AnalyticsAreas.Balances, AnalyticsAreas.Gifts,
    ];

    /// <summary>
    /// The views' window and split: <c>$1</c> from, <c>$2</c> to, <c>$3</c> verified only, <c>$4</c> the limit. <c>{0}</c> is the
    /// window and the split (the run areas), <c>{window}</c> the window alone (the economy areas, AE5).
    /// </summary>
    private sealed record AreaQuery(NpgsqlConnection Connection, DateOnly From, DateOnly To, bool VerifiedOnly, int Limit)
    {
        public async Task<List<T>> ReadAsync<T>(string sql, Func<NpgsqlDataReader, T> row, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(
                sql.Replace("{0}", "day BETWEEN $1 AND $2 AND (NOT $3 OR verified)", StringComparison.Ordinal)
                    .Replace("{window}", "day BETWEEN $1 AND $2", StringComparison.Ordinal), Connection);
            command.Parameters.Add(new NpgsqlParameter { Value = From });
            command.Parameters.Add(new NpgsqlParameter { Value = To });
            command.Parameters.Add(new NpgsqlParameter { Value = VerifiedOnly });
            command.Parameters.Add(new NpgsqlParameter { Value = Limit });
            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(row(reader));
            }

            return rows;
        }
    }

    private static IResult Page<T>(DateTimeOffset asOf, bool verifiedOnly, (DateOnly From, DateOnly To) window, List<T> rows) =>
        Results.Ok(new AnalyticsPage<T>(asOf, verifiedOnly, window.From, window.To, rows));

    /// <summary>When the views were last refreshed (G7); <see cref="DateTimeOffset.MinValue"/> before the first refresh.</summary>
    private static async Task<DateTimeOffset> AsOfAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT refreshed_at FROM view_refreshes WHERE id = 1", connection);
        return await command.ExecuteScalarAsync(ct) is DateTime at ? new DateTimeOffset(at, TimeSpan.Zero) : DateTimeOffset.MinValue;
    }

    private static int? Limit(int? limit) => (limit ?? DefaultLimit) is var n and >= 1 and <= MaxLimit ? n : null;

    /// <summary>
    /// UTC dates, default the last <see cref="DefaultDays"/> days up to today; at most <see cref="MaxDays"/> days. Null when
    /// invalid.
    /// </summary>
    public static (DateOnly From, DateOnly To)? Window(string? from, string? to, TimeProvider clock)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        DateOnly end = today, start;
        if (to is not null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
        {
            return null;
        }

        if (from is null)
        {
            start = end.AddDays(1 - DefaultDays);
        }
        else if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
        {
            return null;
        }

        return start <= end && end.DayNumber - start.DayNumber < MaxDays ? (start, end) : null;
    }

    private static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad parameter", detail: detail);

    private static IResult Forbidden(AnalyticsMetrics metrics, string role)
    {
        metrics.AuthForbidden(role);   // spec player-auth 5
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Role required",
            detail: $"This endpoint needs the {role} role.",
            extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.AdminRequired });
    }
}
