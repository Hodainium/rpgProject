namespace Rpg.Economy.Cards;

/// <summary>
/// Where the account row is (spec economy-split E13). Two homes while
/// Economy moves out (PR 4a / 4b): <see cref="RunsDatabase"/>, the monolith's <c>players</c> table (the API until
/// the cutover), and Economy's own <c>accounts</c> (<c>Rpg.EconomyApi</c>).
/// </summary>
public abstract class AccountSchema
{
    /// <summary>The monolith's <c>players</c> table.</summary>
    public static AccountSchema RunsDatabase { get; } = new RunsDatabaseSchema();

    /// <summary>The account table: <c>(player_id PK, display_name, account_session, created_at)</c>.</summary>
    public abstract string AccountsTable { get; }

    /// <summary>
    /// The outbox table the account actions write their facts to (spec economy-split E15), or null for none: the monolith's tables
    /// (<see cref="RunsDatabase"/>, the copy's tests) have no economy outbox.
    /// </summary>
    public virtual string? FactsOutbox => null;

    private sealed class RunsDatabaseSchema : AccountSchema
    {
        public override string AccountsTable => "players";
    }
}
