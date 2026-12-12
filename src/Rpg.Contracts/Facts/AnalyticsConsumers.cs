namespace Rpg.Contracts.Facts;

/// <summary>
/// Spec analytics-economy AE2, 3.1 (slice 4k): Analytics' consumer groups on the economy and challenge fact topics, unprefixed
/// (<c>Kafka:TopicPrefix</c> is put before them). The run group keeps its configuration key (<c>Analytics:ConsumerGroup</c>,
/// default <c>rpg-analytics</c>); every group parks its copies on <c>analytics.dlq</c>. A rename breaks a deployed group's
/// offsets, so the contract test pins every string.
/// </summary>
public static class AnalyticsConsumers
{
    /// <summary>The group on <c>economy.facts</c> (handler <c>EconomyFactProjector</c>).</summary>
    public const string EconomyGroup = "rpg-analytics-economy";

    /// <summary>The group on <c>challenge.facts</c> (handler <c>ChallengeFactProjector</c>).</summary>
    public const string ChallengesGroup = "rpg-analytics-challenges";
}
