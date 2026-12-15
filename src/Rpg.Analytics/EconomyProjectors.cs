using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;

namespace Rpg.Analytics;

/// <summary>
/// Spec analytics-economy AE2, AE4 (slice 4k): what the economy and challenge projectors share. Each is the handler of its own
/// <see cref="FactConsumerHost{THandler}"/> (its group, its parked table, AE3); both store each fact as it is, idempotent by event
/// id (the shared <c>processed_events</c>: UUIDv5 ids of distinct prefixes never collide) and by natural key, in one transaction
/// per batch. A fact this build cannot read is poison at once (G8): another <c>schemaVersion</c>, a type header the envelope
/// contradicts, no message id, no player.
/// </summary>
public abstract class TableFactProjector(NpgsqlDataSource dataSource, AnalyticsMigrations migrations) : IFactHandler
{
    /// <summary>
    /// Tests only: called before each message is projected, inside its transaction; an exception it throws fails the projection as
    /// that exception would (a database that fails for a while, a forced poison).
    /// </summary>
    public Func<FactMessage, Exception?>? FailureHook { get; set; }

    async Task<IReadOnlyList<string>> IFactHandler.HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct) =>
        await ProjectBatchAsync(batch, ct);

    /// <summary>The host's call, with the group's watermark (spec data-retention DR6).</summary>
    async Task<IReadOnlyList<string>> IFactHandler.HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark,
        CancellationToken ct) => await ProjectBatchAsync(batch, ct, watermark);

    async Task<FactHandled> IFactHandler.HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FactMessage message, CancellationToken ct) => new(await ProjectAsync(connection, transaction, message, ct));

    /// <summary>Projects a batch in one transaction; returns each message's result, in order. Throws as a whole.</summary>
    /// <param name="watermark">The group's (spec data-retention DR6); none for a direct call (tests).</param>
    public async Task<IReadOnlyList<string>> ProjectBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct,
        IFactWatermark? watermark = null)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var gate = await (watermark ?? NoFactWatermark.Instance).BeginAsync(connection, transaction, batch, ct);
        var results = new List<string>(batch.Count);
        foreach (var message in batch)
        {
            results.Add(gate.Applied(message) ? FactResults.Duplicate : await ProjectAsync(connection, transaction, message, ct));
        }

        await gate.AdvanceAsync(ct);
        await transaction.CommitAsync(ct);
        return results;
    }

    /// <summary>
    /// One message inside the caller's transaction: <c>processed</c>, <c>duplicate</c>, <c>ignored</c> (a type this build does not
    /// know, F4) or <c>unused</c> (a type it reads and does not keep, AE9).
    /// </summary>
    public async Task<string> ProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        if (FailureHook?.Invoke(message) is { } injected)
        {
            throw injected;
        }

        var id = message.MessageId ?? throw new PoisonFactException("the message-id header is missing or not a uuid");
        var type = message.Type ?? throw new PoisonFactException("the fact-type header is missing");
        if (!Known(type))
        {
            return FactResults.Ignored;   // F4: a newer producer's type; a consumer reads what it knows
        }

        if (Unused(type))
        {
            return FactResults.Unused;
        }

        var batch = new NpgsqlBatch(connection, transaction);
        await using (batch)
        {
            Project(batch, type, id, message.Value);   // reads (and may throw poison) before anything is written
            await using (var processed = new NpgsqlCommand(
                """
                INSERT INTO processed_events (event_id, topic, type, partition, "offset") VALUES ($1, $2, $3, $4, $5)
                ON CONFLICT (event_id) DO NOTHING
                """, connection, transaction))
            {
                processed.Parameters.Add(new NpgsqlParameter { Value = id });
                processed.Parameters.Add(new NpgsqlParameter { Value = message.Name });
                processed.Parameters.Add(new NpgsqlParameter { Value = type });
                processed.Parameters.Add(new NpgsqlParameter { Value = message.Partition });
                processed.Parameters.Add(new NpgsqlParameter { Value = message.Offset });
                if (await processed.ExecuteNonQueryAsync(ct) == 0)
                {
                    return FactResults.Duplicate;
                }
            }

            if (batch.BatchCommands.Count > 0)   // a fact that keeps nothing (a session without a name, live-dashboard L17)
            {
                await batch.ExecuteNonQueryAsync(ct);
            }
        }

        return FactResults.Processed;
    }

    /// <summary>The types this projector reads (anything else is ignored).</summary>
    protected abstract bool Known(string type);

    /// <summary>Read types it acknowledges without keeping anything (counted <c>unused</c>).</summary>
    protected virtual bool Unused(string type) => false;

    /// <summary>Adds the fact's writes to <paramref name="batch"/>; throws poison for a fact it cannot read.</summary>
    protected abstract void Project(NpgsqlBatch batch, string type, Guid eventId, byte[] value);

    /// <summary>Reads a v1 envelope of <paramref name="type"/>; anything else is poison at once (G8, F3).</summary>
    protected static FactEnvelope<T> Read<T>(string type, byte[] value) where T : class
    {
        var envelope = JsonSerializer.Deserialize<FactEnvelope<T>>(value, RpgJson.Options)
                       ?? throw new PoisonFactException("the message value is JSON null");
        if (envelope.Type != type)
        {
            throw new PoisonFactException($"the envelope's type {envelope.Type} is not the header's {type}");
        }

        if (envelope.SchemaVersion != 1)
        {
            throw new NotSupportedException($"{type} v{envelope.SchemaVersion} is not a version this consumer reads");
        }

        if (envelope.Payload is null || envelope.PlayerId == Guid.Empty)
        {
            throw new PoisonFactException($"{type} has no payload or player id");
        }

        return envelope;
    }

    /// <summary>A text field the table needs: missing or empty is poison (never a constraint failure retried three times).</summary>
    protected static string Required(string? value, string what) =>
        string.IsNullOrEmpty(value) ? throw new PoisonFactException($"the fact has no {what}") : value;

    protected static DateTime Utc(DateTimeOffset time) => time.UtcDateTime;

    protected static void Add(NpgsqlBatch batch, string sql, params object?[] values)
    {
        var command = new NpgsqlBatchCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        batch.BatchCommands.Add(command);
    }
}

