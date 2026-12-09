namespace Rpg.Contracts.Facts;

/// <summary>
/// Spec player-inbox 3.2, 3.5 (slice 4e): the Inbox's consumer groups and its dead-letter topic, unprefixed (<c>Kafka:TopicPrefix</c>
/// is put before them). A rename breaks a deployed group's offsets, so the contract test pins every string.
/// </summary>
public static class InboxConsumers
{
    /// <summary>The group on <c>economy.facts</c>: completion marks become prompts, gifts become mail, claims mark it claimed.</summary>
    public const string EconomyGroup = "rpg-inbox-economy";

    /// <summary>The group on <c>challenge.facts</c> (added by slice 4j, spec challenges 2.5).</summary>
    public const string ChallengesGroup = "rpg-inbox-challenges";

    /// <summary>Parked copies from both groups (1 partition, 30 days, as <c>economy.dlq</c>).</summary>
    public const string DeadLetter = "inbox.dlq";
}
