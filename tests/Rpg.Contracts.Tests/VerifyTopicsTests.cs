using Rpg.Contracts.Battle;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec kafka-jobs 6: the topic, group and header names and the key format as golden strings. A rename breaks the deployed
/// consumers (the worker reads what the relay wrote yesterday), so it must be deliberate.
/// </summary>
public class VerifyTopicsTests
{
    [Fact]
    public void TheTopicsAndGroups_ArePinned()
    {
        Assert.Equal(("verify.steps", "verify.steps.dlq", "rpg-verifier", "rpg-verifier-retry"),
            (VerifyTopics.Steps, VerifyTopics.DeadLetter, VerifyTopics.VerifierGroup, VerifyTopics.RetryGroup));
    }

    /// <summary>Spec economy-split E5: the workers' results, Runs' consumer group of them and its dead-letter topic.</summary>
    [Fact]
    public void TheVerdictTopicAndGroup_ArePinned()
    {
        Assert.Equal(("verify.verdicts", "verify.verdicts.dlq", "rpg-runs-verdicts"),
            (VerifyTopics.Verdicts, VerifyTopics.VerdictsDeadLetter, VerifyTopics.VerdictsGroup));
        Assert.Equal(("fact-type", "schema-version"), (VerifyTopics.ResultKindHeader, VerifyTopics.SchemaVersionHeader));
    }

    [Fact]
    public void TheHeaders_ArePinned()
    {
        Assert.Equal(("message-id", "x-attempt", "x-reason", "x-not-before", "traceparent"),
            (VerifyTopics.MessageIdHeader, VerifyTopics.AttemptHeader, VerifyTopics.ReasonHeader, VerifyTopics.NotBeforeHeader,
             VerifyTopics.TraceParentHeader));
    }

    [Fact]
    public void TheKey_IsRunIdColonStepNo()
    {
        Assert.Equal("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b:12",
            VerifyTopics.Key(Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b"), 12));
    }

    [Fact]
    public void TheRetryTiers_Are5s30s120s_InOrder_OnDistinctTopics()
    {
        Assert.Equal([5, 30, 120], VerifyTopics.RetryTiers.Select(t => (int)t.Delay.TotalSeconds));
        Assert.Equal(["verify.steps.retry.5s", "verify.steps.retry.30s", "verify.steps.retry.120s"],
            VerifyTopics.RetryTiers.Select(t => t.Topic));
        Assert.Equal(3, VerifyTopics.RetryTiers.Select(t => t.Topic).Append(VerifyTopics.Steps).Append(VerifyTopics.DeadLetter)
            .Distinct().Count() - 2);
    }
}
