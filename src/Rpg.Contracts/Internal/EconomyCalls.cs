using Rpg.Contracts.Runs;

namespace Rpg.Contracts.Internal;

// Spec economy-split 3.3: the calls between Runs and Economy (service to service, never the game client's).

/// <summary>
/// <c>POST /internal/v1/accounts/{playerId}/run-start</c> (Economy; role <c>economy-internal</c>; spec economy-split E7). Under
/// the account lock: the session fence (409 1412, extension <c>currentSession</c>), the ownership check (400 1409), the card pool
/// snapshot and the run lock. Idempotent by <paramref name="RunId"/>: a retry with the same run id returns the same pool.
/// </summary>
/// <param name="DisplayName">The player's name from the token, kept on Economy's account row (spec economy-split E13).</param>
public sealed record RunStartCheckRequest(Guid RunId, long Session, IReadOnlyList<string> CharacterIds, string? DisplayName = null);

/// <summary>
/// The 200 body of the run-start call: the pool the run is started with (spec card-collection 2.5). Both lists are null when
/// Economy has no card catalog yet (nothing to enforce: the run starts without a pool, as before the catalog existed).
/// </summary>
public sealed record RunStartCheckResponse(Guid RunId, IReadOnlyList<string>? UnlockedCharacterIds, IReadOnlyList<string>? CardPool,
    DateTimeOffset LockedAt);

/// <summary><c>POST /internal/v1/accounts/{playerId}/fence</c> (Economy; role <c>economy-internal</c>; spec economy-split E10). 204 │ 409 1412.</summary>
public sealed record SessionFenceRequest(long Session);

/// <summary><c>GET /internal/v1/runs/{runId}</c> (Runs; role <c>runs-internal</c>; spec economy-split E8's orphan check). 404 when the run does not exist.</summary>
public sealed record RunStatusResponse(Guid RunId, Guid PlayerId, RunStatus Status, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);
