using System.Text.Json;
using System.Text.Json.Serialization;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;

namespace Rpg.Contracts.Facts;

/// <summary>
/// The fact topics and their headers (spec game-analytics G3, G22). Unprefixed: <c>Kafka:TopicPrefix</c> is added by the sink.
/// <para>
/// <b>Ordering contract, for every consumer.</b> Facts of one player are published in the order their outbox rows were
/// inserted, <b>best effort</b>: across the three topics there is no order at all, a parked outbox row lets later facts of
/// its player go ahead, and the backfill and redrives deliver old facts late. A consumer must not rely on strict per-player
/// order; it must be idempotent by <see cref="FactEnvelope{T}.EventId"/> and correct in any order (spec 3.1).
/// </para>
/// A rename breaks the deployed consumers, so the golden test pins every string.
/// </summary>
public static class FactTopics
{
    /// <summary>Every accepted action, one message per action (G4).</summary>
    public const string RunActions = "run.actions";

    /// <summary><c>RunStarted</c>, <c>PrefixAdvanced</c>, <c>FloorVerified</c>, <c>RunRolledBack</c>, <c>RunEnded</c>.</summary>
    public const string RunFacts = "run.facts";

    /// <summary>
    /// <c>ActionVerified</c>, and the run's one final fact (spec economy-split E19): <c>RunVerified</c> or <c>RunRejected</c>.
    /// Final, never taken back (G22).
    /// </summary>
    public const string RunVerified = "run.verified";

    /// <summary>Analytics' parked events (G8).</summary>
    public const string AnalyticsDeadLetter = "analytics.dlq";

    /// <summary>The envelope's event id.</summary>
    public const string MessageIdHeader = "message-id";

    public const string TypeHeader = "fact-type";
    public const string SchemaVersionHeader = "schema-version";

    /// <summary>
    /// Unix ms of the envelope's <c>OccurredAt</c>: when the change was made (the request's or the verdict's time, taken
    /// before its transaction; a commit follows within that transaction's run time). For the end-to-end delay metric.
    /// </summary>
    public const string OccurredAtHeader = "occurred-at";

    /// <summary>Dead letters only.</summary>
    public const string ReasonHeader = "x-reason";

    public const string TraceParentHeader = "traceparent";
}

/// <summary>
/// Economy's consumer of the run facts (spec economy-split 2.2, 3.7): the group that pays verified battles from
/// <c>run.verified</c> and the topic it parks unreadable facts on. Hosted by the API until Economy is its own service (PR 4).
/// </summary>
public static class EconomyRunFacts
{
    public const string Group = "rpg-economy-runs";

    public const string DeadLetter = "economy-runs.dlq";
}

/// <summary>Every fact type, by name: a small fixed set, so it is also a metric label.</summary>
public static class FactTypes
{
    /// <summary>On <see cref="FactTopics.RunActions"/>.</summary>
    public const string RunActionAccepted = "RunActionAccepted";

    public const string RunStarted = "RunStarted";
    public const string PrefixAdvanced = "PrefixAdvanced";
    public const string FloorVerified = "FloorVerified";
    public const string RunRolledBack = "RunRolledBack";
    public const string RunEnded = "RunEnded";

    /// <summary>On <see cref="FactTopics.RunVerified"/>.</summary>
    public const string ActionVerified = "ActionVerified";

    /// <summary>On <see cref="FactTopics.RunVerified"/>.</summary>
    public const string RunVerified = "RunVerified";

    /// <summary>On <see cref="FactTopics.RunVerified"/> (spec economy-split E19).</summary>
    public const string RunRejected = "RunRejected";

    public static readonly IReadOnlyList<string> All =
    [
        RunActionAccepted, RunStarted, PrefixAdvanced, FloorVerified, RunRolledBack, RunEnded, ActionVerified, RunVerified,
        RunRejected,
    ];

    /// <summary>The topic each type is published on.</summary>
    public static string TopicOf(string type) => type switch
    {
        RunActionAccepted => FactTopics.RunActions,
        ActionVerified or RunVerified or RunRejected => FactTopics.RunVerified,
        _ => FactTopics.RunFacts,
    };
}

/// <summary>The message value on every fact topic. <c>Payload</c> is the record named by <c>Type</c> at <c>SchemaVersion</c>.</summary>
public sealed record FactEnvelope<T>(Guid EventId, string Type, int SchemaVersion, DateTimeOffset OccurredAt, Guid PlayerId,
    Guid RunId, T Payload);

/// <summary>
/// v1. One action the server stored (G4: one message per action; one outbox row carries an upload's actions). Snapshots and
/// state hashes are not carried.
/// </summary>
/// <param name="Epoch">The run's epoch when the action was accepted.</param>
/// <param name="Action">As uploaded, battle included (conditions and action log). It embeds the game's wire record, so a
/// change to the client's wire that is not purely additive is a breaking fact change: a new version (G11).</param>
/// <param name="PlayedAt">The client's clock (hints only, G16).</param>
/// <param name="ReceivedAt">The server's receipt time (the live tiles and the day buckets use it).</param>
public sealed record RunActionAccepted(int Epoch, int Seq, int Floor, RunAction Action, DateTimeOffset PlayedAt,
    DateTimeOffset ReceivedAt);

/// <summary>v1.</summary>
public sealed record RunStarted(string RulesetVersion, string RunStructureId, IReadOnlyList<string> CharacterIds,
    DateTimeOffset StartedAt);

/// <summary>v1. The run's verified prefix reached <c>VerifiedSeq</c> (never lower than an earlier one: invariant I1).</summary>
public sealed record PrefixAdvanced(int Epoch, int VerifiedSeq);

