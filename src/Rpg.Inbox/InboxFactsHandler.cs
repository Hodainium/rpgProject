using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Inbox;
using Rpg.Contracts.Serialization;

namespace Rpg.Inbox;

/// <summary>What became of one fact (the <c>result</c> label of <c>rpg_inbox_facts_total</c>, spec player-inbox 5).</summary>
public static class InboxResults
{
    public const string Prompt = "prompt";
    public const string Mail = "mail";
    public const string Claimed = "claimed";
    public const string Duplicate = FactResults.Duplicate;
    public const string BeforeCutover = "before_cutover";
    public const string Ignored = FactResults.Ignored;

    /// <summary>Spec data-retention DR15: a <c>GiftSent</c> older than <c>Inbox:MailExpiry</c> (a late redrive) makes no mail.</summary>
    public const string Expired = "expired";

    /// <summary>The results that made or changed something a player sees (their delay is <c>rpg_inbox_fact_delay_seconds</c>).</summary>
    public static bool Visible(string result) => result is Prompt or Mail or Claimed;
}

/// <summary>
/// Spec player-inbox 2.1 (slice 4e): the group <c>rpg-inbox-economy</c> on <c>economy.facts</c>, run by the shared
/// <see cref="FactConsumerHost{THandler}"/>. One transaction per batch with <c>inbox_processed_events</c> (F1: a fact delivered twice
/// makes one prompt or mail). The mapping (2.1's table):
/// <list type="bullet">
/// <item><c>GemsCredited</c>, reason <c>completion_mark</c>: a <b>prompt</b>, one per (battle, challenge, character), never
/// changed afterwards but by its acknowledgement (I7, spec read-optimization RS24).</item>
/// <item><c>GemsCredited</c>, reason <c>gift_claim</c>: the mail with that gift is <b>claimed</b> (and read); remembered in
/// <c>inbox_gift_claims</c> for a mail that has not arrived yet (F14).</item>
/// <item><c>GiftSent</c>: <b>mail</b> with the gift, unread and unclaimed (or claimed, after a redrive, F14); then the cap (I12).</item>
/// <item><c>ChallengeCompleted</c> (spec challenges 2.5, slice 4j, in the group <c>rpg-inbox-challenges</c> on <c>challenge.facts</c>):
/// a <b>prompt</b> per completed tier, source key <c>challenge:{eventId}</c>, with its tier, tier count, weekly (an ISO week cycle
/// key), daily (a day cycle key, spec daily-challenges DC8) and gems.</item>
/// <item>Any other reason or type: <c>ignored</c>, nothing written.</item>
/// </list>
/// Both groups run this handling (each consumer is its own subclass, <see cref="InboxChallengeFactsHandler"/>) and park into the one
/// <c>inbox_parked_events</c>, so the redrive handles a row whichever group parked it.
/// A completion mark that occurred before <c>inbox_cutover</c> makes nothing (I8, F13): the history since 4h is no prompt. Gift facts
/// are never skipped by the cutover (review: a gift sent before the Inbox's first migration, or before its database was rebuilt,
/// would lose its only way to the player, and its gems would stay held); there are none before 4e. An unreadable fact throws
/// (parked by the host).
/// </summary>
public partial class InboxFactsHandler(NpgsqlDataSource dataSource, InboxMigrations migrations, IOptions<InboxOptions> options,
    InboxMetrics metrics, TimeProvider clock) : IFactHandler
{
    /// <summary>Spec data-retention DR6: the table of both groups' watermarks.</summary>
    public const string OffsetsTable = "inbox_consumer_offsets";

    /// <summary>Tests: runs between the commit and the return, where the consumer could die before its offset commit (F2).</summary>
    public Func<Task>? AfterCommitHook { get; set; }

    /// <summary>An ISO week cycle key (<c>2026-W49</c>, with a reset's <c>.r1</c> / <c>.p2</c> after it): "WEEKLY COMPLETED!" (I6).</summary>
    public static bool IsWeekly(string? cycleKey) => cycleKey is not null && WeeklyKey().IsMatch(cycleKey);

    [GeneratedRegex(@"^\d{4}-W\d{2}(\.|$)", RegexOptions.CultureInvariant)]
    private static partial Regex WeeklyKey();

    /// <summary>Spec daily-challenges 3.5: a UTC day cycle key (<c>2026-12-13</c>): "DAILY COMPLETED!". Never true with <see cref="IsWeekly"/>.</summary>
    public static bool IsDaily(string? cycleKey) => cycleKey is not null && DailyKey().IsMatch(cycleKey);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DailyKey();

    public Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct) =>
        HandleBatchAsync(batch, NoFactWatermark.Instance, ct);

    public async Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var results = new List<string>(batch.Count);
        var changes = new InboxChanges();
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            // Spec data-retention DR6: a fact at or below the group's watermark was applied before.
            var gate = await watermark.BeginAsync(connection, transaction, batch, ct);
            var cutover = await CutoverAsync(connection, transaction, ct);
            foreach (var message in batch)
            {
                results.Add(gate.Applied(message)
                    ? InboxResults.Duplicate
                    : await HandleInAsync(connection, transaction, message, cutover, changes, ct));
            }

            await gate.AdvanceAsync(ct);
            await InboxCounts.RecountAsync(connection, transaction, changes.Players, ct);   // last: every row is written
            await transaction.CommitAsync(ct);
        }

        metrics.MailDeleted(changes.Capped);   // the cap's deletions, counted once they are committed

        if (AfterCommitHook is { } hook)
        {
            await hook();
        }

        var now = clock.GetUtcNow();
        for (var i = 0; i < batch.Count; i++)
        {
            if (InboxResults.Visible(results[i]) && batch[i].OccurredAt is { } occurred)
            {
                metrics.FactDelay(now - occurred);
            }
        }

        return results;
    }

    public async Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        // The redrive: the fact's age is how long it was parked, not a delay to the player, so it records none.
        var cutover = await CutoverAsync(connection, transaction, ct);
        var changes = new InboxChanges();
        var result = await HandleInAsync(connection, transaction, message, cutover, changes, ct);
        await InboxCounts.RecountAsync(connection, transaction, changes.Players, ct);
        return new FactHandled(result, (_, _) =>
        {
            metrics.MailDeleted(changes.Capped);
            return Task.CompletedTask;
        });
    }

    private static async Task<DateTimeOffset> CutoverAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT enabled_at FROM inbox_cutover WHERE id = 1", connection, transaction);
        return await command.ExecuteScalarAsync(ct) is DateTime at
            ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc))
            : DateTimeOffset.MinValue;
    }

    /// <summary>One fact inside the caller's transaction; the result is an <see cref="InboxResults"/> value.</summary>
    /// <param name="changes">Adds what changed; the caller counts its players again before the commit.</param>
    public async Task<string> HandleInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        DateTimeOffset cutover, InboxChanges changes, CancellationToken ct)
    {
        var type = message.Type ?? throw new PoisonFactException("the fact-type header is missing");
        if (type is not (EconomyFactTypes.GemsCredited or EconomyFactTypes.GiftSent or ChallengeFactTypes.ChallengeCompleted))
        {
            return InboxResults.Ignored;   // another economy fact, or a newer producer's type: read what it knows
        }

        var eventId = message.MessageId ?? throw new PoisonFactException("the message-id header is missing or not a uuid");
        if (type == ChallengeFactTypes.ChallengeCompleted)
        {
            return await ChallengeCompletedAsync(connection, transaction, eventId, Read<ChallengeCompleted>(message, type), message,
                cutover, changes, ct);
        }

        return type == EconomyFactTypes.GiftSent
            ? await GiftSentAsync(connection, transaction, eventId, Read<GiftSent>(message, type), message, changes, ct)
            : await GemsCreditedAsync(connection, transaction, eventId, Read<GemsCredited>(message, type), message, cutover, changes, ct);
    }

    private static FactEnvelope<T> Read<T>(FactMessage message, string type) where T : class
    {
        var envelope = JsonSerializer.Deserialize<FactEnvelope<T>>(message.Value, RpgJson.Options)
                       ?? throw new PoisonFactException("the envelope is null");
        if (envelope.Type != type || envelope.SchemaVersion != 1)
        {
            // A version this consumer does not read is parked, never acted on from fields that happen to bind (as Economy).
            throw new NotSupportedException($"{envelope.Type} v{envelope.SchemaVersion} is not a version this consumer reads");
        }

        if (envelope.PlayerId == Guid.Empty || envelope.Payload is null)
        {
            throw new PoisonFactException("the envelope has no player or no payload");
        }

        return envelope;
    }

    /// <summary>
    /// Duplicate (the event was handled before): nothing to do; otherwise the event is recorded as processed. Called only for a fact
    /// that is handled, so the history before the cutover leaves no rows.
    /// </summary>
    /// <param name="group">The group whose fact this is (by its topic, so a redrive through either handler names it right).</param>
    private static async Task<string?> DuplicateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId,
        CancellationToken ct, string group = InboxConsumers.EconomyGroup)
    {
        await using var processed = new NpgsqlCommand(
            "INSERT INTO inbox_processed_events (event_id, group_name) VALUES ($1, $2) ON CONFLICT (event_id) DO NOTHING",
            connection, transaction);
        processed.Parameters.Add(new NpgsqlParameter { Value = eventId });
        processed.Parameters.Add(new NpgsqlParameter { Value = group });
        return await processed.ExecuteNonQueryAsync(ct) == 0 ? InboxResults.Duplicate : null;
    }

    private static DateTimeOffset OccurredAt<T>(FactMessage message, FactEnvelope<T> envelope) =>
        (message.OccurredAt ?? envelope.OccurredAt).ToUniversalTime();

    private async Task<string> GemsCreditedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId,
        FactEnvelope<GemsCredited> envelope, FactMessage message, DateTimeOffset cutover, InboxChanges changes, CancellationToken ct)
    {
        var credit = envelope.Payload;
        if (credit.Reason is not (GemsCreditedReasons.CompletionMark or GemsCreditedReasons.GiftClaim))
        {
            return InboxResults.Ignored;   // refund, admin_grant, challenge_grant (4j's prompt comes from ChallengeCompleted)
        }

        var occurred = OccurredAt(message, envelope);
        if (credit.Reason == GemsCreditedReasons.GiftClaim)
        {
            var giftId = credit.GiftId is { } id && id != Guid.Empty
                ? id
                : throw new PoisonFactException("a gift_claim credit without its giftId");
            if (await DuplicateAsync(connection, transaction, eventId, ct) is { } skipped)
            {
                return skipped;
            }

            var marked = await ExecAsync(connection, transaction,
                """
                UPDATE inbox_mail SET claimed_at = $3, read_at = COALESCE(read_at, $3)
                WHERE player_id = $1 AND gift_id = $2 AND claimed_at IS NULL
                """, ct, envelope.PlayerId, giftId, occurred);
            if (marked == 0)
            {
                // F14: no mail to mark yet (its GiftSent parked, redriven later): remembered, so the mail arrives claimed. Only then,
                // so the table holds the rare out-of-order claims, not every claim (review round 3).
                await ExecAsync(connection, transaction,
                    "INSERT INTO inbox_gift_claims (gift_id, claimed_at) VALUES ($1, $2) ON CONFLICT (gift_id) DO NOTHING", ct,
                    giftId, occurred);
            }
            else
            {
                changes.Players.Add(envelope.PlayerId);
            }

            return InboxResults.Claimed;
        }

        if (occurred < cutover)
        {
            return InboxResults.BeforeCutover;   // I8: checked before the fields, so an old odd mark is skipped, never parked
        }

        if (string.IsNullOrEmpty(credit.ChallengeId) || string.IsNullOrEmpty(credit.BattleId) || string.IsNullOrEmpty(credit.CharacterId)
            || credit.Amount < 0)
        {
            throw new PoisonFactException("a completion mark without its challenge, battle or character, or a negative amount");
        }

        if (await DuplicateAsync(connection, transaction, eventId, ct) is { } skip)
        {
            return skip;
        }

        // I7 (spec read-optimization RS24): one prompt per character, never added up. Economy pays one mark per character per battle
        // and challenge, so the key names all three, and a repeated mark changes nothing, whether or not inbox_processed_events
        // still remembers the fact (F26). `characters` holds the one character (more only in prompts from before RS24).
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO inbox_prompts (player_id, kind, challenge_id, weekly, gems, source_key, created_at, characters)
            VALUES ($1, $2, $3, $4, $5, $6, $7, ARRAY[$8])
            ON CONFLICT (player_id, source_key) DO NOTHING
            """, connection, transaction);
        foreach (var value in new object[] { envelope.PlayerId, InboxPromptKinds.ChallengeReward, credit.ChallengeId,
                     IsWeekly(credit.CycleKey), credit.Amount, $"mark:{credit.BattleId}:{credit.ChallengeId}:{credit.CharacterId}",
                     occurred, credit.CharacterId })
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        if (await insert.ExecuteNonQueryAsync(ct) == 0)
        {
            return InboxResults.Duplicate;
        }

        changes.Players.Add(envelope.PlayerId);
        return InboxResults.Prompt;
    }

    /// <summary>
    /// Spec challenges 2.5: a completed tier is one prompt (its gems are already granted by Economy, whose <c>challenge_grant</c> credit
    /// is ignored above). Idempotent by its own key, <c>challenge:{eventId}</c>, whatever <c>inbox_processed_events</c> remembers.
    /// </summary>
    private async Task<string> ChallengeCompletedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId,
        FactEnvelope<ChallengeCompleted> envelope, FactMessage message, DateTimeOffset cutover, InboxChanges changes,
        CancellationToken ct)
    {
        var completed = envelope.Payload;
        var occurred = OccurredAt(message, envelope);
        if (occurred < cutover)
        {
            return InboxResults.BeforeCutover;
        }

        if (string.IsNullOrEmpty(completed.ChallengeId) || completed.Tier < 1 || completed.TierCount < completed.Tier
            || string.IsNullOrEmpty(completed.CycleKey) || completed.Amount < 0)
        {
            throw new PoisonFactException("a completion without its challenge, tier or cycle, or a negative amount");
        }

        if (await DuplicateAsync(connection, transaction, eventId, ct, InboxConsumers.ChallengesGroup) is { } skipped)
        {
            return skipped;
        }

        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO inbox_prompts (player_id, kind, challenge_id, tier, tier_count, weekly, gems, source_key, created_at, daily)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            ON CONFLICT (player_id, source_key) DO NOTHING
            """, connection, transaction);
        foreach (var value in new object[] { envelope.PlayerId, InboxPromptKinds.ChallengeReward, completed.ChallengeId, completed.Tier,
                     completed.TierCount, IsWeekly(completed.CycleKey), completed.Amount, $"challenge:{eventId:D}", occurred,
                     IsDaily(completed.CycleKey) })
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        if (await insert.ExecuteNonQueryAsync(ct) == 0)
        {
            return InboxResults.Duplicate;
        }

        changes.Players.Add(envelope.PlayerId);
        return InboxResults.Prompt;
    }

    private async Task<string> GiftSentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId,
        FactEnvelope<GiftSent> envelope, FactMessage message, InboxChanges changes, CancellationToken ct)
    {
        var gift = envelope.Payload;
        if (gift.GiftId == Guid.Empty || gift.Gems < 0 || gift.Title is null || gift.Body is null || gift.Sender is null)
        {
            throw new PoisonFactException("a gift without its id, text or sender, or a negative amount");
        }

        var occurred = OccurredAt(message, envelope);
        if (occurred <= clock.GetUtcNow() - options.Value.MailExpiry)
        {
            // Spec data-retention DR15: its mail would already be expired (and deleted for good), and Economy refuses its claim: a
            // late redrive never brings it back.
            return InboxResults.Expired;
        }

        if (await DuplicateAsync(connection, transaction, eventId, ct) is { } skipped)
        {
            return skipped;
        }

        // F14: its claim may have come first (only after a redrive of this fact): then the mail is inserted claimed (and read).
        await using (var insert = new NpgsqlCommand(
                         """
                         INSERT INTO inbox_mail (player_id, kind, sender, title, body, gems, gift_id, source_key, created_at, read_at, claimed_at)
                         SELECT $1, $2, $3, $4, $5, $6, $7, $8, $9, c.claimed_at, c.claimed_at
                         FROM (SELECT 1) AS one LEFT JOIN inbox_gift_claims c ON c.gift_id = $7
                         ON CONFLICT DO NOTHING
                         """, connection, transaction))
        {
            foreach (var value in new object[] { envelope.PlayerId, InboxMailKinds.Gift, gift.Sender, gift.Title, gift.Body, gift.Gems,
                         gift.GiftId, $"gift:{gift.GiftId:D}", occurred })
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            if (await insert.ExecuteNonQueryAsync(ct) == 0)
            {
                return InboxResults.Duplicate;   // its mail is there already (or was deleted): nothing new, no cap to apply
            }
        }

        var deleted = await InboxStore.ApplyCapAsync(connection, transaction, envelope.PlayerId, options.Value.MaxMail, occurred, ct);
        changes.Capped += deleted;
        changes.Players.Add(envelope.PlayerId);
        return InboxResults.Mail;
    }

    private static async Task<int> ExecAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct,
        params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>
/// Spec challenges 2.5 (slice 4j): the same handling, hosted in the group <c>rpg-inbox-challenges</c> on <c>challenge.facts</c> (a
/// consumer of its own, so its offsets and lag are apart from the economy group's).
/// </summary>
public sealed class InboxChallengeFactsHandler(NpgsqlDataSource dataSource, InboxMigrations migrations, IOptions<InboxOptions> options,
    InboxMetrics metrics, TimeProvider clock) : InboxFactsHandler(dataSource, migrations, options, metrics, clock);
