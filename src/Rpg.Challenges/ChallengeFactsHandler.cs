using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Hosting.Outbox;
using Rpg.Verification;

namespace Rpg.Challenges;

/// <summary>What became of one fact (the <c>result</c> label of <c>rpg_challenge_facts_total</c>, spec challenges 5).</summary>
public static class ChallengeResults
{
    public const string Counted = "counted";
    public const string Duplicate = FactResults.Duplicate;
    public const string BeforeCutover = "before_cutover";
    public const string NoMatch = "no_match";

    /// <summary>Spec data-retention DR7: every counter the fact would change belongs to a daily or weekly cycle closed already.</summary>
    public const string Late = "late";
}

/// <summary>
/// No catalog is seeded or PUT yet. A <see cref="TimeoutException"/>, so the shared host treats it as a dependency down: it pauses
/// and retries with backoff, never parks, never commits the offset. The facts wait on run.verified and count against the first
/// version once it exists (a fact before the first version counts against it, as <see cref="ChallengeStore"/> decides).
/// </summary>
public sealed class CatalogMissingException()
    : TimeoutException("No challenge catalog yet: the facts wait on run.verified until one is seeded or PUT.");

/// <summary>A completed tier, for the metrics after the commit.</summary>
public sealed record CompletedTier(string Tab, string Cycle, bool Paid);

