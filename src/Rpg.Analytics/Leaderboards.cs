using Npgsql;
using Rpg.Contracts.Analytics;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics G17, read-optimization RS15: the staff leaderboards, read from the materialized view
/// <c>agg_leaderboards</c> (migration 0009: the ranking, its ties and its size). The refresher rebuilds it with the other views, so a
/// new result shows at the next refresh.
/// </summary>
public sealed class Leaderboards(NpgsqlDataSource dataSource, AnalyticsMigrations migrations)
{
    /// <summary>The entries the view keeps per board and scope; a <c>limit</c> above it is a 400.</summary>
    public const int Size = 100;

    /// <summary>The shape of a scope: <c>all</c> or a character id, a content id, so letters, digits and <c>_ . -</c> only.</summary>
    public static bool IsScope(string? scope) =>
        scope is { Length: >= 1 and <= 64 } && scope.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>
    /// A scope the boards accept (3.6): <c>all</c>, or a character that was ever in a party (<c>known_characters</c>). Anything
    /// else is a 400, so a made-up scope never reaches a board query.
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

    /// <summary>The board's best <paramref name="limit"/> entries (at most <see cref="Size"/>), with each player's name (spec
    /// live-dashboard L10, L17; null while unknown).</summary>
    public async Task<LeaderboardResponse> ReadAsync(string board, string scope, int limit, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = dataSource.CreateCommand(
            """
            SELECT l.rank, l.player_id, l.run_id, l.value, l.achieved_at, p.display_name
            FROM agg_leaderboards l LEFT JOIN players p ON p.player_id = l.player_id
            WHERE l.board = $1 AND l.scope = $2 AND l.rank <= $3
            ORDER BY l.rank
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = board });
        command.Parameters.Add(new NpgsqlParameter { Value = scope });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        var entries = new List<LeaderboardEntry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            entries.Add(new LeaderboardEntry(reader.GetInt32(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3),
                reader.GetFieldValue<DateTimeOffset>(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return new LeaderboardResponse(board, scope, entries);
    }
}
