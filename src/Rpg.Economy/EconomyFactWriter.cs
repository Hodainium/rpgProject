using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Facts;
using Rpg.Hosting.Outbox;

namespace Rpg.Economy;

/// <summary>
/// Economy's fact ids (spec economy-split 3.4): a name-based UUID v5 (<see cref="DeterministicIds"/>, the system's one namespace)
/// of the change's own idempotency key, so a change retried after a rollback writes the same fact, and the outbox's conflict skip
/// keeps it one row. A replayed request writes nothing at all (it is answered from its request row before any write).
/// </summary>
public static class EconomyFactIds
{
    private static string Id(Guid id) => id.ToString("D");

    /// <param name="ledgerKey">The <c>wallet_ledger</c> row's <c>idempotency_key</c> that credited the gems.</param>
    public static Guid GemsCredited(string ledgerKey) => DeterministicIds.Of($"gems-credited:{ledgerKey}");

    /// <summary>The account request's key (<c>account_requests</c>), per player.</summary>
    public static Guid PackBought(Guid playerId, Guid requestKey) => DeterministicIds.Of($"pack-bought:{Id(playerId)}:{Id(requestKey)}");

    public static Guid PackOpened(Guid playerId, Guid requestKey) => DeterministicIds.Of($"pack-opened:{Id(playerId)}:{Id(requestKey)}");

    public static Guid CardDusted(Guid playerId, Guid requestKey) => DeterministicIds.Of($"card-dusted:{Id(playerId)}:{Id(requestKey)}");

    public static Guid CardCrafted(Guid playerId, Guid requestKey) => DeterministicIds.Of($"card-crafted:{Id(playerId)}:{Id(requestKey)}");

    /// <param name="refundKey">The refund's request key on <c>pack_ledger</c> (<c>CardStore.RefundKey</c>).</param>
    public static Guid PackRefunded(Guid playerId, Guid refundKey) => DeterministicIds.Of($"pack-refunded:{Id(playerId)}:{Id(refundKey)}");

    /// <summary>A session number is given once per account (it only goes up), so it names the start.</summary>
    public static Guid PlayerSessionStarted(Guid playerId, long session) =>
        DeterministicIds.Of($"session-started:{Id(playerId)}:{session}");

    /// <summary>A gift is sent once (spec player-inbox 2.2): its id names the fact. Its claim is a GemsCredited of ledger key <c>gift:{giftId}</c>.</summary>
    public static Guid GiftSent(Guid giftId) => DeterministicIds.Of($"gift-sent:{Id(giftId)}");

    /// <summary>A gift expires once (spec data-retention DR15): its id names the fact.</summary>
    public static Guid GiftExpired(Guid giftId) => DeterministicIds.Of($"gift-expired:{Id(giftId)}");
}

/// <summary>
/// The one writer of economy facts (spec economy-split E15): a fact is an outbox row of Economy's own outbox table, inserted in
/// the transaction of the change it reports, so it exists exactly when the change committed. Topic <c>economy.facts</c>, keyed by
/// the account; the relay publishes it (F27: while the relay or Kafka is down the rows wait, and the balances are already right).
/// </summary>
public static class EconomyFactWriter
{
    /// <summary>Economy's outbox table (migration 0003 of <c>Rpg.EconomyApi</c>).</summary>
    public const string OutboxTable = "economy_outbox";

    /// <summary>Every economy fact is written at v1 (spec 3.4).</summary>
    public const int SchemaVersion = 1;

    /// <param name="table">The outbox table: <see cref="OutboxTable"/> in Economy's database.</param>
    /// <param name="runId">The run the fact is about (a battle's payout), else <see cref="Guid.Empty"/>.</param>
    /// <returns>True when the row was inserted (false: the same fact is already there).</returns>
    public static Task<bool> WriteAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, string table, Guid eventId,
        string type, Guid playerId, Guid runId, T payload, DateTimeOffset now, CancellationToken ct)
    {
        var envelope = new FactEnvelope<T>(eventId, type, SchemaVersion, now, playerId, runId, payload);
        return OutboxWriter.InsertAsync(connection, transaction,
            new OutboxMessage(eventId, OutboxDestination.Kafka, EconomyFactTopics.EconomyFacts, playerId.ToString("D"), type,
                JsonSerializer.Serialize(envelope, RpgJson.Options)),
            ct, skipIfExists: true, table: table);
    }
}