/// <summary>v1.</summary>
/// <param name="Digest">The verified floor read model, opaque to Runs (G15); its schema checks nothing inside it (G11).</param>
public sealed record FloorVerified(int Epoch, int Floor, int EndSeq, DateTimeOffset VerifiedAt, JsonElement Digest);

/// <summary>v1. What <c>run_rollbacks</c> records. <c>Epoch</c> is the run's epoch after the rollback.</summary>
public sealed record RunRolledBack(int Epoch, int RollbackToSeq, int RejectedStepNo, string Reason, int VoidedActions,
    int VoidedBattles, bool Terminal, DateTimeOffset RolledBackAt);

/// <summary>
/// v1. <c>Status</c> is Won, Lost, Abandoned or Rejected. A run can have two: Lost or Abandoned, then Rejected (G19).
/// </summary>
public sealed record RunEnded(RunStatus Status, int Epoch, int LastSeq, int VerifiedSeq, int FloorReached,
    DateTimeOffset EndedAt);

/// <summary>
/// The statuses a <see cref="RunEnded"/> carries: a run in one of them has had (or will have, in the same transaction) its
/// <c>RunEnded</c>. One list: Runs writes the fact from it, and Economy releases a run lock early from it (spec economy-split E8).
/// </summary>
public static class RunEndedStatuses
{
    public static IReadOnlySet<RunStatus> All { get; } =
        new HashSet<RunStatus> { RunStatus.Won, RunStatus.Lost, RunStatus.Abandoned, RunStatus.Rejected };
}

/// <summary>
/// v1 (G22). An action inside the verified prefix: final, never taken back. The same action fields as
/// <see cref="RunActionAccepted"/>, plus when the prefix reached it.
/// </summary>
/// <param name="ReceivedAt">The server's receipt time; for a battle it equals <c>battle_sessions.submitted_at</c> (both are the
/// upload's time), the time a reward's cycle is decided at (spec economy-split 3.1).</param>
/// <param name="Facts">Spec economy-split E3 (additive, still v1): a battle action's replay facts as its stored verdict holds them
/// (bosses, party, completions); left out when null (not a battle, or a battle stored before the field).</param>
/// <param name="Outcome">The battle's outcome from its stored verdict; left out when null.</param>
/// <param name="Milestones">Spec challenges 3.1 (slice 4j, additive): the run milestones that first held after this action, from
/// its verified step's stored verdict; left out when null (none, or a fact from before the field).</param>
/// <param name="RunStartedAt">Spec challenges J10 (additive): when the run started (<c>runs.started_at</c>); Challenges counts
/// only runs started at or after its cutover. Left out when null.</param>
/// <param name="Stats">Spec daily-challenges 3.1 (slice 4l, additive): what this action added to the run stats, from its verified
/// step's stored verdict; left out when null (none, or a verifier from before the field: DC10).</param>
public sealed record ActionVerified(int Epoch, int Seq, int Floor, RunAction Action, DateTimeOffset PlayedAt,
    DateTimeOffset ReceivedAt, DateTimeOffset VerifiedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BattleFacts? Facts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BattleOutcome? Outcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Milestones = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RunStartedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StatCount>? Stats = null);

/// <summary>Spec daily-challenges 3.1: one run stat (a <c>Stat.*</c> tag) and what an action added to it (&gt; 0).</summary>
public sealed record StatCount(string Stat, int Count);

/// <summary>v1 (G22). The run is verified (G14): Won, or Lost / Abandoned with every action verified. Final.</summary>
/// <param name="PartyMoves">Party decisions only, One More actions and ult interrupts included, over the battles of the run's
/// live actions (voided battles excluded). They are the action-log entries: the log records only party decisions
/// (fewest-moves, G17).</param>
/// <param name="Chapters">Spec challenges 3.1 (slice 4j, additive): the chapters the run's route picked (its live
/// <c>next_floor</c> actions' <c>Chapter</c>, in seq order, each once); left out when null.</param>
/// <param name="EndedAt">Spec challenges J7 (additive): when the server ended the run (<c>runs.ended_at</c>), the time a weekly
/// challenge's cycle is decided at; left out when null.</param>
/// <param name="RunStructureId">Spec challenges 3.3 (additive, 4j): the run's structure (<c>runs.run_structure_id</c>), for the
/// "Beat The Descent" completions; left out when null.</param>
public sealed record RunVerified(RunStatus Status, string RulesetVersion, IReadOnlyList<string> CharacterIds, int LastSeq,
    int FloorReached, long PartyMoves, DateTimeOffset StartedAt, DateTimeOffset VerifiedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Chapters = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RunStructureId = null);

/// <summary>
/// v1, on <c>run.verified</c> (spec economy-split E19). The run's one final fact when it is not verified: a run gets exactly
/// one of <see cref="RunVerified"/> and <see cref="RunRejected"/>, never both. Final.
/// </summary>
/// <param name="Reason">A <see cref="RunRejectedReasons"/> value: <c>Replay</c> (a 2002 verdict ended it) or <c>Operator</c>.</param>
/// <param name="LastVerifiedSeq">The run's verified prefix when it was rejected.</param>
public sealed record RunRejected(string Reason, int LastVerifiedSeq, DateTimeOffset StartedAt, DateTimeOffset RejectedAt);

/// <summary>Why a run got <see cref="RunRejected"/>: a small fixed set (also a metric label).</summary>
public static class RunRejectedReasons
{
    /// <summary>A replay rejected a step and the run could not roll back (spec run-verify 2.4).</summary>
    public const string Replay = "Replay";

    /// <summary><c>POST /api/v1/admin/runs/{id}/reject</c>: an operator closed a run left undecided (a step dead-lettered for good).</summary>
    public const string Operator = "Operator";
}
