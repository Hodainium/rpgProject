using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using StackExchange.Redis;

namespace Rpg.Analytics;

/// <summary>
/// What a projection transaction touched that the boards care about (G17): the runs that became verified (their fewest-moves
/// and deepest-floor entries come from the fact's own fields) and the players whose clears or streak must be recomputed.
/// </summary>
public sealed class LeaderboardTouches
{
    public List<(Guid PlayerId, Guid RunId, RunVerified Fact)> Verified { get; } = [];

    /// <summary>Players with a newly processed RunStarted, RunEnded or RunVerified: their streak is recomputed.</summary>
    public HashSet<Guid> StreakPlayers { get; } = [];

    /// <summary>Players with a newly verified win: their clears count is recomputed.</summary>
    public HashSet<Guid> ClearsPlayers { get; } = [];

    public bool IsEmpty => Verified.Count == 0 && StreakPlayers.Count == 0 && ClearsPlayers.Count == 0;
}

/// <summary>One entry to write to a board: a sorted-set member and its score.</summary>
/// <param name="Mode">How the write compares with what the board holds (3.7): LT, GT or a plain overwrite.</param>
public sealed record BoardWrite(string Board, string Scope, string Member, double Score, SortedSetWhen Mode);

/// <summary>
/// Spec game-analytics G17, 3.7, F4: the leaderboards. Postgres decides (<c>verified_runs</c>, <c>player_streaks</c>); Redis
/// holds each board as a sorted set, written after a projection commit and rebuilt from Postgres on every refresh and on a
/// miss. Every write is idempotent: <c>ZADD LT</c> keeps the better entry (fewest-moves, deepest-floor, and clears with the
/// count read from Postgres), a plain <c>ZADD</c> for streak (it can go down when a late fact arrives).
/// <para><b>Scores and order.</b> Every board is stored so that a lower score is better and read ascending: the score is the
/// value (negated on higher-is-better boards) plus <c>t</c> = unix seconds / 10^10 (between 0 and 1 until the year 2286), so a
/// tie goes to the entry achieved in the earlier second. Entries of the same value in the same second share a score; Redis
/// orders those by member (<c>{player}:{run}</c> or <c>{player}</c>: by player id, then run id), and Postgres orders by the same
/// keys (value, whole second, player id, run id), so a board reads the same whether Redis is up or down. A double holds
/// about 15.9 digits, so values below 10^5 keep the second exactly.</para>
/// </summary>
public sealed class Leaderboards(AnalyticsRedis redis, NpgsqlDataSource dataSource, AnalyticsMigrations migrations,
    IOptions<AnalyticsOptions> options, AnalyticsMetrics metrics, ILogger<Leaderboards> logger)
{
    public static bool LowerIsBetter(string board) => board == LeaderboardBoards.FewestMoves;

    public static double Score(string board, long value, DateTimeOffset achievedAt)
    {
        var t = achievedAt.ToUnixTimeSeconds() / 1e10;
        return (LowerIsBetter(board) ? value : -value) + t;
    }

    public static long Value(string board, double score) =>
        LowerIsBetter(board) ? (long)Math.Floor(score) : -(long)Math.Floor(score);

    public string Key(string board, string scope) => $"{options.Value.RedisKeyPrefix}lb:{board}:{scope}";

    /// <summary>The shape of a scope: <c>all</c> or a character id, a content id, so letters, digits and <c>_ . -</c> only.</summary>
    public static bool IsScope(string? scope) =>
        scope is { Length: >= 1 and <= 64 } && scope.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>
    /// A scope the boards accept (3.6): <c>all</c>, or a character that was ever in a party (<c>known_characters</c>). Anything
    /// else is a 400, so a made-up scope never reaches a board query or a Redis key.
    /// </summary>
    public async Task<bool> IsKnownScopeAsync(string scope, CancellationToken ct)
    {
        if (scope == LeaderboardBoards.AllScope)
        {
            return true;
        }

        if (!IsScope(scope))
        {
            return false;
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand("SELECT 1 FROM known_characters WHERE character_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = scope });
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private static string RunMember(Guid playerId, Guid runId) => $"{playerId:D}:{runId:D}";

    private static bool PerRun(string board) => board is LeaderboardBoards.FewestMoves or LeaderboardBoards.DeepestFloor;

    // ---- on consume (G17: entries are written on RunVerified, streak on any run fact of the player) -----------------------

    /// <summary>
    /// Reads, inside the projection's transaction and after its writes, what the touched runs and players put on the boards.
    /// </summary>
    public async Task<IReadOnlyList<BoardWrite>> ReadWritesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        LeaderboardTouches touches, CancellationToken ct)
    {
        var writes = new List<BoardWrite>();
        foreach (var (playerId, runId, fact) in touches.Verified)
        {
            string[] scopes = [LeaderboardBoards.AllScope, .. fact.CharacterIds.Distinct(StringComparer.Ordinal)];
            foreach (var scope in scopes)
            {
                if (fact.Status == RunStatus.Won)
                {
                    writes.Add(new BoardWrite(LeaderboardBoards.FewestMoves, scope, RunMember(playerId, runId),
                        Score(LeaderboardBoards.FewestMoves, fact.PartyMoves, fact.VerifiedAt), SortedSetWhen.LessThan));
                }

                writes.Add(new BoardWrite(LeaderboardBoards.DeepestFloor, scope, RunMember(playerId, runId),
                    Score(LeaderboardBoards.DeepestFloor, fact.FloorReached, fact.VerifiedAt), SortedSetWhen.LessThan));
            }
        }

        if (touches.ClearsPlayers.Count > 0)
        {
            foreach (var entry in await EntriesAsync(connection, transaction, LeaderboardBoards.Clears, null,
                         [.. touches.ClearsPlayers], null, ct))
            {
                writes.Add(new BoardWrite(LeaderboardBoards.Clears, entry.Scope, entry.PlayerId.ToString("D"),
                    Score(LeaderboardBoards.Clears, entry.Value, entry.AchievedAt), SortedSetWhen.LessThan));
            }
        }

        if (touches.StreakPlayers.Count > 0)
        {
            foreach (var entry in await EntriesAsync(connection, transaction, LeaderboardBoards.Streak, null,
                         [.. touches.StreakPlayers], null, ct))
            {
                writes.Add(new BoardWrite(LeaderboardBoards.Streak, entry.Scope, entry.PlayerId.ToString("D"),
                    Score(LeaderboardBoards.Streak, entry.Value, entry.AchievedAt), SortedSetWhen.Always));
            }
        }

        return writes;
    }

    /// <summary>
    /// After a projection committed: reads what the touched runs and players put on the boards and writes it (review fix: read
    /// outside the projection's transaction, so a failing board query never fails, holds or parks a fact). Any failure is
    /// logged and left to the next refresh.
    /// </summary>
    public async Task WriteTouchesAsync(NpgsqlConnection connection, LeaderboardTouches touches, CancellationToken ct)
    {
        if (touches.IsEmpty)
        {
            return;
        }

        IReadOnlyList<BoardWrite> writes;
        try
        {
            writes = await ReadWritesAsync(connection, null, touches, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Reading the leaderboard values failed ({Message}); the next refresh restores them", ex.Message);
            return;
        }

        await WriteAsync(writes);
    }

    /// <summary>
    /// One write: into a board that exists only (review fix: a write after a flush would otherwise create a board holding only
    /// the batch's entries, served as complete until the next refresh). A missing board is left to the rebuild on read; the
    /// empty marker goes, since the board is no longer empty.
    /// </summary>
    private const string WriteScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then
          redis.call('DEL', KEYS[2])
          return 0
        end
        if ARGV[3] == '' then
          return redis.call('ZADD', KEYS[1], ARGV[1], ARGV[2])
        end
        return redis.call('ZADD', KEYS[1], ARGV[3], ARGV[1], ARGV[2])
        """;

    private static string ModeArgument(SortedSetWhen mode) => mode switch
    {
        SortedSetWhen.LessThan => "LT",
        SortedSetWhen.GreaterThan => "GT",
        _ => "",
    };

    /// <summary>
    /// Writes the entries after the projection committed. Best effort: Redis down or failing is counted (<c>op=write</c>) and
    /// the next refresh restores the board (F2, F4); it never fails the batch. A write lost to a rebuild running at the same
    /// time (read, then <c>RENAME</c>) is restored by the next refresh (accepted).
    /// </summary>
    public async Task WriteAsync(IReadOnlyList<BoardWrite> writes)
    {
        if (writes.Count == 0)
        {
            return;
        }

        if (redis.Database is not { } db)
        {
            metrics.RedisError("write");
            return;
        }

        try
        {
            await Task.WhenAll(writes.Select(w =>
            {
                var key = Key(w.Board, w.Scope);
                return db.ScriptEvaluateAsync(WriteScript, [key, EmptyKey(key)],
                    [w.Score, w.Member, ModeArgument(w.Mode)]);
            }));
        }
        catch (Exception ex) when (AnalyticsRedis.IsError(ex))
        {
            metrics.RedisError("write");
            logger.LogDebug("A leaderboard write failed ({Message}); the next refresh restores it", ex.Message);
        }
    }

    // ---- rebuild (every refresh, and a miss on read) -----------------------------------------------------------------------

    /// <summary>
    /// Rebuilds every board of every scope from Postgres: each into a temporary key, then <c>RENAME</c>d into place. Called by
    /// the refresher after the views (one replica, G20). A Redis failure is counted (<c>op=rebuild</c>) and logged, not thrown.
    /// </summary>
    public async Task RebuildAllAsync(CancellationToken ct)
    {
        if (redis.Database is not { } db)
        {
            metrics.RedisError("rebuild");
            return;
        }

        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        foreach (var board in LeaderboardBoards.All)
        {
            var entries = await EntriesAsync(connection, null, board, null, null, options.Value.LeaderboardSize, ct);
            foreach (var scope in entries.GroupBy(e => e.Scope, StringComparer.Ordinal))
            {
                if (!await ReplaceAsync(db, board, scope.Key, scope.ToList()))
                {
                    return;
                }
            }
        }
    }

    /// <summary>Writes a board into a temporary key and renames it into place (a reader never sees it half built).</summary>
    private async Task<bool> ReplaceAsync(IDatabase db, string board, string scope, IReadOnlyList<Entry> entries)
    {
        var key = Key(board, scope);
        var temporary = $"{key}:rebuild:{Guid.NewGuid():N}";
        try
        {
            if (entries.Count == 0)
            {
                // An empty board has no sorted set; a marker until the next refresh keeps reads of it off Postgres.
                await db.KeyDeleteAsync(key);
                await db.StringSetAsync(EmptyKey(key), 1, options.Value.RefreshInterval);
                return true;
            }

            var transaction = db.CreateTransaction();
            _ = transaction.SortedSetAddAsync(temporary,
                entries.Select(e => new SortedSetEntry(Member(board, e), Score(board, e.Value, e.AchievedAt))).ToArray());
            _ = transaction.KeyExpireAsync(temporary, options.Value.LeaderboardTtl);   // RENAME carries it over
            _ = transaction.KeyRenameAsync(temporary, key);
            _ = transaction.KeyDeleteAsync(EmptyKey(key));
            await transaction.ExecuteAsync();
            return true;
        }
        catch (Exception ex) when (AnalyticsRedis.IsError(ex))
        {
            metrics.RedisError("rebuild");
            logger.LogWarning("Rebuilding the leaderboard {Board}/{Scope} failed ({Message})", board, scope, ex.Message);
            return false;
        }
    }

    private static string EmptyKey(string key) => key + ":empty";

    private static string Member(string board, Entry entry) =>
        PerRun(board) ? RunMember(entry.PlayerId, entry.RunId) : entry.PlayerId.ToString("D");

    // ---- read (3.6) -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The board's best <paramref name="limit"/> entries (at most <c>Analytics:LeaderboardSize</c>, what a board holds: the
    /// endpoint answers 400 above it). The ranking is Redis's (rebuilt from Postgres first on a miss); each entry's run and time are read from Postgres for the
    /// page's members. Redis unavailable: served from Postgres alone, counted <c>op=read</c>.
    /// </summary>
    public async Task<LeaderboardResponse> ReadAsync(string board, string scope, int limit, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var ranked = await RankedFromRedisAsync(connection, board, scope, limit, ct);
        if (ranked is null)
        {
            var fromPostgres = await EntriesAsync(connection, null, board, scope, null, limit, ct);
            return new LeaderboardResponse(board, scope, await WithNamesAsync(connection,
                fromPostgres.Select((e, i) => new LeaderboardEntry(i + 1, e.PlayerId, e.RunId, e.Value, e.AchievedAt)).ToList(), ct));
        }

        // Details for the page's members, from Postgres. A member Postgres no longer knows (a rebuilt analytics database
        // under an old board) is left out until the next refresh replaces the board.
        var entries = new List<LeaderboardEntry>(ranked.Count);
        if (PerRun(board))
        {
            var runs = ranked.Select(r => r.RunId!.Value).ToArray();
            var verifiedAt = new Dictionary<Guid, DateTimeOffset>();
            await using (var command = new NpgsqlCommand(
                             "SELECT run_id, verified_at FROM verified_runs WHERE run_id = ANY($1)", connection))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = runs });
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    verifiedAt[reader.GetGuid(0)] = reader.GetFieldValue<DateTimeOffset>(1);
                }
            }

            foreach (var (playerId, runId, value) in ranked)
            {
                if (verifiedAt.TryGetValue(runId!.Value, out var at))
                {
                    entries.Add(new LeaderboardEntry(entries.Count + 1, playerId, runId.Value, value, at));
                }
            }
        }
        else
        {
            var details = (await EntriesAsync(connection, null, board, scope, ranked.Select(r => r.PlayerId).ToArray(), null, ct))
                .ToDictionary(e => e.PlayerId);
            foreach (var (playerId, _, value) in ranked)
            {
                if (details.TryGetValue(playerId, out var entry))
                {
                    entries.Add(new LeaderboardEntry(entries.Count + 1, playerId, entry.RunId, value, entry.AchievedAt));
                }
            }
        }

        return new LeaderboardResponse(board, scope, await WithNamesAsync(connection, entries, ct));
    }

    /// <summary>Spec live-dashboard L10, L17: each entry's player name from <c>players</c> (null while unknown).</summary>
    private static async Task<List<LeaderboardEntry>> WithNamesAsync(NpgsqlConnection connection, List<LeaderboardEntry> entries,
        CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return entries;
        }

        var names = new Dictionary<Guid, string>();
        await using (var command = new NpgsqlCommand("SELECT player_id, display_name FROM players WHERE player_id = ANY($1)", connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = entries.Select(e => e.PlayerId).Distinct().ToArray() });
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                names[reader.GetGuid(0)] = reader.GetString(1);
            }
        }

        return entries.Select(e => e with { DisplayName = names.GetValueOrDefault(e.PlayerId) }).ToList();
    }

    /// <summary>The page's members in Redis order; null when Redis is unavailable.</summary>
    private async Task<List<(Guid PlayerId, Guid? RunId, long Value)>?> RankedFromRedisAsync(NpgsqlConnection connection,
        string board, string scope, int limit, CancellationToken ct)
    {
        if (redis.Database is not { } db)
        {
            metrics.RedisError("read");
            return null;
        }

        try
        {
            var key = Key(board, scope);
            if (!await db.KeyExistsAsync(key))
            {
                if (await db.KeyExistsAsync(EmptyKey(key)))
                {
                    return [];   // known empty since the last rebuild
                }

                // A miss (F4): rebuild this board from Postgres, then serve from it.
                var entries = await EntriesAsync(connection, null, board, scope, null, options.Value.LeaderboardSize, ct);
                if (!await ReplaceAsync(db, board, scope, entries))
                {
                    return null;
                }
            }

            var page = await db.SortedSetRangeByRankWithScoresAsync(key, 0, limit - 1);   // ascending: lower is better
            var ranked = new List<(Guid, Guid?, long)>(page.Length);
            foreach (var item in page)
            {
                var member = item.Element.ToString();
                var parts = member.Split(':');
                if (PerRun(board) && parts.Length == 2 && Guid.TryParse(parts[0], out var player) && Guid.TryParse(parts[1], out var run))
                {
                    ranked.Add((player, run, Value(board, item.Score)));
                }
                else if (!PerRun(board) && Guid.TryParse(member, out var only))
                {
                    ranked.Add((only, null, Value(board, item.Score)));
                }
            }

            return ranked;
        }
        catch (Exception ex) when (AnalyticsRedis.IsError(ex))
        {
            metrics.RedisError("read");
            logger.LogDebug("Reading the leaderboard {Board}/{Scope} from Redis failed ({Message})", board, scope, ex.Message);
            return null;
        }
    }

    // ---- Postgres: the source of every board -----------------------------------------------------------------------------

    /// <summary>One board entry as Postgres decides it.</summary>
    public sealed record Entry(string Scope, Guid PlayerId, Guid RunId, long Value, DateTimeOffset AchievedAt);

    /// <summary>
    /// The board's entries, best first within each scope: of one scope or all (<paramref name="scope"/> null), of some players
    /// or all, the top <paramref name="top"/> per scope or all.
    /// </summary>
    public static async Task<IReadOnlyList<Entry>> EntriesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string board, string? scope, Guid[]? players, int? top, CancellationToken ct)
    {
        var (candidates, order) = board switch
        {
            LeaderboardBoards.FewestMoves => (
                "SELECT scope, player_id, run_id, party_moves AS value, verified_at AS achieved_at FROM scoped WHERE status = 'Won'",
                "value, second, player_id, run_id"),
            LeaderboardBoards.DeepestFloor => (
                "SELECT scope, player_id, run_id, floor_reached::bigint AS value, verified_at AS achieved_at FROM scoped",
                "value DESC, second, player_id, run_id"),
            LeaderboardBoards.Clears => (
                """
                SELECT scope, player_id, (array_agg(run_id ORDER BY verified_at DESC, run_id DESC))[1] AS run_id,
                       count(*) AS value, max(verified_at) AS achieved_at
                FROM scoped WHERE status = 'Won' GROUP BY scope, player_id
                """,
                "value DESC, second, player_id"),
            LeaderboardBoards.Streak => (
                """
                SELECT scope, player_id, last_run_id AS run_id, best_streak AS value, achieved_at FROM player_streaks
                """,
                "value DESC, second, player_id"),
            _ => throw new ArgumentOutOfRangeException(nameof(board), board, "not a board"),
        };

        await using var command = new NpgsqlCommand(
            $"""
             WITH scoped AS (
               SELECT 'all'::text AS scope, v.player_id, v.run_id, v.status, v.floor_reached, v.party_moves, v.verified_at
               FROM verified_runs v
               UNION ALL
               SELECT c.character_id, v.player_id, v.run_id, v.status, v.floor_reached, v.party_moves, v.verified_at
               FROM verified_runs v CROSS JOIN LATERAL (SELECT DISTINCT x AS character_id FROM unnest(v.character_ids) AS x) c
             ), candidates AS (
               {candidates}
             ), ranked AS (
               -- The order of the Redis scores (see the class): value, then the whole second it was achieved in, then the
               -- member (player id, run id).
               SELECT c.*, row_number() OVER (PARTITION BY c.scope ORDER BY {order}) AS n
               FROM (SELECT c0.*, floor(extract(epoch FROM c0.achieved_at)) AS second FROM candidates c0) c
               WHERE ($1::text IS NULL OR c.scope = $1) AND ($2::uuid[] IS NULL OR c.player_id = ANY($2))
             )
             SELECT scope, player_id, run_id, value, achieved_at FROM ranked
             WHERE $3::int IS NULL OR n <= $3
             ORDER BY scope, n
             """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text, Value = (object?)scope ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid, Value = (object?)players ?? DBNull.Value,
        });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer, Value = (object?)top ?? DBNull.Value });
        var entries = new List<Entry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            entries.Add(new Entry(reader.GetString(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3),
                reader.GetFieldValue<DateTimeOffset>(4)));
        }

        return entries;
    }
}
