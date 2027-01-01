namespace Rpg.Contracts.Internal;

// Spec economy-split 3.3: the calls between Runs and Economy (service to service, never the game client's).

/// <summary>
/// <c>POST /internal/v1/accounts/{playerId}/run-start</c> (Economy; role <c>economy-internal</c>; spec economy-split E7). Under
/// the account lock: the session fence (409 1412, extension <c>currentSession</c>), the ownership check (400 1409), the card pool
/// snapshot. Nothing about the run is stored (spec remove-run-lock RL3, RL4): Runs writes the run with the pool it is answered.
/// </summary>
/// <param name="DisplayName">The player's name from the token, kept on Economy's account row (spec economy-split E13).</param>
public sealed record RunStartCheckRequest(Guid RunId, long Session, IReadOnlyList<string> CharacterIds, string? DisplayName = null);

/// <summary>
/// The 200 body of the run-start call: the pool the run is started with (spec card-collection 2.5). Both lists are null when
/// Economy has no card catalog yet (nothing to enforce: the run starts without a pool, as before the catalog existed).
/// </summary>
public sealed record RunStartCheckResponse(Guid RunId, IReadOnlyList<string>? UnlockedCharacterIds, IReadOnlyList<string>? CardPool);

/// <summary><c>POST /internal/v1/accounts/{playerId}/fence</c> (Economy; role <c>economy-internal</c>; spec economy-split E10). 204 │ 409 1412.</summary>
public sealed record SessionFenceRequest(long Session);
