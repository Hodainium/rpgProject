using Npgsql;

namespace Rpg.Economy.Cards;

/// <summary>A run that holds the account's cards (spec card-collection 2.3): its id, status and the time its cards were fixed.</summary>
public sealed record HeldRun(Guid RunId, string Status, DateTimeOffset LockedAt);

/// <summary>
/// Where the account row and the run that holds the account's cards are read (spec economy-split E8, E13). Two homes while
/// Economy moves out (PR 4a / 4b): <see cref="RunsDatabase"/>, the monolith's <c>players</c> and <c>runs</c> tables (the API until
/// the cutover), and Economy's own <c>accounts</c> and <c>run_locks</c> (<c>Rpg.EconomyApi</c>). Every method runs inside the
/// caller's transaction, after the account lock.
/// </summary>
public abstract class AccountSchema
{
    /// <summary>The monolith's tables: <c>players</c> and the <c>runs</c> table itself.</summary>
    public static AccountSchema RunsDatabase { get; } = new RunsDatabaseSchema();

    /// <summary>The account table: <c>(player_id PK, display_name, account_session, created_at)</c>.</summary>
    public abstract string AccountsTable { get; }

    /// <summary>
    /// The outbox table the account actions write their facts to (spec economy-split E15), or null for none: the monolith's tables
    /// (<see cref="RunsDatabase"/>, the copy's tests) have no economy outbox.
    /// </summary>
    public virtual string? FactsOutbox => null;

    /// <summary>
    /// The run that holds the account's cards now, or null. A read only: it runs under the account lock, so it never calls
    /// another service (spec economy-split E8: Economy's orphan check runs before the account lock, outside this transaction).
    /// </summary>
    public abstract Task<HeldRun?> HeldRunAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid playerId,
        CancellationToken ct);

    private sealed class RunsDatabaseSchema : AccountSchema
    {
        public override string AccountsTable => "players";

        public override async Task<HeldRun?> HeldRunAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid playerId,
            CancellationToken ct)
        {
            await using var command = new NpgsqlCommand(
                "SELECT run_id, status, started_at FROM runs WHERE player_id = $1 AND status IN ('Active', 'Verifying') LIMIT 1",
                connection, transaction);
            command.Parameters.Add(new NpgsqlParameter { Value = playerId });
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct)
                ? new HeldRun(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2))
                : null;
        }
    }
}
