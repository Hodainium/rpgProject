using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Runs.Steps;

namespace Rpg.VerifierWorker.Tests.Infrastructure;

/// <summary>
/// The worker asking Runs for a step's input in process (spec economy-split E4): Runs' own <see cref="StepInputs"/>, its outcome
/// mapped as <c>HttpStepInputSource</c> maps the HTTP status. An exception in Runs (its database down) is what a 5xx is to the
/// worker: <see cref="StepInputAnswer.Unavailable"/>. The HTTP path itself is covered by <c>StepInputHttpTests</c>.
/// </summary>
public sealed class LocalStepInputSource(StepInputs inputs) : IStepInputSource
{
    public async Task<StepInputAnswer> GetAsync(VerifyStepJob job, CancellationToken ct)
    {
        try
        {
            return await inputs.GetAsync(job.RunId, job.Epoch, job.StepNo, ct) switch
            {
                StepInputOutcome.Ready ready => new StepInputAnswer.Ready(ready.RequestJson,
                    Enum.Parse<StepKind>(ready.Kind, ignoreCase: true)),
                StepInputOutcome.NotReady => new StepInputAnswer.NotReady(),
                StepInputOutcome.Gone gone => new StepInputAnswer.Gone(gone.Conflict),
                _ => new StepInputAnswer.NotFound(),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new StepInputAnswer.Unavailable($"500 from Runs: {ex.Message}");
        }
    }
}

/// <summary>
/// A job from start to applied verdict in one call, as the deployed pieces do it in turn (spec economy-split 2.1): the worker's
/// <see cref="StepProcessor"/> decides (input from Runs, replay), then what it would publish on <c>verify.verdicts</c> is applied
/// by Runs' <see cref="VerdictApplier"/>, and what that verified is paid (<paramref name="payouts"/>: the outbox's
/// <c>ActionVerified</c> rows through the payout consumer, spec economy-split E3, as if the relay and the broker were instant).
/// The returned decision is the worker's, except that a result Runs found decided already reads <c>duplicate</c> (the label the
/// worker gave such a job when it wrote Postgres itself).
/// </summary>
public sealed class StepPipeline(IServiceProvider services, Func<CancellationToken, Task> payouts)
{
    private StepProcessor Processor => services.GetRequiredService<StepProcessor>();

    private VerdictApplier Applier => services.GetRequiredService<VerdictApplier>();

    /// <summary>Runs between Runs' commit and the return, where its verdict consumer could die before its offset commit.</summary>
    public Func<Task>? AfterCommit
    {
        get => Applier.AfterCommitHook;
        set => Applier.AfterCommitHook = value;
    }

    public async Task<JobDecision> ProcessAsync(VerifyStepJob job, CancellationToken ct, int attempt = 0)
    {
        var decision = await Processor.ProcessAsync(job, ct, attempt);
        if (decision.Publish is not { } result)
        {
            return decision;
        }

        string applied;
        try
        {
            applied = await Applier.ApplyAsync(result, ct);
        }
        finally
        {
            await payouts(ct);   // what Runs committed is in the outbox even if its consumer died before the offset commit
        }

        return applied == "duplicate" && result.Kind == StepResultKind.Verdict
            ? decision with { Result = "duplicate" }
            : decision;
    }
}