/// <summary>
/// Spec analytics-economy 3.3 (slice 4k): the handler of the group <c>rpg-analytics-economy</c> on <c>economy.facts</c>. Every fact
/// type has its table; the wallet snapshot (<c>wallet_balances</c>) moves only to a higher <c>AccountVersion</c>, gems and dust
/// each with their own (AE4, F2). A <c>GiftSent</c>'s text is read and not kept (AE9). <c>PlayerSessionStarted</c> keeps only the
/// player's display name, newest by occurrence (spec live-dashboard L17; before it, the type was <c>unused</c>).
/// </summary>
public sealed class EconomyFactProjector(NpgsqlDataSource dataSource, AnalyticsMigrations migrations)
    : TableFactProjector(dataSource, migrations)
{
    public const string ParkedTable = "economy_parked_events";

    protected override bool Known(string type) => EconomyFactTypes.All.Contains(type);

    protected override void Project(NpgsqlBatch batch, string type, Guid eventId, byte[] value)
    {
        switch (type)
        {
            case EconomyFactTypes.GemsCredited:
            {
                var fact = Read<GemsCredited>(type, value);
                var credit = fact.Payload;
                Add(batch,
                    """
                    INSERT INTO gem_credits (event_id, player_id, run_id, reason, amount, challenge_id, tier, character_id, cycle_key,
                                             gift_id, occurred_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11) ON CONFLICT DO NOTHING
                    """, eventId, fact.PlayerId, fact.RunId == Guid.Empty ? null : fact.RunId, Required(credit.Reason, "reason"),
                    credit.Amount, credit.ChallengeId, credit.Tier, credit.CharacterId, credit.CycleKey, credit.GiftId,
                    Utc(fact.OccurredAt));
                Gems(batch, fact.PlayerId, credit.BalanceAfter, credit.AccountVersion);
                break;
            }
            case EconomyFactTypes.PackBought:
            {
                var fact = Read<PackBought>(type, value);
                var buy = fact.Payload;
                Add(batch,
                    """
                    INSERT INTO pack_buys (event_id, player_id, pack_id, pack_version, count, price_each, occurred_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT DO NOTHING
                    """, eventId, fact.PlayerId, Required(buy.PackId, "pack id"), buy.PackVersion, buy.Count, buy.PriceEach,
                    Utc(fact.OccurredAt));
                Gems(batch, fact.PlayerId, buy.GemsAfter, buy.AccountVersion);
                break;
            }
            case EconomyFactTypes.PackOpened:
            {
                var fact = Read<PackOpened>(type, value);
                var opened = fact.Payload;
                if (opened.OpeningId == Guid.Empty || opened.Cards is null)
                {
                    throw new PoisonFactException("a PackOpened without its opening id or cards");
                }

                Add(batch,
                    """
                    INSERT INTO pack_openings (opening_id, event_id, player_id, pack_id, pack_version, occurred_at)
                    VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT DO NOTHING
                    """, opened.OpeningId, eventId, fact.PlayerId, Required(opened.PackId, "pack id"), opened.PackVersion,
                    Utc(fact.OccurredAt));
                for (var ordinal = 0; ordinal < opened.Cards.Count; ordinal++)
                {
                    var card = opened.Cards[ordinal] ?? throw new PoisonFactException("a PackOpened with a null card");
                    Add(batch,
                        """
                        INSERT INTO pack_cards (opening_id, ordinal, card_id, rarity, auto_dusted, dust_gained, pity)
                        VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT DO NOTHING
                        """, opened.OpeningId, ordinal, Required(card.CardId, "card id"), Required(card.Rarity, "rarity"),
                        card.AutoDusted, card.DustGained, card.Pity);
                }

                Dust(batch, fact.PlayerId, opened.DustAfter, opened.AccountVersion);
                break;
            }
            case EconomyFactTypes.PackRefunded:
            {
                var fact = Read<PackRefunded>(type, value);
                var refund = fact.Payload;
                Add(batch,
                    """
                    INSERT INTO pack_refunds (event_id, player_id, pack_id, pack_version, count, gems, occurred_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7) ON CONFLICT DO NOTHING
                    """, eventId, fact.PlayerId, Required(refund.PackId, "pack id"), refund.PackVersion, refund.Count, refund.Gems,
                    Utc(fact.OccurredAt));
                break;   // its gems come as their own GemsCredited (reason refund), with the balance
            }
            case EconomyFactTypes.CardDusted:
            {
                var fact = Read<CardDusted>(type, value);
                var dusted = fact.Payload;
                Add(batch,
                    """
                    INSERT INTO card_dusts (event_id, player_id, card_id, rarity, dust, occurred_at)
                    VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT DO NOTHING
                    """, eventId, fact.PlayerId, Required(dusted.CardId, "card id"), Required(dusted.Rarity, "rarity"), dusted.Dust,
                    Utc(fact.OccurredAt));
                Dust(batch, fact.PlayerId, dusted.DustAfter, dusted.AccountVersion);
                break;
            }
            case EconomyFactTypes.CardCrafted:
            {
                var fact = Read<CardCrafted>(type, value);
                var crafted = fact.Payload;
                Add(batch,
                    """
                    INSERT INTO card_crafts (event_id, player_id, card_id, rarity, cost, occurred_at)
                    VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT DO NOTHING
                    """, eventId, fact.PlayerId, Required(crafted.CardId, "card id"), Required(crafted.Rarity, "rarity"),
                    crafted.Cost, Utc(fact.OccurredAt));
                Dust(batch, fact.PlayerId, crafted.DustAfter, crafted.AccountVersion);
                break;
            }
            case EconomyFactTypes.PlayerSessionStarted:
            {
                // Spec live-dashboard L17, 3.3: the newest name by the fact's occurrence time (G6: a late or repeated fact changes
                // nothing); a fact without a name (written before the change, or an account row without one) keeps nothing.
                var fact = Read<PlayerSessionStarted>(type, value);
                if (fact.Payload.DisplayName is { Length: > 0 } name)
                {
                    Add(batch,
                        """
                        INSERT INTO players (player_id, display_name, name_at) VALUES ($1, $2, $3)
                        ON CONFLICT (player_id) DO UPDATE SET display_name = EXCLUDED.display_name, name_at = EXCLUDED.name_at
                        WHERE EXCLUDED.name_at > players.name_at
                        """, fact.PlayerId, name, Utc(fact.OccurredAt));
                }

                break;
            }
            case EconomyFactTypes.GiftSent:
            {
                var fact = Read<GiftSent>(type, value);
                var gift = fact.Payload;
                if (gift.GiftId == Guid.Empty)
                {
                    throw new PoisonFactException("a GiftSent without its gift id");
                }

                // AE9: the gems and the id, never the title, body or sender (the Inbox's mail).
                Add(batch,
                    "INSERT INTO gifts_sent (gift_id, player_id, gems, occurred_at) VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING",
                    gift.GiftId, fact.PlayerId, gift.Gems, Utc(fact.OccurredAt));
                break;
            }
            case EconomyFactTypes.GiftExpired:
            {
                // Spec data-retention DR15: idempotent by the gift's id; counted by the day of expiry.
                var fact = Read<GiftExpired>(type, value);
                var gift = fact.Payload;
                if (gift.GiftId == Guid.Empty)
                {
                    throw new PoisonFactException("a GiftExpired without its gift id");
                }

                Add(batch,
                    """
                    INSERT INTO gifts_expired (gift_id, player_id, gems, sent_at, expired_at) VALUES ($1, $2, $3, $4, $5)
                    ON CONFLICT DO NOTHING
                    """,
                    gift.GiftId, fact.PlayerId, gift.Gems, Utc(gift.SentAt), Utc(gift.ExpiredAt));
                break;
            }
            default:
                throw new NotSupportedException($"no projection for {type}");
        }
    }

    /// <summary>AE4: the gems balance, only to a higher account version than the one it is as of.</summary>
    private static void Gems(NpgsqlBatch batch, Guid player, long balance, long version) => Add(batch,
        """
        INSERT INTO wallet_balances (player_id, gems, gems_version) VALUES ($1, $2, $3)
        ON CONFLICT (player_id) DO UPDATE SET gems = EXCLUDED.gems, gems_version = EXCLUDED.gems_version
        WHERE wallet_balances.gems_version IS NULL OR EXCLUDED.gems_version > wallet_balances.gems_version
        """, player, balance, version);

    /// <summary>AE4: the dust balance, only to a higher account version than the one it is as of.</summary>
    private static void Dust(NpgsqlBatch batch, Guid player, long balance, long version) => Add(batch,
        """
        INSERT INTO wallet_balances (player_id, dust, dust_version) VALUES ($1, $2, $3)
        ON CONFLICT (player_id) DO UPDATE SET dust = EXCLUDED.dust, dust_version = EXCLUDED.dust_version
        WHERE wallet_balances.dust_version IS NULL OR EXCLUDED.dust_version > wallet_balances.dust_version
        """, player, balance, version);
}

