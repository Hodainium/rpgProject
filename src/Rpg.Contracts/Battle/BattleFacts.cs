namespace Rpg.Contracts.Battle;

/// <summary>
/// What the replay learned from content that C# must never know (spec settlement-outbox 3.1): computed by the Godot
/// runner from the content the replay loaded, never by the worker and never by the client. Settlement multiplies these
/// by a configured amount and nothing more.
/// </summary>
/// <param name="EncounterId">The encounter the battle was played against.</param>
/// <param name="BossIds">The encounter's enemies tagged <c>Enemy.Boss</c>; empty for an ordinary battle.</param>
/// <param name="PartyCharacterIds">The party's character ids, in slot order.</param>
/// <param name="Completions">Challenges the battle completed (spec economy-challenges 3.1), each a challenge of its own on the
/// server; a content star is one such challenge. Omitted from JSON when null. Bosses stay in <paramref name="BossIds"/>.</param>
/// <param name="Kills">Spec challenges 3.1 (slice 4j, additive): the battle's enemies that died, per enemy id, matched by the
/// content's kill tag query (summons excluded); computed by the replay, never read from the client. Omitted from JSON when null.</param>
public sealed record BattleFacts(string EncounterId, IReadOnlyList<string> BossIds, IReadOnlyList<string> PartyCharacterIds,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CompletionFact>? Completions = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<KillCount>? Kills = null);

/// <summary>One challenge a battle completed. The server decides what it is worth.</summary>
public sealed record CompletionFact(string ChallengeId);

/// <summary>Spec challenges 3.1: how many enemies of one id died in a battle (what the Challenges service counts).</summary>
public sealed record KillCount(string EnemyId, int Count);
