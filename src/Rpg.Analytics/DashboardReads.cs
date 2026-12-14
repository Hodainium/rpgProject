using System.Diagnostics;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Cards;

namespace Rpg.Analytics;

/// <summary>
/// Spec live-dashboard L7, F10: the four live counts and the newest action's receipt time, from the projection tables (facts as
/// received, not the 60 s views). One snapshot per process at most every <see cref="AnalyticsOptions.NowSnapshotTtl"/>, shared by
/// every caller: callers that arrive while one is being built wait for it rather than starting their own. A failed build is
/// not kept: the next caller tries again. Every count reads a bounded recent window through an index (3.3).
/// </summary>
public sealed class NowSnapshots(NpgsqlDataSource data, AnalyticsMigrations migrations, AnalyticsMetrics metrics,
    IOptions<AnalyticsOptions> options, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private Task<NowResponse>? _current;
    private int _builds;

    /// <summary>Tests: how many snapshots this process has built.</summary>
    internal int Builds => Volatile.Read(ref _builds);

    public Task<NowResponse> GetAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_current is not { } current || current.IsFaulted || current.IsCanceled
                || (current.IsCompletedSuccessfully && clock.GetUtcNow() - current.Result.AsOf >= options.Value.NowSnapshotTtl))
            {
                // Not the caller's token: one caller leaving must not fail the snapshot the others wait for.
                current = _current = BuildAsync(CancellationToken.None);
            }

            return current.WaitAsync(ct);
        }
    }

    private async Task<NowResponse> BuildAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _builds);
        var started = Stopwatch.GetTimestamp();
        await migrations.EnsureMigratedAsync(ct);
        var now = clock.GetUtcNow();
        var settings = options.Value;
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(Sql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = (now - settings.ActiveWindow).UtcDateTime });
        command.Parameters.Add(new NpgsqlParameter { Value = (now - settings.RunInProgressWindow).UtcDateTime });
        command.Parameters.Add(new NpgsqlParameter { Value = (now - settings.RollbackWindow).UtcDateTime });
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var snapshot = new NowResponse(now, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5));
        metrics.NowBuilt(Stopwatch.GetElapsedTime(started));
        return snapshot;
    }

    /// <summary>
    /// One statement, so one snapshot of the tables for all five numbers. <c>$1</c>: the start of the active window, <c>$2</c> of
    /// the in-progress window, <c>$3</c> of the rollback window.
    /// </summary>
    internal const string Sql =
        """
        SELECT
          (SELECT count(DISTINCT p.player_id) FROM (
             SELECT player_id FROM actions WHERE received_at > $1
             UNION ALL
             SELECT player_id FROM runs WHERE started_at > $1) p),
          (SELECT count(*) FROM runs r WHERE r.status = 'Active' AND r.run_id IN (
             SELECT run_id FROM runs WHERE status = 'Active' AND started_at > $2
             UNION
             SELECT run_id FROM actions WHERE received_at > $2)),
          (SELECT count(*) FROM actions a JOIN battles b USING (run_id, epoch, seq) WHERE a.received_at > $1),
          (SELECT count(*) FROM rollbacks WHERE rolled_back_at > $3),
          (SELECT count(*) FROM rollbacks WHERE rolled_back_at > $3 AND terminal),
          (SELECT max(received_at) FROM actions)
        """;
}

