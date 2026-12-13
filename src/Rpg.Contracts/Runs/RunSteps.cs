using System.Text.Json;
using System.Text.Json.Serialization;
using Rpg.Contracts.Battle;

namespace Rpg.Contracts.Runs;

// Spec run-verify 3.1. Wire shapes only: the server never interprets a snapshot, a floor digest or a step's actions.

/// <summary>
/// The Kafka message value on <see cref="VerifyTopics.Steps"/> (spec kafka-jobs 3). Small on purpose, a claim check (spec
/// economy-split E4): the worker asks Runs for the step's <see cref="StepRequest"/> when the job runs.
/// </summary>
/// <param name="RequeueGen">The step's requeue generation when the job was written (<c>run_steps.requeue_gen</c>): 0 for the
/// first job, one more for each operator redrive (spec economy-split 2.1). The worker echoes it in its result, and Runs applies a
/// dead-letter result only for the step's current generation. Left out of the JSON at 0.</param>
public sealed record VerifyStepJob(Guid RunId, int Epoch, int StepNo, string RulesetVersion, DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int RequeueGen = 0);

/// <summary>A genesis step is made at run start (step 0); a battle step ends at a <c>battle</c> action; <c>end</c> at the win.</summary>
public enum StepKind { Genesis, Segment, Battle, End }

public enum StepStatus { Pending, Verified, Rejected, Voided }

/// <summary>
/// What <c>step_main.tscn</c> reads (<c>--in</c>). Built by Runs from Postgres, never from the client, and served to the worker
/// (spec economy-split E4: <c>GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input</c>).
/// </summary>
/// <param name="FloorSeeds">The server's seeds (floor to decimal string), never the client's.</param>
/// <param name="StartSnapshot">Null for a genesis step (the job rebuilds the start).</param>
/// <param name="EndRunHash">The <c>RunEndRequest.RunHash</c> for an <c>end</c> step.</param>
public sealed record StepRequest(int SchemaVersion, string RunId, string RunStructureId,
    IReadOnlyList<string> CharacterIds, IReadOnlyDictionary<int, string> FloorSeeds, int FromSeq, int ToSeq,
    StepKind Kind, JsonElement? StartSnapshot, string? StartStateHash, IReadOnlyList<RunActionRequest> Actions,
    string? EndRunHash,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CardPool = null);   // spec card-collection 2.5: the run's pool from `runs`, never the client's

public enum StepMismatchReason
{
    /// <summary>The runner refused the request itself (exit 3).</summary>
    MalformedRequest,
    /// <summary>The restored start snapshot's hash is not the one claimed at <c>from_seq</c>.</summary>
    SnapshotHashMismatch,
    /// <summary>The snapshot's floor seeds are not the server's.</summary>
    ForeignSeed,
    /// <summary>The snapshot's run id, structure or party is not the run's.</summary>
    WrongSetup,
    /// <summary>The run refused an action (illegal, not in stock, no key, not adjacent …).</summary>
    ActionRefused,
    /// <summary>A battle's claimed conditions are not what the run state produces.</summary>
    ConditionsMismatch,
    /// <summary>A battle's replayed outcome or final hash differs from the claim.</summary>
    BattleMismatch,
    /// <summary>A claimed state hash differs from the replayed one.</summary>
    StateHashMismatch,
    /// <summary>An <c>end</c> that is not a win, or whose run hash differs.</summary>
    NotWon,
    /// <summary>Set by the aggregator: the client's seq 1 hash is not the server's anchor.</summary>
    GenesisMismatch,
    /// <summary>Set by the aggregator: a step's verified end is not the next step's start.</summary>
    LinkBroken,
}

public sealed record StepMismatch(StepMismatchReason Reason, int Seq, string Detail);

