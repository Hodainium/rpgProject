namespace Rpg.Contracts.Facts;

/// <summary>
/// Spec challenges 3.2, 3.6 (slice 4j): the Challenges service's fact topic, published through its own outbox in the transaction
/// that records each completion. Keyed by the player; kept forever, or 30 days where the data lake archives it; created by Challenges (as Economy creates
/// <c>economy.facts</c>). Unprefixed: <c>Kafka:TopicPrefix</c> is added by the sink. The headers are the run facts'
/// (<see cref="FactTopics"/>) and the envelope is <see cref="FactEnvelope{T}"/> with <c>RunId</c> = the run whose fact completed
/// the tier. A rename breaks the deployed consumers, so the golden test pins every string.
/// </summary>
public static class ChallengeFactTopics
{
    public const string ChallengeFacts = "challenge.facts";
}

/// <summary>Every challenge fact type, by name: a small fixed set, so it is also a metric label.</summary>
public static class ChallengeFactTypes
{
    public const string ChallengeCompleted = "ChallengeCompleted";

    public static readonly IReadOnlyList<string> All = [ChallengeCompleted];
}

/// <summary>The consumer groups of spec challenges and their dead-letter topics (1 partition, 30 days), as <see cref="EconomyRunFacts"/>.</summary>
public static class ChallengeConsumers
{
    /// <summary>Challenges' group on <c>run.verified</c> (J1).</summary>
    public const string Group = "rpg-challenges";

    public const string DeadLetter = "challenges.dlq";

    /// <summary>Economy's grant group on <c>challenge.facts</c> (J12).</summary>
    public const string GrantsGroup = "rpg-economy-grants";

    public const string GrantsDeadLetter = "economy-grants.dlq";
}

/// <summary>
/// v1, on <c>challenge.facts</c>: a player completed tier <paramref name="Tier"/> of a challenge in a cycle, and it pays
/// <paramref name="Amount"/> (written only for an amount above 0: a retired rule completes the tier and publishes nothing, F16).
/// Economy grants it (J12); the Inbox makes a prompt of it (J11). Event id:
/// <c>FactIds.Of("challenge:{playerId}:{challengeId}/t{tier}:{cycleKey}")</c>.
/// </summary>
/// <param name="Tier">1-based.</param>
/// <param name="TierCount">The challenge's tiers when it completed.</param>
/// <param name="CycleKey"><c>once</c> or the ISO week (<c>2026-W49</c>).</param>
/// <param name="RewardRule">Challenges' reward rule id that set the amount; with <paramref name="RuleVersion"/> it is the ledger's
/// <c>rule_ref</c>.</param>
/// <param name="CompletedAt">The deciding fact's time (the action's receipt or the run's end, J7).</param>
public sealed record ChallengeCompleted(string ChallengeId, int Tier, int TierCount, string CycleKey, string Currency, int Amount,
    string RewardRule, int RuleVersion, DateTimeOffset CompletedAt);
