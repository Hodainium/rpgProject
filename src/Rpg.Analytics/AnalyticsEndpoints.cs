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
            await using var command = new NpgsqlCommand("SELECT * FROM review_flags($1) LIMIT $2", connection);
            command.Parameters.Add(new NpgsqlParameter { Value = options.Value.FastGapMs });
            command.Parameters.Add(new NpgsqlParameter { Value = rows });
            var flags = new List<ReviewFlagRow>();
            await using (var reader = await command.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    flags.Add(new ReviewFlagRow(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                        reader.GetInt64(4)));
                }
            }

            // Flags are computed live, not from the views: as of now, over the last 7 days.
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return Results.Ok(new AnalyticsPage<ReviewFlagRow>(clock.GetUtcNow(), false, today.AddDays(-7), today, flags));
        }).RequireAuthorization();

        app.MapPost("/api/v1/analytics/admin/redrive", async (HttpContext context, RedriveRequest? request,
            FactRedrive<FactProjector> redrive, AnalyticsMetrics metrics, CancellationToken ct) =>
        {
            if (!context.User.IsOpsAdmin())
            {
                return Forbidden(metrics, PlayerAuth.OpsAdminRole);
            }

            var result = await redrive.RunAsync(request?.EventId, ct);
            return Results.Ok(new RedriveResponse(result.Redriven, result.StillParked));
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

            var verifiedOnly = verified ?? true;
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
                _ => Page(asOf, verifiedOnly, window, await query.ReadAsync(
                    """
                    SELECT encounter_id, outcome, sum(battles)::bigint
                    FROM agg_encounters WHERE {0} GROUP BY encounter_id, outcome ORDER BY 3 DESC, 1, 2 LIMIT $4
                    """, r => new EncounterStat(r.GetString(0), r.GetString(1), r.GetInt64(2)), ct)),
            };
        }).RequireAuthorization();
    }

    /// <summary>The views' window and split: <c>$1</c> from, <c>$2</c> to, <c>$3</c> verified only, <c>$4</c> the limit.</summary>
    private sealed record AreaQuery(NpgsqlConnection Connection, DateOnly From, DateOnly To, bool VerifiedOnly, int Limit)
    {
        public async Task<List<T>> ReadAsync<T>(string sql, Func<NpgsqlDataReader, T> row, CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(
                sql.Replace("{0}", "day BETWEEN $1 AND $2 AND (NOT $3 OR verified)", StringComparison.Ordinal), Connection);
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
