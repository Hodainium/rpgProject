namespace Rpg.Contracts.Internal;

// Spec economy-split 3.3: service-to-service contracts, never the game client's.

/// <summary>
/// The 409 body of <c>GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input</c> (Runs; role <c>runs-internal</c>; spec
/// economy-split E4; query <c>gen</c>: the job's requeue generation, 0 when left out), and of its 404 (status Unknown, reason unknown_step: a 404 without it is not Runs' answer, e.g. a wrong
/// base address). The 200 body is the step's <see cref="Runs.StepRequest"/>, a 425 means not ready yet (the genesis start
/// snapshot).
/// </summary>
/// <param name="Status">The step's status: Verified | Rejected (decided already), Voided (no longer needed), DeadLettered
/// (Pending, but Runs parked it: its job goes to the dead-letter topic), Pending (reason requeued: the job is older than the
/// step's last redrive, whose own job is on its way), Unknown (404).</param>
/// <param name="Reason">Why, as the worker's job label: duplicate | superseded | run_gone | genesis_missing | input_error |
/// requeued | unknown_step.</param>
public sealed record StepInputConflict(string Status, string Reason);

/// <summary>The <see cref="StepInputConflict.Reason"/> values.</summary>
public static class StepInputReasons
{
    public const string Duplicate = "duplicate";
    public const string Superseded = "superseded";
    public const string RunGone = "run_gone";
    public const string GenesisMissing = "genesis_missing";

    /// <summary>Runs could not build the step's input from what it stored (a bug, not an outage): the step is dead-lettered.</summary>
    public const string InputError = "input_error";

    /// <summary>The job's requeue generation is older than the step's: an operator redrove the step after it was written.</summary>
    public const string Requeued = "requeued";

    /// <summary>The 404: Runs does not know the step.</summary>
    public const string UnknownStep = "unknown_step";
}
