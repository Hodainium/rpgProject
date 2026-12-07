namespace Rpg.Contracts.Battle;

/// <summary>
/// The verification job topics (spec kafka-jobs 3), shared by the API (the outbox relay, the monitor, the stale-step
/// sweeper) and the verifier worker. Names only: no Kafka dependency here (<c>PurityTests</c>). A rename breaks the deployed
/// consumers, so the golden test pins every string.
/// </summary>
public static class VerifyTopics
{
    public const string Steps = "verify.steps";
    public const string DeadLetter = "verify.steps.dlq";
    public const string VerifierGroup = "rpg-verifier";
    public const string RetryGroup = "rpg-verifier-retry";

    /// <summary>Spec economy-split E5: the workers' results (a <c>VerifyStepResult</c>), keyed by run id; read by Runs.</summary>
    public const string Verdicts = "verify.verdicts";

    /// <summary>Spec economy-split 3.7: the results Runs' verdict consumer parked (unreadable, or failing for their content).</summary>
    public const string VerdictsDeadLetter = "verify.verdicts.dlq";

    /// <summary>Spec economy-split E5: Runs' verdict consumer.</summary>
    public const string VerdictsGroup = "rpg-runs-verdicts";

    /// <summary>Shortest delay first; each topic holds one delay, so due times are ordered within a partition.</summary>
    public static readonly IReadOnlyList<RetryTier> RetryTiers =
    [
        new("verify.steps.retry.5s", TimeSpan.FromSeconds(5)),
        new("verify.steps.retry.30s", TimeSpan.FromSeconds(30)),
        new("verify.steps.retry.120s", TimeSpan.FromSeconds(120)),
    ];

    /// <summary>The Kafka key of a step's job: every copy of one step's job lands in one partition (spec kafka-jobs K6).</summary>
    public static string Key(Guid runId, int stepNo) => $"{runId:D}:{stepNo}";

    /// <summary>The outbox row id, kept through retries and dead letters.</summary>
    public const string MessageIdHeader = "message-id";

    /// <summary>Runner errors so far, an int as UTF-8 text.</summary>
    public const string AttemptHeader = "x-attempt";

    /// <summary>On dead letters: ruleset | poison: ... | attempts | genesis_missing | error.</summary>
    public const string ReasonHeader = "x-reason";

    /// <summary>On retry topics: Unix ms when the job may run again.</summary>
    public const string NotBeforeHeader = "x-not-before";

    public const string TraceParentHeader = "traceparent";

    /// <summary>On <see cref="Verdicts"/>: the result's kind (Verdict | DeadLettered), as the fact topics' type header.</summary>
    public const string ResultKindHeader = "fact-type";

    /// <summary>On <see cref="Verdicts"/>: the result's schema version (1).</summary>
    public const string SchemaVersionHeader = "schema-version";
}

/// <param name="Topic">The retry topic.</param>
/// <param name="Delay">How long a message waits there before it goes back to <see cref="VerifyTopics.Steps"/>.</param>
public sealed record RetryTier(string Topic, TimeSpan Delay);
