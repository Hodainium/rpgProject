using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Serialization;

namespace Rpg.Challenges;

/// <summary>A reward rule's version (J6).</summary>
public sealed record RewardRuleVersion(string RuleId, int Version, string Currency, int Amount, DateTimeOffset EffectiveFrom);

/// <summary>
/// The reference data of spec challenges 3.4: catalog versions, reward rule versions and pinned weeks. A version is immutable once
/// written, so parsed catalogs are kept in memory by version; the list of versions (a few rows) is read from Postgres whenever it
/// is asked for, so a PUT on another replica is seen at once. "In force at t" is the latest version whose <c>effective_from</c> is
/// at or before t, and before the first version, the first version (a fact never counts against nothing for want of a clock tick).
/// </summary>
public sealed class ChallengeStore(NpgsqlDataSource dataSource, ChallengeMigrations migrations, IOptions<ChallengeOptions> options)
{
    private readonly ConcurrentDictionary<int, CatalogVersion> _catalogs = new();

    public ChallengeOptions Options => options.Value;

    /// <summary>Every catalog version's number and start, oldest first.</summary>
    private static async Task<List<(int Version, DateTimeOffset From)>> CatalogVersionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, CancellationToken ct)
    {
        var versions = new List<(int, DateTimeOffset)>();
        await using var select = new NpgsqlCommand("SELECT version, effective_from FROM challenge_catalogs ORDER BY version",
            connection, transaction);
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            versions.Add((reader.GetInt32(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }

        return versions;
    }

    /// <summary>The catalogs a batch may need: a lookup of the one in force at any time. Null when there is no catalog at all.</summary>
    public async Task<Func<DateTimeOffset, CatalogVersion>?> CatalogsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        CancellationToken ct)
    {
        var versions = await CatalogVersionsAsync(connection, transaction, ct);
        if (versions.Count == 0)
        {
            return null;
        }

        var loaded = new List<CatalogVersion>(versions.Count);
        foreach (var (version, _) in versions)
        {
            loaded.Add(await LoadAsync(connection, transaction, version, ct));
        }

        return at => InForce(loaded, at, v => v.EffectiveFrom);
    }

    public async Task<CatalogVersion?> CurrentCatalogAsync(DateTimeOffset at, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await CatalogsAsync(connection, null, ct) is { } lookup ? lookup(at) : null;
    }

    private async Task<CatalogVersion> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, int version,
        CancellationToken ct)
    {
        if (_catalogs.TryGetValue(version, out var cached))
        {
            return cached;
        }

        await using var select = new NpgsqlCommand(
            "SELECT entries::text, weekly_party_pool, effective_from FROM challenge_catalogs WHERE version = $1", connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = version });
        await using var reader = await select.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new InvalidOperationException($"catalog version {version} disappeared");
        }

        var entries = JsonSerializer.Deserialize<List<ChallengeEntry>>(reader.GetString(0), RpgJson.Options) ?? [];
        var catalog = new CatalogVersion(version, reader.GetFieldValue<DateTimeOffset>(2), entries, reader.GetFieldValue<string[]>(1));
        return _catalogs.GetOrAdd(version, catalog);
    }

    /// <summary>Every reward rule's versions, by rule id.</summary>
    public static async Task<Dictionary<string, List<RewardRuleVersion>>> RewardRulesAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, CancellationToken ct)
    {
        var rules = new Dictionary<string, List<RewardRuleVersion>>(StringComparer.Ordinal);
        await using var select = new NpgsqlCommand(
            "SELECT rule_id, version, currency, amount, effective_from FROM challenge_reward_rules ORDER BY rule_id, version",
            connection, transaction);
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var rule = new RewardRuleVersion(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetFieldValue<DateTimeOffset>(4));
            if (!rules.TryGetValue(rule.RuleId, out var versions))
            {
                rules[rule.RuleId] = versions = [];
            }

            versions.Add(rule);
        }

        return rules;
    }

    /// <summary>The rule version in force at <paramref name="at"/>; null when the rule does not exist.</summary>
    public static RewardRuleVersion? RuleAt(Dictionary<string, List<RewardRuleVersion>> rules, string ruleId, DateTimeOffset at) =>
        rules.TryGetValue(ruleId, out var versions) && versions.Count > 0 ? InForce(versions, at, v => v.EffectiveFrom) : null;

    private static T InForce<T>(IReadOnlyList<T> oldestFirst, DateTimeOffset at, Func<T, DateTimeOffset> from)
    {
        for (var i = oldestFirst.Count - 1; i >= 0; i--)
        {
            if (from(oldestFirst[i]) <= at)
            {
                return oldestFirst[i];
            }
        }

        return oldestFirst[0];
    }

    /// <summary>A pinned week's ids, or null (the draw).</summary>
    public static async Task<IReadOnlyList<string>?> PinnedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string weekKey, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("SELECT entry_ids FROM challenge_weeks WHERE week_key = $1", connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = weekKey });
        return await select.ExecuteScalarAsync(ct) is string[] ids ? ids : null;
    }

    /// <summary>A pinned day's ids, or null (the draw; spec daily-challenges DC5).</summary>
    public static async Task<IReadOnlyList<string>?> PinnedDayAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string dayKey, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand("SELECT entry_ids FROM challenge_days WHERE day_key = $1", connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = dayKey });
        return await select.ExecuteScalarAsync(ct) is string[] ids ? ids : null;
    }

    /// <summary>The week (J8, J9) and the day (spec daily-challenges DC5) a fact or a read falls in, with their sets and the party.</summary>
    public async Task<WeekContext> WeekAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CatalogVersion catalog,
        DateTimeOffset at, CancellationToken ct)
    {
        var key = ChallengeWeeks.WeekKey(at);
        var pinned = await PinnedAsync(connection, transaction, key, ct);
        var set = ChallengeWeeks.WeekSet(catalog, key, pinned, options.Value.WeeklyCount);
        var party = ChallengeWeeks.DrawParty(key, catalog.WeeklyPartyPool, options.Value.WeeklyPartySize);
        var dayKey = ChallengeWeeks.DayKey(at);
        // No daily pool: no read of the pin table (a catalog from before the slice, or none drawn yet).
        var day = catalog.DailyPool.Any()
            ? ChallengeWeeks.DaySet(catalog, dayKey, await PinnedDayAsync(connection, transaction, dayKey, ct), options.Value.DailyCount)
            : [];
        return new WeekContext(key, set.ToHashSet(StringComparer.Ordinal), party.ToHashSet(StringComparer.Ordinal))
        {
            Ordered = set,
            PartyOrdered = party,
            DayKey = dayKey,
            DayOrdered = day,
        };
    }

    // ---- writes (the admin API and the seeds) ---------------------------------------------------------------------------

    /// <summary>Writes a new catalog version in force from <paramref name="now"/> (one writer at a time: the table lock).</summary>
    public static async Task<ChallengeCatalogResponse> InsertCatalogAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChallengeCatalogRequest request, string createdBy, DateTimeOffset now, CancellationToken ct)
    {
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE challenge_catalogs IN EXCLUSIVE MODE", connection, transaction))
        {
            await lockTable.ExecuteNonQueryAsync(ct);
        }

        // Sorted by id as String (ordinal), so the stored document never depends on the order the export wrote.
        var entries = request.Entries.OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO challenge_catalogs (version, entries, weekly_party_pool, effective_from, created_by)
            SELECT COALESCE(max(version), 0) + 1, $1, $2, $3, $4 FROM challenge_catalogs
            RETURNING version
            """, connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(entries, RpgJson.Options) });
        insert.Parameters.Add(new NpgsqlParameter { Value = request.WeeklyPartyPool.Order(StringComparer.Ordinal).ToArray() });
        insert.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
        insert.Parameters.Add(new NpgsqlParameter { Value = createdBy });
        var version = (int)(await insert.ExecuteScalarAsync(ct))!;
        return new ChallengeCatalogResponse(version, now, entries.Count, createdBy);
    }

    public static async Task<ChallengeRewardRuleResponse> InsertRuleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string ruleId, ChallengeRewardRuleRequest request, string createdBy, DateTimeOffset now, CancellationToken ct)
    {
        await using (var lockRule = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('chal-rule:' || $1, 0))",
                         connection, transaction))
        {
            lockRule.Parameters.Add(new NpgsqlParameter { Value = ruleId });
            await lockRule.ExecuteNonQueryAsync(ct);
        }

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO challenge_reward_rules (rule_id, version, currency, amount, effective_from, created_by)
            SELECT $1, COALESCE(max(version), 0) + 1, $2, $3, $4, $5 FROM challenge_reward_rules WHERE rule_id = $1
            RETURNING version
            """, connection, transaction);
        foreach (var value in new object[] { ruleId, request.Currency, request.Amount, now.ToUniversalTime(), createdBy })
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var version = (int)(await insert.ExecuteScalarAsync(ct))!;
        return new ChallengeRewardRuleResponse(ruleId, request.Currency, request.Amount, version, now, createdBy);
    }
}