/// <summary>
/// Spec challenges 2.2 (slice 4j): the group <c>rpg-challenges</c> on <c>run.verified</c>, run by the shared
/// <see cref="FactConsumerHost{THandler}"/>. One transaction per batch in Challenges' database:
/// <list type="bullet">
/// <item>a fact of a run started before <c>challenge_cutover</c> counts nothing (J10, F13); a <c>RunRejected</c> counts nothing (J1);</item>
/// <item><c>challenge_processed_events</c> drops a fact handled before (F1, F2);</item>
/// <item>the matcher turns the fact into counter changes against the catalog and week in force at its deciding time (J7, F14, F15);</item>
/// <item>each counter only adds or keeps a max (F6); every tier crossed completes once per cycle (the completion's unique key, F5,
/// F7) and, when its reward rule pays above 0, writes <c>ChallengeCompleted</c> to <c>challenge_outbox</c> in the same transaction
/// (J12, F16).</item>
/// </list>
/// Every <c>ActionVerified</c> counts, also in a run rejected later (J1, F27). An unreadable fact throws (parked by the host).
/// Spec data-retention: a fact at or below the group's watermark is a duplicate (DR6); a counter of a daily or weekly cycle that has
/// closed is never written again (DR7, hard close: <c>late</c>), as the closed_cycles rule deletes those counters at the close.
/// </summary>
public sealed class ChallengeFactsHandler(NpgsqlDataSource dataSource, ChallengeMigrations migrations, ChallengeStore store,
    ChallengeMetrics metrics, IOptions<ChallengeOptions> options, IHostEnvironment environment, TimeProvider clock,
    ILogger<ChallengeFactsHandler> logger) : IFactHandler
{
    public const string OutboxTable = "challenge_outbox";

    /// <summary>Spec data-retention DR6: the group's watermark table.</summary>
    public const string OffsetsTable = "challenge_consumer_offsets";
    public const int SchemaVersion = 1;

    /// <summary>Tests: runs between the commit and the return, where the consumer could die before its offset commit (F2).</summary>
    public Func<Task>? AfterCommitHook { get; set; }

    /// <summary>The Development clock offset (as 4d's <c>Settlement:CycleClockOffset</c>); zero anywhere else.</summary>
    public TimeSpan ClockOffset => environment.IsDevelopment() ? options.Value.CycleClockOffset : TimeSpan.Zero;

    /// <summary>The event id of a completion: one per player, challenge tier and cycle (spec 3.2).</summary>
    public static Guid CompletionId(Guid playerId, string challengeId, int tier, string cycleKey) =>
        FactIds.Of($"challenge:{playerId:D}:{challengeId}/t{tier}:{cycleKey}");

    /// <summary>What one fact did, for the metrics after the commit.</summary>
    private sealed record Handled(string Result, IReadOnlyList<Increment> Increments, IReadOnlyList<CompletedTier> Completed);

    /// <summary>The reference data of one batch, read once.</summary>
    private sealed class BatchContext
    {
        public DateTimeOffset Cutover { get; init; }
        public Func<DateTimeOffset, CatalogVersion>? Catalogs { get; init; }
        public required Dictionary<string, List<RewardRuleVersion>> Rules { get; init; }
        public Dictionary<(int, string, string), WeekContext> Weeks { get; } = [];
    }

    public Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct) =>
        HandleBatchAsync(batch, NoFactWatermark.Instance, ct);

    public async Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var handled = new List<Handled>(batch.Count);
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            var gate = await watermark.BeginAsync(connection, transaction, batch, ct);
            var context = await ContextAsync(connection, transaction, ct);
            foreach (var message in batch)
            {
                handled.Add(gate.Applied(message)
                    ? new Handled(ChallengeResults.Duplicate, [], [])
                    : await HandleInAsync(connection, transaction, context, message, ct));
            }

            await gate.AdvanceAsync(ct);
            await transaction.CommitAsync(ct);
        }

        if (AfterCommitHook is { } hook)
        {
            await hook();
        }

        AfterCommit(handled, batch);
        return [.. handled.Select(h => h.Result)];
    }

    public async Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var context = await ContextAsync(connection, transaction, ct);
        var handled = await HandleInAsync(connection, transaction, context, message, ct);
        // The redrive: the fact's age is how long it was parked, not a counting delay, so it records none.
        return new FactHandled(handled.Result, (_, _) =>
        {
            AfterCommit([handled], null);
            return Task.CompletedTask;
        });
    }

    private async Task<BatchContext> ContextAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        DateTimeOffset cutover;
        await using (var select = new NpgsqlCommand("SELECT enabled_at FROM challenge_cutover WHERE id = 1", connection, transaction))
        {
            cutover = await select.ExecuteScalarAsync(ct) is DateTime at
                ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc))
                : DateTimeOffset.MaxValue;   // no row: count nothing rather than every fact since 4b
        }

        return new BatchContext
        {
            Cutover = cutover,
            Catalogs = await store.CatalogsAsync(connection, transaction, ct),
            Rules = await ChallengeStore.RewardRulesAsync(connection, transaction, ct),
        };
    }

    private void AfterCommit(IReadOnlyList<Handled> handled, IReadOnlyList<FactMessage>? batch)
    {
        var now = clock.GetUtcNow();
        for (var i = 0; i < handled.Count; i++)
        {
            foreach (var increment in handled[i].Increments)
            {
                metrics.Increment(increment.Entry.Criterion.Type);
            }

            foreach (var completed in handled[i].Completed)
            {
                metrics.Completion(completed.Tab, completed.Cycle, completed.Paid);
            }

            if (batch is not null && handled[i].Result == ChallengeResults.Counted && batch[i].OccurredAt is { } occurred)
            {
                metrics.FactDelay(now - occurred);
            }
        }
    }

    private static FactEnvelope<T> Read<T>(FactMessage message, string type) where T : class
    {
        var envelope = JsonSerializer.Deserialize<FactEnvelope<T>>(message.Value, RpgJson.Options)
                       ?? throw new PoisonFactException("the envelope is null");
        if (envelope.Type != type || envelope.SchemaVersion != 1)
        {
            // A version this consumer does not read is parked, never counted from fields that happen to bind (as Economy).
            throw new NotSupportedException($"{envelope.Type} v{envelope.SchemaVersion} is not a version this consumer reads");
        }

        if (envelope.PlayerId == Guid.Empty || envelope.RunId == Guid.Empty || envelope.Payload is null)
        {
            throw new PoisonFactException("the envelope has no player, run or payload");
        }

        return envelope;
    }

    private async Task<Handled> HandleInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BatchContext context,
        FactMessage message, CancellationToken ct)
    {
        var type = message.Type ?? throw new PoisonFactException("the fact-type header is missing");
        if (type is not (FactTypes.ActionVerified or FactTypes.RunVerified))
        {
            // RunRejected counts nothing (J1: its verified prefix was counted from its ActionVerified facts); a newer producer's
            // type: read what it knows.
            return new Handled(ChallengeResults.NoMatch, [], []);
        }

        var eventId = message.MessageId ?? throw new PoisonFactException("the message-id header is missing or not a uuid");
        Guid playerId, runId;
        DateTimeOffset startedAt, decidedAt;
        Func<CatalogVersion, WeekContext, IReadOnlyList<Increment>> match;
        bool pre4j;
        if (type == FactTypes.ActionVerified)
        {
            var envelope = Read<ActionVerified>(message, type);
            (playerId, runId) = (envelope.PlayerId, envelope.RunId);
            var fact = envelope.Payload;
            // A fact from a Runs build before 4j carries no start: its own time decides history (older than the cutover); a newer
            // one means Runs was deployed after Challenges (user 2026-12-09: Runs deploys first), parked below, never half-counted.
            (startedAt, decidedAt) = (fact.RunStartedAt ?? message.OccurredAt ?? envelope.OccurredAt, fact.ReceivedAt);
            pre4j = fact.RunStartedAt is null;
            match = (catalog, week) => CriterionMatcher.Match(catalog, week, fact);
        }
        else
        {
            var envelope = Read<RunVerified>(message, type);
            (playerId, runId) = (envelope.PlayerId, envelope.RunId);
            var fact = envelope.Payload;
            (startedAt, decidedAt) = (fact.StartedAt, fact.EndedAt ?? fact.VerifiedAt);
            // The two fields a 4j Runs always writes (EndedAt may be null in its row, so it is no sign: VerifiedAt stands in).
            pre4j = fact.RunStructureId is null || fact.Chapters is null;
            match = (catalog, week) => CriterionMatcher.Match(catalog, week, fact);
        }

        if (startedAt < context.Cutover)
        {
            return new Handled(ChallengeResults.BeforeCutover, [], []);   // J10, F13: checked first, so history leaves no rows
        }

        if (pre4j)
        {
            // Deploy order (user 2026-12-09): Runs before Challenges, so every run after the cutover carries the 4j fields. One
            // without them is a wrong-order deploy: parked (ChallengesParked fires), never counted without its filters. A redrive
            // replays the same fact, so the operator deletes these rows (runbook in the spec).
            throw new PoisonFactException($"a {type} after the cutover without the 4j fields: Runs was deployed after Challenges");
        }

        if (context.Catalogs is not { } catalogs)
        {
            // Review: never marked processed without a catalog, or the facts read before the first seed or PUT would be lost.
            throw new CatalogMissingException();
        }

        await using (var processed = new NpgsqlCommand(
                         "INSERT INTO challenge_processed_events (event_id) VALUES ($1) ON CONFLICT (event_id) DO NOTHING",
                         connection, transaction))
        {
            processed.Parameters.Add(new NpgsqlParameter { Value = eventId });
            if (await processed.ExecuteNonQueryAsync(ct) == 0)
            {
                return new Handled(ChallengeResults.Duplicate, [], []);
            }
        }

        var at = decidedAt + ClockOffset;
        var catalog = catalogs(at);
        var cycles = (catalog.Version, ChallengeWeeks.WeekKey(at), ChallengeWeeks.DayKey(at));
        if (!context.Weeks.TryGetValue(cycles, out var week))
        {
            context.Weeks[cycles] = week = await store.WeekAsync(connection, transaction, catalog, at, ct);
        }

        var increments = match(catalog, week);
        if (increments.Count == 0)
        {
            return new Handled(ChallengeResults.NoMatch, [], []);
        }

        // DR7, hard close: a daily or weekly cycle that has closed (by the cycle clock, as the closed_cycles rule) takes no more
        // counts and pays no tier; its counters are deleted at the close. Accepted cost: a fact uploaded before the close and
        // verified after it does not count for that cycle. The once cycle never closes.
        var now = clock.GetUtcNow();
        var open = increments.Where(i => ChallengeWeeks.CycleEndsAt(i.Entry.Cycle, at) > now + ClockOffset).ToList();
        if (open.Count == 0)
        {
            return new Handled(ChallengeResults.Late, [], []);
        }

        increments = open;
        var completed = new List<CompletedTier>();
        foreach (var increment in increments)
        {
            var entry = increment.Entry;
            var cycleKey = ChallengeWeeks.CycleKey(entry.Cycle, at);
            var (_, after) = await ApplyAsync(connection, transaction, playerId, entry.Id, cycleKey, increment, now, ct);
            // Every tier reached, not only the ones this fact crossed (review): a catalog version that lowers or adds a threshold
            // under the counter completes it on the next increment, as the read already shows it done. A tier completed before
            // is a no-op (its unique key), so nothing pays twice.
            foreach (var tier in CriterionMatcher.Crossed(entry.Tiers, 0, after))
            {
                if (await CompleteAsync(connection, transaction, context, playerId, runId, eventId, entry, tier, cycleKey, at, now, ct)
                    is { } paid)
                {
                    completed.Add(new CompletedTier(entry.Tab, entry.Cycle, paid));
                }
            }
        }

        return new Handled(ChallengeResults.Counted, increments, completed);
    }

    /// <summary>The counter's change (add, or keep the max), returning its value before and after under the row's lock.</summary>
    private static async Task<(long Before, long After)> ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid playerId, string challengeId, string cycleKey, Increment increment, DateTimeOffset now, CancellationToken ct)
    {
        await using var upsert = new NpgsqlCommand(
            """
            WITH prev AS (
              SELECT value FROM challenge_progress WHERE player_id = $1 AND challenge_id = $2 AND cycle_key = $3 FOR UPDATE),
            up AS (
              INSERT INTO challenge_progress (player_id, challenge_id, cycle_key, value, updated_at) VALUES ($1, $2, $3, $4, $5)
              ON CONFLICT (player_id, challenge_id, cycle_key) DO UPDATE
                SET value = CASE WHEN $6 THEN GREATEST(challenge_progress.value, EXCLUDED.value)
                                 ELSE challenge_progress.value + EXCLUDED.value END,
                    updated_at = EXCLUDED.updated_at
              RETURNING value)
            SELECT COALESCE((SELECT value FROM prev), 0), (SELECT value FROM up)
            """, connection, transaction);
        foreach (var value in new object[] { playerId, challengeId, cycleKey, increment.Amount, now.ToUniversalTime(),
                     increment.Op == CounterOp.Max })
        {
            upsert.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await using var reader = await upsert.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>
    /// A tier completed: its row (the unique key keeps it once per cycle, F5) and, when its rule pays, its fact. Returns whether it
    /// paid, or null when the tier was completed before.
    /// </summary>
    private async Task<bool?> CompleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, BatchContext context,
        Guid playerId, Guid runId, Guid sourceEventId, ChallengeEntry entry, int tier, string cycleKey, DateTimeOffset at,
        DateTimeOffset now, CancellationToken ct)
    {
        var rule = ChallengeStore.RuleAt(context.Rules, entry.RewardRule, at);
        if (rule is null)
        {
            // The catalog PUT checks every rule exists and rules are never deleted: only a hand-edited database gets here.
            logger.LogError("Challenge {Challenge}: reward rule {Rule} does not exist; tier {Tier} completes unpaid", entry.Id,
                entry.RewardRule, tier);
        }

        var (currency, amount, version) = rule is null ? (ChallengeValidator.Gems, 0, 0) : (rule.Currency, rule.Amount, rule.Version);
        var id = CompletionId(playerId, entry.Id, tier, cycleKey);
        await using (var insert = new NpgsqlCommand(
                         """
                         INSERT INTO challenge_completions (id, player_id, challenge_id, tier, cycle_key, reward_rule, rule_version,
                           currency, amount, run_id, source_event_id, completed_at, recorded_at)
                         VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
                         ON CONFLICT DO NOTHING
                         """, connection, transaction))
        {
            foreach (var value in new object[] { id, playerId, entry.Id, tier, cycleKey, entry.RewardRule, version, currency, amount,
                         runId, sourceEventId, at.ToUniversalTime(), now.ToUniversalTime() })
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = value });
            }

            if (await insert.ExecuteNonQueryAsync(ct) == 0)
            {
                return null;
            }
        }

        if (amount <= 0)
        {
            return false;   // F16: a retired rule completes the tier and publishes nothing, so no grant and no prompt
        }

        var completed = new ChallengeCompleted(entry.Id, tier, entry.Tiers.Count, cycleKey, currency, amount, entry.RewardRule, version,
            at);
        var envelope = new FactEnvelope<ChallengeCompleted>(id, ChallengeFactTypes.ChallengeCompleted, SchemaVersion, now, playerId,
            runId, completed);
        await OutboxWriter.InsertAsync(connection, transaction,
            new OutboxMessage(id, OutboxDestination.Kafka, ChallengeFactTopics.ChallengeFacts, playerId.ToString("D"),
                ChallengeFactTypes.ChallengeCompleted, JsonSerializer.Serialize(envelope, RpgJson.Options)),
            ct, skipIfExists: true, table: OutboxTable);
        return true;
    }
}
