namespace Rpg.Contracts.Api.V1;

/// <summary>
/// Error codes carried as <c>errorCode</c> in ProblemDetails (HTTP 4xx), spec server-authority 3.1.
/// 2002 stays the replay verdict only and is never one of these.
/// </summary>
public static class ApiErrors
{
    public const int RulesetMismatch = 1001;          // 409: the client's ruleset_version isn't accepted
    public const int RunNotActive = 1101;             // 409
    public const int SequenceGap = 1102;              // 409, extension `expectedSeq`
    public const int SequenceConflict = 1103;         // 409: same seq, different body
    public const int FloorNotReachable = 1105;        // 409: not the current floor or the next one
    public const int UploadIncomplete = 1106;         // 409, extension `lastSeq`: stairs or end before the log is in
    public const int PreviousFloorUnverified = 1107;  // 409 + Retry-After: the floor just played is not verified yet (spec run-verify 2.6)
    public const int RunRolledBack = 1108;            // 409, extensions `epoch`, `rollbackSeq`, `reason`: the verifier rolled the run back (spec run-verify 2.4)
    public const int RunAlreadyFinal = 1109;          // 409, extension `finalFact`: an operator reject of a run that has its final fact already (spec economy-split E19)
    public const int RewardRuleInvalid = 1301;        // 400: unknown kind or currency, amount out of range, bad id
    public const int AdminRequired = 1302;            // 403: the economy-admin role is missing
    public const int RunsInternalRequired = 1305;     // 403: a Runs /internal/** endpoint without its service role, runs-internal or runs-status (spec economy-split E11)
    public const int EconomyInternalRequired = 1306;  // 403: an Economy /internal/** endpoint without the economy-internal role (spec economy-split E11)
    public const int ServiceAccountNotAPlayer = 1304; // 403: a service account's token (runs-internal) outside /internal/** (spec economy-split E11)
    public const int RewardTargetUnknown = 1303;      // 404: a cycle reset for a challenge with no rule, or a player that does not exist
    // Spec card-collection 3.1: card economy (plain request errors, not verdicts).
    public const int CardRuleInvalid = 1401;          // 400: bad odds sum, unknown rarity or set, craft cost not above dust value, amount out of range
    public const int InsufficientCurrency = 1402;     // 409: not enough gems (pack) or dust (craft)
    public const int CardLockedByRun = 1403;          // 409, extensions `runId`, `runStatus`: dust refused by the run lock
    public const int CardNotCollectible = 1404;       // 400: unknown card, or a core card (cannot be dusted or crafted)
    public const int CardAlreadyOwned = 1405;         // 409: craft of a card already held
    public const int CardNotOwned = 1406;             // 409: dust of a card not held
    public const int RequestKeyReused = 1407;         // 409: the key was used for a different action or body
    public const int PackUnavailable = 1408;          // 404: buy of an unknown or retired pack type; open of a type that cannot be opened right now or is being refunded (the pack stays owned)
    public const int CharacterLocked = 1409;          // 400: run start with a character the account does not own
    public const int RunVerifying = 1410;             // 409: abandon refused, a won run is waiting for its verdict
    public const int NoPackOwned = 1411;              // 409: an open with no unopened pack of that type (spec pack-shop 3.1)
    // Spec account-session 3.1: the fence on every account-changing call.
    public const int AccountSessionReplaced = 1412;   // 409, extension `currentSession`: the request's session is not the player's current one
    public const int AccountVersionStale = 1413;      // 409, extension `currentAccountVersion`: the account changed since the screen read it
    public const int RunStartSuperseded = 1414;       // 409: a run start older than a run Runs already stored for the player (spec economy-split E7; Runs' own check since 4b)
    public const int RateLimited = 1201;              // 429 + Retry-After
    public const int ServiceUnavailable = 1501;       // 503 + Retry-After: a service the request needs is down (spec economy-split E2, E9, E10)
    // Spec challenges 3.2 (slice 4j): the Challenges service (16xx). Down is 503 1501, as every service.
    public const int ChallengeCatalogInvalid = 1601;  // 400: a bad id, tab, cycle, tiers, criterion or filter, an unknown reward rule, a boss/ id, a week's unknown entry
    // Spec player-inbox 3.2 (slice 4e): the Inbox and Economy's gifts (17xx; 16xx is 4j's challenges).
    public const int InboxRequestInvalid = 1701;      // 400: a limit out of range, no ids or more than 100
    public const int InboxSendInvalid = 1702;         // 400: no players or more than 100, a title or body too long, an unknown sender
    public const int GiftInvalid = 1703;              // 400 (Economy): gems out of range, the text limits, no gift ids or more than 100
    public const int ClaimsPaused = 1704;             // 409 (Economy): settlement is paused, nothing claimed
    public const int GiftExpired = 1705;              // 409 (Economy, spec data-retention DR15): a gift older than Economy:GiftExpiry; nothing paid
}
