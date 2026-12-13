using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Challenges;

namespace Rpg.Challenges;

/// <summary>
/// Spec challenges 3.7 (slice 4j): the Challenges service's API, reached through the API's <c>ChallengesProxy</c> (J13). The service
/// validates the token again and refuses service tokens. A player reads only their own progress; the admin writes need
/// <c>economy-admin</c>, the redrive <c>ops-admin</c>. Errors are 400 1601 and 403 1302, never a verdict.
/// </summary>
public static class ChallengeEndpoints
{
    public static void MapChallengeEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization();
        api.MapGet("/challenges", ReadAsync);
        api.MapGet("/admin/challenges/catalog", CatalogAsync);
        api.MapPut("/admin/challenges/catalog", PutCatalogAsync);
        api.MapPut("/admin/challenges/rewards/{ruleId}", PutRuleAsync);
        api.MapPut("/admin/challenges/weeks/{weekKey}", PinWeekAsync);
        api.MapDelete("/admin/challenges/weeks/{weekKey}", UnpinWeekAsync);
        api.MapPut("/admin/challenges/days/{dayKey}", PinDayAsync);
        api.MapDelete("/admin/challenges/days/{dayKey}", UnpinDayAsync);
        api.MapPost("/admin/challenges/redrive", RedriveAsync);
    }

    private static IResult Invalid(string detail) => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        title: "Invalid challenge catalog", detail: detail,
        extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ChallengeCatalogInvalid });

    private static IResult Forbidden(ChallengeMetrics metrics, string role)
    {
        metrics.AuthForbidden(role);
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Admin required",
            detail: $"This endpoint needs the {role} role.",
            extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.AdminRequired });
    }

    /// <summary>The service's clock for the week (with the Development offset, as the consumer's).</summary>
    private static DateTimeOffset Now(TimeProvider clock, ChallengeFactsHandler handler) => clock.GetUtcNow() + handler.ClockOffset;

    // ---- GET /api/v1/challenges (J15) ---------------------------------------------------------------------------------

    private static async Task<IResult> ReadAsync(HttpContext context, NpgsqlDataSource data, ChallengeStore store,
        ChallengeFactsHandler handler, ChallengeMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        var player = context.User.Player();
        var now = Now(clock, handler);
        var weekKey = ChallengeWeeks.WeekKey(now);
        var weekEnds = ChallengeWeeks.WeekEndsAt(now);
        var (dayKey, dayEnds) = (ChallengeWeeks.DayKey(now), ChallengeWeeks.DayEndsAt(now));
        if (await store.CurrentCatalogAsync(now, ct) is not { } catalog)
        {
            metrics.Read("no_catalog");
            return Results.Ok(new ChallengesResponse(weekKey, weekEnds, [], [], [], dayKey, dayEnds, []));
        }

        await using var connection = await data.OpenConnectionAsync(ct);
        var week = await store.WeekAsync(connection, null, catalog, now, ct);
        var rules = await ChallengeStore.RewardRulesAsync(connection, null, ct);
        string[] keys = [ChallengeCycles.Once, weekKey, dayKey];
        var values = new Dictionary<(string, string), long>();
        await using (var select = new NpgsqlCommand(
                         "SELECT challenge_id, cycle_key, value FROM challenge_progress WHERE player_id = $1 AND cycle_key = ANY($2)",
                         connection))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = player.Id });
            select.Parameters.Add(new NpgsqlParameter { Value = keys });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                values[(reader.GetString(0), reader.GetString(1))] = reader.GetInt64(2);
            }
        }

        var last = new Dictionary<(string, string), DateTimeOffset>();
        await using (var select = new NpgsqlCommand(
                         """
                         SELECT challenge_id, cycle_key, max(recorded_at) FROM challenge_completions
                         WHERE player_id = $1 AND cycle_key = ANY($2) GROUP BY challenge_id, cycle_key
                         """, connection))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = player.Id });
            select.Parameters.Add(new NpgsqlParameter { Value = keys });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                last[(reader.GetString(0), reader.GetString(1))] = reader.GetFieldValue<DateTimeOffset>(2);
            }
        }

        ChallengeProgressDto Dto(ChallengeEntry entry)
        {
            var key = (entry.Id, ChallengeWeeks.CycleKey(entry.Cycle, now));
            var value = values.GetValueOrDefault(key);
            var done = entry.Tiers.Count(t => t <= value);
            var rule = ChallengeStore.RuleAt(rules, entry.RewardRule, now);
            return new ChallengeProgressDto(entry, value, done, done < entry.Tiers.Count ? entry.Tiers[done] : null, rule?.Amount ?? 0,
                rule?.Currency ?? ChallengeValidator.Gems, last.TryGetValue(key, out var at) ? at : null);
        }

        var weekly = week.Ordered.Where(catalog.ById.ContainsKey).Select(id => Dto(catalog.ById[id])).ToList();
        var daily = week.DayOrdered.Where(catalog.ById.ContainsKey).Select(id => Dto(catalog.ById[id])).ToList();
        var others = catalog.Entries.Where(e => e.Cycle == ChallengeCycles.Once).OrderBy(e => e.Id, StringComparer.Ordinal)
            .Select(Dto).ToList();
        metrics.Read("ok");
        return Results.Ok(new ChallengesResponse(weekKey, weekEnds, week.PartyOrdered, weekly, others, dayKey, dayEnds, daily));
    }

    // ---- admin (economy-admin) ----------------------------------------------------------------------------------------

    private static async Task<IResult> CatalogAsync(HttpContext context, ChallengeStore store, ChallengeFactsHandler handler,
        ChallengeMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return Forbidden(metrics, PlayerAuth.EconomyAdminRole);
        }

        return await store.CurrentCatalogAsync(Now(clock, handler), ct) is { } catalog
            ? Results.Ok(new ChallengeCatalogRequest(catalog.Entries, catalog.WeeklyPartyPool))
            : Results.NotFound();
    }

    private static async Task<IResult> PutCatalogAsync(HttpContext context, ChallengeCatalogRequest? request, NpgsqlDataSource data,
        ChallengeMigrations migrations, IOptions<ChallengeOptions> options, ChallengeFactsHandler handler, ChallengeMetrics metrics,
        TimeProvider clock, CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return Forbidden(metrics, PlayerAuth.EconomyAdminRole);
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var rules = (await ChallengeStore.RewardRulesAsync(connection, transaction, ct)).Keys.ToHashSet(StringComparer.Ordinal);
        if (ChallengeValidator.Validate(request, rules, options.Value.WeeklyPartySize) is { } problem)
        {
            metrics.Admin("catalog", "invalid");
            return Invalid(problem);
        }

        var response = await ChallengeStore.InsertCatalogAsync(connection, transaction, request!, context.User.Player().Name,
            Now(clock, handler), ct);
        await transaction.CommitAsync(ct);
        metrics.Admin("catalog", "ok");
        return Results.Ok(response);
    }

    private static async Task<IResult> PutRuleAsync(HttpContext context, string ruleId, ChallengeRewardRuleRequest? request,
        NpgsqlDataSource data, ChallengeMigrations migrations, ChallengeFactsHandler handler, ChallengeMetrics metrics, TimeProvider clock,
        CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return Forbidden(metrics, PlayerAuth.EconomyAdminRole);
        }

        if (ChallengeValidator.ValidateRule(ruleId, request) is { } problem)
        {
            metrics.Admin("reward", "invalid");
            return Invalid(problem);
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var response = await ChallengeStore.InsertRuleAsync(connection, transaction, ruleId, request!, context.User.Player().Name,
            Now(clock, handler), ct);
        await transaction.CommitAsync(ct);
        metrics.Admin("reward", "ok");
        return Results.Ok(response);
    }

    /// <summary>
    /// J8: pins a week's drawn set by hand (an event): the ids replace the draw, the <c>always</c> entries stay. Every id must be in
    /// the current catalog's weekly pool. A week already counting keeps what it counted; facts after the pin count against it.
    /// </summary>
    private static async Task<IResult> PinWeekAsync(HttpContext context, string weekKey, ChallengeWeekRequest? request,
        NpgsqlDataSource data, ChallengeStore store, ChallengeFactsHandler handler, ChallengeMigrations migrations,
        ChallengeMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return Forbidden(metrics, PlayerAuth.EconomyAdminRole);
        }

        if (!ChallengeWeeks.IsWeekKey(weekKey))
        {
            metrics.Admin("week", "invalid");
            return Invalid("The week key is an ISO week, e.g. 2026-W49.");
        }

        var catalog = await store.CurrentCatalogAsync(Now(clock, handler), ct);
        if (request?.EntryIds is not { Count: >= 1 and <= ChallengeValidator.MaxListItems } ids || catalog is null
            || ids.Any(id => id is null || !catalog.ById.TryGetValue(id, out var entry) || !entry.WeeklyPool)
            || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
        {
            metrics.Admin("week", "invalid");
            return Invalid($"1 to {ChallengeValidator.MaxListItems} distinct ids of the current catalog's weekly pool are required.");
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var command = data.CreateCommand(
            """
            INSERT INTO challenge_weeks (week_key, entry_ids, pinned_by, pinned_at) VALUES ($1, $2, $3, $4)
            ON CONFLICT (week_key) DO UPDATE SET entry_ids = EXCLUDED.entry_ids, pinned_by = EXCLUDED.pinned_by, pinned_at = EXCLUDED.pinned_at
            """);
        foreach (var value in new object[] { weekKey, ids.ToArray(), context.User.Player().Name, clock.GetUtcNow().ToUniversalTime() })
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(ct);
        metrics.Admin("week", "ok");
        return Results.Ok(new ChallengeWeekRequest([.. ids]));   // the set now pinned
    }

    private static async Task<IResult> UnpinWeekAsync(HttpContext context, string weekKey, NpgsqlDataSource data,
        ChallengeMigrations migrations, ChallengeMetrics metrics, CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return Forbidden(metrics, PlayerAuth.EconomyAdminRole);
        }

        if (!ChallengeWeeks.IsWeekKey(weekKey))
        {
            metrics.Admin("week", "invalid");
            return Invalid("The week key is an ISO week, e.g. 2026-W49.");
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var command = data.CreateCommand("DELETE FROM challenge_weeks WHERE week_key = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = weekKey });
        await command.ExecuteNonQueryAsync(ct);
        metrics.Admin("week", "unpinned");
        return Results.NoContent();
    }

    /// <summary>
    /// Spec daily-challenges DC5: pins a day's set by hand, as a week's (<see cref="PinWeekAsync"/>): the ids replace the draw. Every
    /// id must be in the current catalog's daily pool. A day already counting keeps what it counted; facts after the pin count
    /// against it (D10).
    /// </summary>
    private static async Task<IResult> PinDayAsync(HttpContext context, string dayKey, ChallengeDayRequest? request,
        NpgsqlDataSource data, ChallengeStore store, ChallengeFactsHandler handler, ChallengeMigrations migrations,
        ChallengeMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return Forbidden(metrics, PlayerAuth.EconomyAdminRole);
        }

        if (!ChallengeWeeks.IsDayKey(dayKey))
        {
            metrics.Admin("day", "invalid");
            return Invalid("The day key is an ISO date, e.g. 2026-12-13.");
        }

        var catalog = await store.CurrentCatalogAsync(Now(clock, handler), ct);
        if (request?.EntryIds is not { Count: >= 1 and <= ChallengeValidator.MaxListItems } ids || catalog is null
            || ids.Any(id => id is null || !catalog.ById.TryGetValue(id, out var entry) || !entry.DailyPool)
            || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
        {
            metrics.Admin("day", "invalid");
            return Invalid($"1 to {ChallengeValidator.MaxListItems} distinct ids of the current catalog's daily pool are required.");
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var command = data.CreateCommand(
            """
            INSERT INTO challenge_days (day_key, entry_ids, pinned_by, pinned_at) VALUES ($1, $2, $3, $4)
            ON CONFLICT (day_key) DO UPDATE SET entry_ids = EXCLUDED.entry_ids, pinned_by = EXCLUDED.pinned_by, pinned_at = EXCLUDED.pinned_at
            """);
        foreach (var value in new object[] { dayKey, ids.ToArray(), context.User.Player().Name, clock.GetUtcNow().ToUniversalTime() })
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(ct);
        metrics.Admin("day", "ok");
        return Results.Ok(new ChallengeDayRequest([.. ids]));   // the set now pinned
    }

    private static async Task<IResult> UnpinDayAsync(HttpContext context, string dayKey, NpgsqlDataSource data,
        ChallengeMigrations migrations, ChallengeMetrics metrics, CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return Forbidden(metrics, PlayerAuth.EconomyAdminRole);
        }

        if (!ChallengeWeeks.IsDayKey(dayKey))
        {
            metrics.Admin("day", "invalid");
            return Invalid("The day key is an ISO date, e.g. 2026-12-13.");
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var command = data.CreateCommand("DELETE FROM challenge_days WHERE day_key = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = dayKey });
        await command.ExecuteNonQueryAsync(ct);
        metrics.Admin("day", "unpinned");
        return Results.NoContent();
    }

    // ---- redrive (ops-admin) ------------------------------------------------------------------------------------------

    private static async Task<IResult> RedriveAsync(HttpContext context, ChallengeRedriveRequest? request,
        FactRedrive<ChallengeFactsHandler> redrive, ChallengeMetrics metrics, CancellationToken ct)
    {
        if (!context.User.IsOpsAdmin())
        {
            return Forbidden(metrics, PlayerAuth.OpsAdminRole);
        }

        var result = await redrive.RunAsync(request?.EventId, ct);
        metrics.Redriven(result.Redriven);
        return Results.Accepted(value: new ChallengeRedriveResponse(result.Redriven, result.StillParked));
    }
}
