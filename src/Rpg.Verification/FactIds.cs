using Rpg.Hosting.Facts;

namespace Rpg.Verification;

/// <summary>
/// Deterministic fact ids (spec game-analytics G5, 3.2): a name-based UUID, version 5 (SHA-1, RFC 9562), of a natural key per
/// fact. The same fact written twice (a retried upload, an aggregator pass run again, the backfill) gets the same id, so it is
/// one outbox row and one processed event.
/// </summary>
public static class FactIds
{
    /// <summary>Our own namespace, fixed forever: the system's one (<see cref="DeterministicIds"/>, spec economy-split E14).</summary>
    public static readonly Guid Namespace = DeterministicIds.Namespace;

    /// <summary>UUID v5 of the UTF-8 <paramref name="name"/> in <see cref="Namespace"/>.</summary>
    public static Guid Of(string name) => DeterministicIds.Of(name);

    private static string Id(Guid id) => id.ToString("D");

    /// <summary>The Kafka message of one accepted action (G4).</summary>
    public static Guid Action(Guid runId, int epoch, int seq) => Of($"action:{Id(runId)}:{epoch}:{seq}");

    /// <summary>The outbox row carrying an upload's accepted actions; never reaches Kafka.</summary>
    public static Guid ActionsRow(Guid runId, int epoch, int firstSeq) => Of($"actions:{Id(runId)}:{epoch}:{firstSeq}");

    public static Guid Started(Guid runId) => Of($"started:{Id(runId)}");

    public static Guid Prefix(Guid runId, int epoch, int verifiedSeq) => Of($"prefix:{Id(runId)}:{epoch}:{verifiedSeq}");

    public static Guid Floor(Guid runId, int floor) => Of($"floor:{Id(runId)}:{floor}");

    public static Guid Rollback(Guid runId, int epoch) => Of($"rollback:{Id(runId)}:{epoch}");

    /// <summary>One per status: a run can end Lost or Abandoned, then Rejected (G19).</summary>
    public static Guid Ended(Guid runId, string status) => Of($"ended:{Id(runId)}:{status}");

    /// <summary>The Kafka message of one verified action (G22): a verified action never changes, so the seq is enough.</summary>
    public static Guid Verified(Guid runId, int seq) => Of($"verified:{Id(runId)}:{seq}");

    /// <summary>The outbox row carrying one prefix advance's verified actions.</summary>
    public static Guid VerifiedRow(Guid runId, int fromSeq, int toSeq) => Of($"verified-actions:{Id(runId)}:{fromSeq}:{toSeq}");

    public static Guid RunVerified(Guid runId) => Of($"run-verified:{Id(runId)}");

    /// <summary>The run's final fact when it is rejected (spec economy-split E19): one per run, like <see cref="RunVerified"/>.</summary>
    public static Guid RunRejected(Guid runId) => Of($"run-rejected:{Id(runId)}");

    /// <summary>
    /// The backfill's outbox rows (G12, 3.2a): their own names, so a backfill row never shares an id with a live row that holds
    /// other actions (the conflict skip would drop the whole row). The messages inside carry the live ids.
    /// </summary>
    public static Guid BackfillActionsRow(Guid runId, int epoch, int firstSeq) =>
        Of($"backfill-actions:{Id(runId)}:{epoch}:{firstSeq}");

    public static Guid BackfillVerifiedRow(Guid runId, int fromSeq, int toSeq) =>
        Of($"backfill-verified:{Id(runId)}:{fromSeq}:{toSeq}");
}