/// <summary>
/// <c>step_main</c>'s result and the stored verdict. The same error contract as battles: Rejected is 2002, never an
/// HTTP status.
/// </summary>
/// <param name="EndSnapshot">The verifier's own state at the step's end, on a verified step: the rebuilt start state of a
/// genesis step (stored as the run's genesis snapshot), and since spec hash-id-lists (H12) the state a replay step reached
/// (stored beside the client's claim at <c>ToSeq</c>, which the next step and a resume then use).</param>
/// <param name="Battles">One replay result per battle the step contains (outcome, final hash, facts).</param>
/// <param name="FloorDigest">The floor read model, when the step entered a floor (opaque JSON owned by GDScript).</param>
/// <param name="Milestones">Spec challenges 3.1 (slice 4j, additive): the run milestones (content <c>RunMilestone</c>s) whose
/// conditions first held inside this step, each with the action seq after which it held; computed by the replay. Stored whole
/// in <c>run_steps.verdict</c>. Omitted from JSON when null.</param>
/// <param name="Stats">Spec daily-challenges 3.1 (slice 4l, additive): what each action added to the run stats (<c>Stat.*</c>
/// tags), counted by the replay; ordered by seq, then stat. Omitted from JSON when null (no stats, or an older verifier).</param>
public sealed record StepVerdict(ReplayVerdict Status, int? ErrorCode, string? Error, StepMismatch? Mismatch,
    string StartHash, string EndHash,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? EndSnapshot,
    IReadOnlyList<ReplayResult> Battles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? FloorDigest,
    string VerifierRulesetVersion, string EngineVersion, DateTimeOffset VerifiedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MilestoneFact>? Milestones = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StatFact>? Stats = null);

/// <summary>Spec challenges 3.1: a run milestone that held after action <paramref name="Seq"/> (once per run).</summary>
public sealed record MilestoneFact(string MilestoneId, int Seq);

/// <summary>Spec daily-challenges 3.1: what action <paramref name="Seq"/> added to a run stat, by the replay. Count &gt; 0.</summary>
public sealed record StatFact(int Seq, string Stat, int Count);

/// <summary>What a worker publishes on <see cref="VerifyTopics.Verdicts"/> (spec economy-split 3.2).</summary>
public enum StepResultKind { Verdict, DeadLettered }

/// <summary>
/// The message value on <see cref="VerifyTopics.Verdicts"/> (spec economy-split E5), keyed by run id. Runs applies it in one
/// transaction; idempotent by (<paramref name="RunId"/>, <paramref name="Epoch"/>, <paramref name="StepNo"/>): the step's
/// guarded update drops a second copy.
/// </summary>
/// <param name="Attempt">The job's attempt as its retry headers carry it (1-based: the attempt this result ends).</param>
/// <param name="Verdict">Set when <paramref name="Kind"/> is Verdict: what step_main returned, with the worker's ruleset version.</param>
/// <param name="DeadLetterReason">Set when <paramref name="Kind"/> is DeadLettered: ruleset | attempts | genesis_missing |
/// input_error | verdict_too_large.</param>
/// <param name="RequeueGen">The job's <see cref="VerifyStepJob.RequeueGen"/>: a dead-letter result of an older generation
/// than the step's is stale (a redrive came after its job) and changes nothing. Left out of the JSON at 0.</param>
public sealed record VerifyStepResult(Guid RunId, int Epoch, int StepNo, int Attempt, StepResultKind Kind,
    StepVerdict? Verdict, string? DeadLetterReason, string WorkerId, DateTimeOffset At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int RequeueGen = 0);

/// <summary>
/// GET /api/v1/runs/{runId}/floors/{floor}: the read model of a floor whose entering step is verified. <c>VerifiedAt</c> is
/// when the floor's whole log became verified (it leaves the floor), null while the player is still on it.
/// </summary>
public sealed record FloorDigestResponse(string RunId, int Floor, DateTimeOffset? VerifiedAt, JsonElement Digest);

/// <summary>GET /api/v1/runs/{runId}/steps (Development): the steps and their state, for tests and e2e.</summary>
public sealed record RunStepDto(int Epoch, int StepNo, int FromSeq, int ToSeq, StepKind Kind, StepStatus Status,
    string? Reason);
