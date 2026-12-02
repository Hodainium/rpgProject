namespace Rpg.Verification;

/// <summary>The Redis key formats the API and the verifier worker agree on (spec battle-verify 3.3, 3.4).</summary>
public static class VerifyPolicy
{
    public static string SessionKey(Guid runId, int seq) => $"battle:session:{runId:D}:{seq}";

    public static string VerdictKey(Guid runId, int seq) => $"battle:verdict:{runId:D}:{seq}";

    /// <summary>
    /// Review fix: a rollback voided this battle (spec run-verify 2.4). Set with the deletion of its session and verdict keys
    /// and kept for <see cref="VoidedTtl"/>, it stops a reader that loaded the voided row from Postgres just before the
    /// rollback from caching it again afterwards (the cache refill writes only while no tombstone exists).
    /// </summary>
    public static string VoidedKey(Guid runId, int seq) => $"battle:voided:{runId:D}:{seq}";

    /// <summary>How long a tombstone lasts: far longer than one API read of a battle takes.</summary>
    public static readonly TimeSpan VoidedTtl = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Spec settlement-outbox 3.5: the cached wallet; the worker deletes it after a settlement commits. Versioned since spec
    /// account-session renamed the wallet's Version to AccountVersion: an entry cached under the old shape is never read (it
    /// would read as account version 0); the old `wallet:{id}` entries simply expire (60 s).
    /// </summary>
    public static string WalletKey(Guid playerId) => $"wallet:v2:{playerId:D}";
}