/// <summary>
/// Spec live-dashboard L9: the newest facts of the projection tables, newest first by when each happened, across kinds. No cursor
/// (facts arrive out of order, G6): each read is "the newest N", and every item's id is derived from its source row's key, so the
/// reader merges repeated polls by id. One run has one RunEnded item, with the status that ranks highest (G19: a Lost run later
/// Rejected shows Rejected, under the same id).
/// </summary>
public sealed class LiveFeed(NpgsqlDataSource data, AnalyticsMigrations migrations, AnalyticsMetrics metrics, TimeProvider clock)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    /// <summary>
    /// The columns every branch fills, in this order: kind, at, player, the source key (k, epoch, seq), then the details. Their
    /// names are given by <see cref="Sql"/> (a filtered feed may start with any branch).
    /// <c>$1</c> is the limit, <c>$2</c> the rarities lowest to highest.
    /// </summary>
    private static readonly Dictionary<FeedKind, string> Branches = new()
    {
        [FeedKind.RunStarted] =
            """
            SELECT 'RunStarted'::text AS kind, r.started_at AS at, r.player_id, r.run_id AS k, NULL::int AS epoch, NULL::int AS seq,
                   r.run_structure_id, r.character_ids, NULL::text AS status, NULL::int AS floor, NULL::text AS encounter_id,
                   NULL::text AS outcome, NULL::bool AS verified, NULL::text AS reason, NULL::bool AS terminal, NULL::text AS pack_id,
                   NULL::text AS rarity, NULL::text AS challenge_id, NULL::int AS tier, NULL::bool AS daily
            FROM runs r WHERE r.started_at IS NOT NULL ORDER BY r.started_at DESC LIMIT $1
            """,
        [FeedKind.RunEnded] =
            """
            SELECT 'RunEnded', r.ended_at, r.player_id, r.run_id, NULL, NULL,
                   NULL, NULL, r.status, r.floor_reached, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM runs r WHERE r.ended_at IS NOT NULL AND r.status <> 'Active' ORDER BY r.ended_at DESC LIMIT $1
            """,
        // Verified: inside the run's verified prefix and not cut by a later rollback (the action_facts rule, 0002).
        [FeedKind.Battle] =
            """
            SELECT 'Battle', a.received_at, a.player_id, a.run_id, a.epoch, a.seq,
                   NULL, NULL, NULL, b.floor, b.encounter_id, b.claimed_outcome,
                   a.seq <= r.verified_seq AND NOT EXISTS (
                     SELECT 1 FROM rollbacks x WHERE x.run_id = a.run_id AND x.epoch > a.epoch AND a.seq > x.rollback_to_seq),
                   NULL, NULL, NULL, NULL, NULL, NULL, NULL
            FROM actions a JOIN battles b USING (run_id, epoch, seq) JOIN runs r USING (run_id)
            ORDER BY a.received_at DESC LIMIT $1
            """,
        [FeedKind.Rollback] =
            """
            SELECT 'Rollback', x.rolled_back_at, r.player_id, x.run_id, x.epoch, NULL,
                   NULL, NULL, NULL, NULL, NULL, NULL, NULL, x.reason, x.terminal, NULL, NULL, NULL, NULL, NULL
            FROM rollbacks x JOIN runs r USING (run_id) ORDER BY x.rolled_back_at DESC LIMIT $1
            """,
        // The best card of the opening by CardRarities.Order; an unknown rarity ranks below every known one.
        [FeedKind.PackOpened] =
            """
            SELECT 'PackOpened', o.occurred_at, o.player_id, o.opening_id, NULL, NULL,
                   NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, o.pack_id,
                   (SELECT c.rarity FROM pack_cards c WHERE c.opening_id = o.opening_id
                    ORDER BY array_position($2::text[], lower(c.rarity)) DESC NULLS LAST, c.ordinal LIMIT 1),
                   NULL, NULL, NULL
            FROM pack_openings o ORDER BY o.occurred_at DESC LIMIT $1
            """,
        // Daily: a UTC day cycle key, as the Inbox reads it (spec daily-challenges 3.5).
        [FeedKind.ChallengeTier] =
            """
            SELECT 'ChallengeTier', c.completed_at, c.player_id, c.event_id, NULL, NULL,
                   NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, c.challenge_id, c.tier,
                   c.cycle_key ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
            FROM challenge_completions c ORDER BY c.completed_at DESC LIMIT $1
            """,
    };

    /// <summary>
    /// The <c>kinds</c> parameter: null or empty for every kind, else names of <see cref="FeedKind"/> separated by commas (exact
    /// case). Null when a name is not a kind.
    /// </summary>
    public static IReadOnlySet<FeedKind>? ParseKinds(string? kinds)
    {
        if (string.IsNullOrWhiteSpace(kinds))
        {
            return Enum.GetValues<FeedKind>().ToHashSet();
        }

        var set = new HashSet<FeedKind>();
        foreach (var name in kinds.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Enum.GetNames<FeedKind>().Contains(name, StringComparer.Ordinal))
            {
                return null;
            }

            set.Add(Enum.Parse<FeedKind>(name));
        }

        return set.Count > 0 ? set : null;
    }

    public async Task<FeedResponse> ReadAsync(int limit, IReadOnlySet<FeedKind> kinds, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        await migrations.EnsureMigratedAsync(ct);
        var asOf = clock.GetUtcNow();
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand(Sql(kinds), connection);
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        command.Parameters.Add(new NpgsqlParameter { Value = CardRarities.Order });
        var items = new List<FeedItem>(limit);
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                items.Add(Item(reader));
            }
        }

        metrics.FeedRead(Stopwatch.GetElapsedTime(started));
        return new FeedResponse(asOf, items);
    }

    /// <summary>
    /// A branch of no rows that fixes every column's type: Postgres resolves a UNION's types pair by pair, left to right, so two
    /// untyped NULLs in a row would become text and fail against a later int or bool (review). Always first.
    /// </summary>
    private const string Types =
        """
        SELECT NULL::text, NULL::timestamptz, NULL::uuid, NULL::uuid, NULL::int, NULL::int, NULL::text, NULL::text[], NULL::text,
               NULL::int, NULL::text, NULL::text, NULL::bool, NULL::text, NULL::bool, NULL::text, NULL::text, NULL::text, NULL::int,
               NULL::bool
        WHERE false
        """;

    /// <summary>The feed's statement for <paramref name="kinds"/>: <c>$1</c> the limit, <c>$2</c> the rarities lowest to highest.</summary>
    internal static string Sql(IReadOnlySet<FeedKind> kinds) =>
        $"""
         SELECT f.*, p.display_name
         FROM ({string.Join("\nUNION ALL\n",
             Enum.GetValues<FeedKind>().Where(kinds.Contains).Select(k => $"({Branches[k]})").Prepend($"({Types})"))})
           AS f (kind, at, player_id, k, epoch, seq, run_structure_id, character_ids, status, floor, encounter_id, outcome, verified,
                 reason, terminal, pack_id, rarity, challenge_id, tier, daily)
         LEFT JOIN players p USING (player_id)
         ORDER BY f.at DESC, f.kind, f.k, f.epoch, f.seq
         LIMIT $1
         """;

    /// <summary>
    /// The stable id of a feed item: its kind and its source row's key (a run; a battle's run, epoch and seq; a rollback's run and
    /// epoch; an opening; a completion's event id).
    /// </summary>
    public static Guid ItemId(FeedKind kind, Guid key, int? epoch = null, int? seq = null) =>
        DeterministicIds.Of(string.Join(':', new[] { "feed", kind.ToString(), key.ToString("D"), epoch?.ToString(), seq?.ToString() }
            .Where(part => part is not null)));

    private static FeedItem Item(NpgsqlDataReader r)
    {
        // Columns: 0 kind, 1 at, 2 player, 3 k, 4 epoch, 5 seq, 6 run structure, 7 characters, 8 status, 9 floor, 10 encounter,
        // 11 outcome, 12 verified, 13 reason, 14 terminal, 15 pack, 16 rarity, 17 challenge, 18 tier, 19 daily, 20 display name.
        var kind = Enum.Parse<FeedKind>(r.GetString(0));
        T? Get<T>(int i) where T : class => r.IsDBNull(i) ? null : r.GetFieldValue<T>(i);
        T? Value<T>(int i) where T : struct => r.IsDBNull(i) ? null : r.GetFieldValue<T>(i);
        return new FeedItem(ItemId(kind, r.GetGuid(3), Value<int>(4), Value<int>(5)), kind, r.GetFieldValue<DateTimeOffset>(1),
            r.GetGuid(2), Get<string>(20),
            RunStructureId: Get<string>(6), CharacterIds: Get<string[]>(7), Status: Get<string>(8), Floor: Value<int>(9),
            EncounterId: Get<string>(10), Outcome: Get<string>(11), Verified: Value<bool>(12),
            Reason: Get<string>(13), Terminal: Value<bool>(14),
            PackId: Get<string>(15), Rarity: Get<string>(16),
            ChallengeId: Get<string>(17), Tier: Value<int>(18), Daily: Value<bool>(19));
    }
}
