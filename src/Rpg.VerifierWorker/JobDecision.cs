using System.Diagnostics;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;

namespace Rpg.VerifierWorker;

public enum JobAction
{
    /// <summary>Done (a result to publish, or nothing to do): commit the offset, with <see cref="JobDecision.Result"/> if any.</summary>
    Ack,

    /// <summary>Produce to <see cref="JobDecision.Tier"/>'s topic, then commit the offset.</summary>
    Retry,

    /// <summary>Produce to the dead-letter topic with <see cref="JobDecision.Reason"/> (and the result, if any), then commit the offset.</summary>
    DeadLetter,
}

/// <param name="Result">The <c>rpg_step_jobs</c> label.</param>
/// <param name="Attempt">The attempt count to put in the retry message's header.</param>
/// <param name="Publish">Spec economy-split E5: what goes to <c>verify.verdicts</c> in the job's transaction (a verdict, or the
/// dead-letter result that tells Runs to mark the step); null = nothing.</param>
public sealed record JobDecision(JobAction Action, string Result, RetryTier? Tier = null, string? Reason = null,
    int Attempt = 0, VerifyStepResult? Publish = null);

/// <summary>The worker's trace source (added to the tracer in Program).</summary>
public static class WorkerTrace
{
    public static readonly ActivitySource Source = new("Rpg.VerifierWorker");
}