/// <summary>
/// Spec analytics-economy 2.2, 3.3 (slice 4k): the handler of the group <c>rpg-analytics-challenges</c> on <c>challenge.facts</c>:
/// each <c>ChallengeCompleted</c> into <c>challenge_completions</c>, unique by event and by (player, challenge, tier, cycle).
/// </summary>
public sealed class ChallengeFactProjector(NpgsqlDataSource dataSource, AnalyticsMigrations migrations)
    : TableFactProjector(dataSource, migrations)
{
    public const string ParkedTable = "challenge_parked_events";

    protected override bool Known(string type) => ChallengeFactTypes.All.Contains(type);

    protected override void Project(NpgsqlBatch batch, string type, Guid eventId, byte[] value)
    {
        var fact = Read<ChallengeCompleted>(type, value);
        var completed = fact.Payload;
        if (completed.Tier < 1 || completed.TierCount < completed.Tier)
        {
            throw new PoisonFactException($"a completion of tier {completed.Tier} of {completed.TierCount}");
        }

        Add(batch,
            """
            INSERT INTO challenge_completions (event_id, player_id, challenge_id, tier, cycle_key, run_id, tier_count, currency, amount,
                                               reward_rule, rule_version, completed_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12) ON CONFLICT DO NOTHING
            """, eventId, fact.PlayerId, Required(completed.ChallengeId, "challenge id"), completed.Tier,
            Required(completed.CycleKey, "cycle key"), fact.RunId == Guid.Empty ? null : fact.RunId, completed.TierCount,
            Required(completed.Currency, "currency"), completed.Amount, Required(completed.RewardRule, "reward rule"),
            completed.RuleVersion, Utc(completed.CompletedAt));
    }
}
