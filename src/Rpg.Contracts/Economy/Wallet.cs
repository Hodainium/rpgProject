namespace Rpg.Contracts.Economy;

/// <summary>
/// GET /api/v1/wallet (spec settlement-outbox 2.4): the player's gems. AccountVersion: the account version (spec account-session
/// 2.4; it was Version). The ledger rows are <see cref="WalletLedgerResponse"/> (spec read-optimization RS16).
/// </summary>
public sealed record WalletResponse(long Gems, long AccountVersion);

/// <summary>GET /api/v1/wallet/ledger (spec read-optimization RS16): the player's newest ledger rows, newest first. For the dev console.</summary>
public sealed record WalletLedgerResponse(IReadOnlyList<LedgerEntryDto> Recent);

public sealed record LedgerEntryDto(string Currency, int Delta, string Reason, string? RefBattleId, DateTimeOffset At,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? RuleVersion = null,  // null on rows written before slice 4c (spec economy-rewards 3.1)
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ChallengeId = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? CycleKey = null,  // spec economy-challenges 3.1; null on older rows
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Status = null);  // "voided" (spec run-verify 2.5; "pending" only in rows from before spec economy-split E3, which voided them); null = released (the wallet counts released rows only)

/// <summary>
/// <c>POST /api/v1/admin/gems/grant</c> (Economy, <b>Development only</b>, role <c>economy-admin</c>; spec economy-split PR 4b,
/// roadmap "two e2e scenarios need the bot to win"): credits gems to a player, idempotent by <paramref name="RequestKey"/>, so a
/// demo or an e2e scenario can buy packs without first winning a boss fight. Never mapped outside Development (404).
/// </summary>
/// <param name="Gems">1 to 100000.</param>
/// <param name="PlayerId">The player credited; null = the caller.</param>
public sealed record AdminGemGrantRequest(Guid RequestKey, int Gems, Guid? PlayerId = null);

/// <summary>The grant's answer: the player's balance after it, and whether this was a replay of an earlier grant (nothing added).</summary>
public sealed record AdminGemGrantResponse(Guid PlayerId, long Gems, bool Replayed);
