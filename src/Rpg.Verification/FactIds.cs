using System.Security.Cryptography;
using System.Text;

namespace Rpg.Verification;

/// <summary>
/// Deterministic fact ids (spec game-analytics G5, 3.2): a name-based UUID, version 5 (SHA-1, RFC 9562), of a natural key per
/// fact. The same fact written twice (a retried upload, an aggregator pass run again, the backfill) gets the same id, so it is
/// one outbox row and one processed event.
/// </summary>
public static class FactIds
{
    /// <summary>Our own namespace, fixed forever: changing it changes every id (a golden vector pins it).</summary>
    public static readonly Guid Namespace = Guid.Parse("3b0f6c3e-4b1d-4a63-9e1c-6a2f0c4b8d10");

    /// <summary>UUID v5 of the UTF-8 <paramref name="name"/> in <see cref="Namespace"/>.</summary>
    public static Guid Of(string name)
    {
        Span<byte> input = stackalloc byte[16 + Encoding.UTF8.GetByteCount(name)];
        Namespace.TryWriteBytes(input[..16], bigEndian: true, out _);
        Encoding.UTF8.GetBytes(name, input[16..]);
        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(input, hash);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);   // version 5
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);   // variant RFC 9562
        return new Guid(hash[..16], bigEndian: true);
    }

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

    /// <summary>
    /// The backfill's outbox rows (G12, 3.2a): their own names, so a backfill row never shares an id with a live row that holds
    /// other actions (the conflict skip would drop the whole row). The messages inside carry the live ids.
    /// </summary>
    public static Guid BackfillActionsRow(Guid runId, int epoch, int firstSeq) =>
        Of($"backfill-actions:{Id(runId)}:{epoch}:{firstSeq}");

    public static Guid BackfillVerifiedRow(Guid runId, int fromSeq, int toSeq) =>
        Of($"backfill-verified:{Id(runId)}:{fromSeq}:{toSeq}");
}
