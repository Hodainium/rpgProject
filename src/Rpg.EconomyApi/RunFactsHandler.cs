using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Economy;

namespace Rpg.EconomyApi;

/// <summary>What one fact did: the consumer result, the <c>rpg_economy_payouts_total</c> label (null: not a payout) and the grants.</summary>
public sealed record PayoutResult(string ConsumerResult, string? Payout = null, Guid PlayerId = default,
    SettlementSummary? Settlement = null, DateTimeOffset? OccurredAt = null, (string Type, string Result)? LockFact = null)
{
    public int Gems => Settlement?.Grants.Sum(g => g.Gems) ?? 0;
}

/// <summary>
/// Economy's handling of the run facts (spec economy-split 2.2), run by two shared <see cref="FactConsumerHost{THandler}"/>s:
/// this type in the group <c>rpg-economy-runs</c> on <c>run.verified</c> (the payouts, paused with settlement), and
/// <see cref="RunLockFactsHandler"/> in <c>rpg-economy-locks</c> on <c>run.facts</c> (the run locks, never paused: a paused payout
/// must not keep an ended run's cards locked). Both handle every type, so a redrive from the shared parked table is right
/// whichever consumer parked the fact:
/// <list type="bullet">
/// <item><b>Payouts (E3):</b> a battle's <c>ActionVerified</c> with <c>Outcome = Victory</c> and <c>Facts</c> pays each challenge it
/// reached to each party character, once per cycle, in one transaction with <c>economy_processed_events</c> (F3: a fact delivered
/// twice is skipped; even without that the completion mark and the ledger key pay once). The cycle is decided at the battle's
/// receipt (<c>ReceivedAt</c>), so a replayed fact computes the same key (F5). A rolled-back battle never reaches
/// <c>run.verified</c>, so nothing is voided.</item>
/// <item><b>Run locks (E8):</b> <c>RunStarted</c> confirms the player's lock (<c>started_seen_at</c>: no orphan check needed);
/// <c>RunEnded</c> releases it, only when the run id matches (a late fact of an older run never opens a newer run's lock, F14).
/// Both are idempotent updates.</item>
/// </list>
/// Other types are <c>unused</c>; a type this consumer does not know is <c>ignored</c>.
/// </summary>
public class RunFactsHandler(NpgsqlDataSource dataSource, EconomyMigrations migrations, EconomyMetrics metrics,
    WalletCache wallets, IOptions<SettlementOptions> settlement, TimeProvider clock) : IFactHandler
{
    /// <summary>Spec data-retention DR6: the table of every Economy consumer group's watermark.</summary>
    public const string OffsetsTable = "economy_consumer_offsets";

    /// <summary>The payout consumer group (spec economy-split 3.7); the one the API's PR 3 consumer used.</summary>
    public const string Group = EconomyRunFacts.Group;

    /// <summary>The run-lock consumer group on <c>run.facts</c> (built in 4a: kept apart so pausing payouts never holds a lock).</summary>
    public const string LockGroup = "rpg-economy-locks";

    /// <summary>Tests: runs between the commit and the return, where the consumer could die before its offset commit (F4).</summary>
    public Func<Task>? AfterCommitHook { get; set; }

    public Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct) =>
        HandleBatchAsync(batch, NoFactWatermark.Instance, ct);

    public async Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var handled = new List<PayoutResult>(batch.Count);
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            // DR6: a fact at or below the group's watermark was applied before, whatever economy_processed_events still remembers.
            var gate = await watermark.BeginAsync(connection, transaction, batch, ct);
            foreach (var message in batch)
            {
                handled.Add(gate.Applied(message)
                    ? new PayoutResult(FactResults.Duplicate)
                    : await HandleInAsync(connection, transaction, message, ct));
            }

            await gate.AdvanceAsync(ct);
            await transaction.CommitAsync(ct);
        }

        if (AfterCommitHook is { } hook)
        {
            await hook();
        }

        await AfterCommitAsync(handled);
        return [.. handled.Select(p => p.ConsumerResult)];
    }

    public async Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var handled = await HandleInAsync(connection, transaction, message, ct);
        // The redrive: the fact's age is how long it was parked, not a payout delay (it would fire EconomyPayoutsLagging).
        return new FactHandled(handled.ConsumerResult, (_, _) => AfterCommitAsync([handled with { OccurredAt = null }]));
    }

    /// <summary>
    /// One fact inside the caller's transaction: <c>processed</c>, <c>duplicate</c> (its event id was paid before), <c>unused</c>
    /// or <c>ignored</c>. Throws <see cref="PoisonFactException"/> (or a <see cref="JsonException"/>) for a message that cannot
    /// be read: parked.
    /// </summary>
    public async Task<PayoutResult> HandleInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var type = message.Type ?? throw new PoisonFactException("the fact-type header is missing");
        if (!FactTypes.All.Contains(type))
        {
            return new PayoutResult(FactResults.Ignored);   // a newer producer's type: a consumer reads what it knows
        }

        return type switch
        {
            FactTypes.ActionVerified => await PayInAsync(connection, transaction, message, ct),
            FactTypes.RunStarted or FactTypes.RunEnded => await LockFactAsync(connection, transaction, message, type, ct),
            _ => new PayoutResult(FactResults.Unused),
        };
    }

    private static (Guid PlayerId, Guid RunId) Header(FactMessage message, string type, int schemaVersion, Guid playerId, Guid runId,
        string envelopeType)
    {
        if (envelopeType != type || schemaVersion != 1)
        {
            // A version this consumer does not read is parked, never acted on from fields that happen to bind (as Analytics).
            throw new NotSupportedException($"{envelopeType} v{schemaVersion} is not a version this consumer reads");
        }

        if (playerId == Guid.Empty || runId == Guid.Empty)
        {
            throw new PoisonFactException("the envelope has no player or run");
        }

        return (playerId, runId);
    }

    /// <summary>E8: <c>RunStarted</c> confirms the lock, <c>RunEnded</c> releases it; only the lock of that very run.</summary>
    private async Task<PayoutResult> LockFactAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        string type, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(message.Value);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new PoisonFactException("the envelope is not a JSON object");
        }

        // Read by kind: a field of the wrong kind is poison (parked), never an exception that holds the partition.
        var envelopeType = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
        var version = root.TryGetProperty("schemaVersion", out var v) && v.ValueKind == JsonValueKind.Number
                      && v.TryGetInt32(out var number) ? number : 0;
        var player = root.TryGetProperty("playerId", out var p) && p.ValueKind == JsonValueKind.String && p.TryGetGuid(out var pid)
            ? pid : Guid.Empty;
        var run = root.TryGetProperty("runId", out var r) && r.ValueKind == JsonValueKind.String && r.TryGetGuid(out var rid)
            ? rid : Guid.Empty;
        var (playerId, runId) = Header(message, type, version, player, run, envelopeType);

        var column = type == FactTypes.RunStarted ? "started_seen_at" : "ended_at";
        await using var update = new NpgsqlCommand(
            $"UPDATE run_locks SET {column} = clock_timestamp() WHERE player_id = $1 AND run_id = $2 AND {column} IS NULL",
            connection, transaction);
        update.Parameters.Add(new NpgsqlParameter { Value = playerId });
        update.Parameters.Add(new NpgsqlParameter { Value = runId });
        var changed = await update.ExecuteNonQueryAsync(ct) > 0;
        return new PayoutResult(FactResults.Processed,   // counted after the commit (a rolled-back batch counts nothing)
            LockFact: (type, !changed ? "no_lock" : type == FactTypes.RunStarted ? "seen" : "released"));
    }

    private async Task<PayoutResult> PayInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var id = message.MessageId ?? throw new PoisonFactException("the message-id header is missing or not a uuid");
        var envelope = JsonSerializer.Deserialize<FactEnvelope<ActionVerified>>(message.Value, RpgJson.Options)
                       ?? throw new PoisonFactException("the envelope is null");
        var (playerId, runId) = Header(message, FactTypes.ActionVerified, envelope.SchemaVersion, envelope.PlayerId, envelope.RunId,
            envelope.Type);
        if (envelope.Payload is not { Action: { } action } verified)
        {
            throw new PoisonFactException("the fact has no payload or no action");   // parked, never dropped as unused
        }

        if (action.Type != RunActionTypes.Battle)
        {
            return new PayoutResult(FactResults.Unused);
        }

        if (action.Battle is not { } battle)
        {
            throw new PoisonFactException("a battle action without its battle");
        }

        return await PayBattleAsync(connection, transaction, id, playerId, runId, battle.BattleId, verified,
            message.OccurredAt ?? envelope.OccurredAt, ct);
    }

    /// <summary>The payout of one verified battle (the fact already read), in the caller's transaction. Public for the tests.</summary>
    public async Task<PayoutResult> PayBattleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId,
        Guid playerId, Guid runId, string battleId, ActionVerified verified, DateTimeOffset? occurredAt, CancellationToken ct)
    {
        await using (var processed = new NpgsqlCommand(
            "INSERT INTO economy_processed_events (event_id, group_name) VALUES ($1, $2) ON CONFLICT (event_id) DO NOTHING",
            connection, transaction))
        {
            processed.Parameters.Add(new NpgsqlParameter { Value = eventId });
            processed.Parameters.Add(new NpgsqlParameter { Value = Group });
            if (await processed.ExecuteNonQueryAsync(ct) == 0)
            {
                return new PayoutResult(FactResults.Duplicate);
            }
        }

        if (verified.Facts is not { } facts)
        {
            return new PayoutResult(FactResults.Processed, "no_facts", playerId, OccurredAt: occurredAt);   // a fact from before 4h
        }

        if (verified.Outcome != BattleOutcome.Victory || (facts.BossIds.Count == 0 && facts.Completions is not { Count: > 0 }))
        {
            return new PayoutResult(FactResults.Processed, "no_reward", playerId, OccurredAt: occurredAt);
        }

        // The account row the wallet and the marks hang on (E13). Every player who can win a battle has one (the run-start call
        // makes it), but a fact must never park for want of it.
        await using (var account = new NpgsqlCommand(
            "INSERT INTO accounts (player_id, display_name) VALUES ($1, '') ON CONFLICT (player_id) DO NOTHING", connection, transaction))
        {
            account.Parameters.Add(new NpgsqlParameter { Value = playerId });
            await account.ExecuteNonQueryAsync(ct);
        }

        var now = clock.GetUtcNow();
        var summary = await ChallengeSettlement.SettleAsync(connection, transaction,
            new SettlementContext(playerId, runId, battleId, verified.ReceivedAt + settlement.Value.CycleClockOffset), facts, now, ct);
        // Spec economy-split E15: one GemsCredited per grant, in the payout's transaction, named by the grant's ledger key.
        foreach (var grant in summary.Grants)
        {
            await EconomyFactWriter.WriteAsync(connection, transaction, EconomyFactWriter.OutboxTable,
                EconomyFactIds.GemsCredited(grant.LedgerKey), EconomyFactTypes.GemsCredited, playerId, runId,
                new GemsCredited(grant.Gems, grant.BalanceAfter, GemsCreditedReasons.CompletionMark, grant.ChallengeId,
                    grant.CharacterId, battleId, grant.CycleKey, grant.RuleVersion, grant.AccountVersion), now, ct);
        }

        // A challenge with no rule outranks "already marked": the missing rule is what an operator must see.
        var result = summary.Grants.Count > 0 ? "granted"
            : summary.Missing > 0 ? "no_rule"
            : summary.Retired > 0 ? "retired"
            : summary.Expired > 0 ? "expired"
            : summary.Claimed > 0 ? "already_marked"
            : summary.BadIds + summary.IgnoredFacts > 0 ? "bad_id"
            : "no_reward";
        return new PayoutResult(FactResults.Processed, result, playerId, summary, occurredAt);
    }

    /// <summary>After the commit, best effort: the metrics and the paid wallets' cached copies (fail open, 60 s TTL).</summary>
    public async Task AfterCommitAsync(IReadOnlyList<PayoutResult> handled)
    {
        var now = clock.GetUtcNow();
        foreach (var (type, result) in handled.Where(p => p.LockFact is not null).Select(p => p.LockFact!.Value))
        {
            metrics.RunLockFact(type, result);
        }

        foreach (var payout in handled.Where(p => p.Payout is not null))
        {
            // A fact without Facts is history from before the cutover (the group's first pass replays the topic): its age is
            // no payout delay, and would fire EconomyPayoutsLagging after every deploy.
            metrics.Payout(payout.Payout!, payout.Gems, payout.Payout == "no_facts" ? null : now - payout.OccurredAt);
            if (payout.Settlement is { } summary)
            {
                metrics.RewardRuleLookups("found", summary.Found);
                metrics.RewardRuleLookups("missing", summary.Missing);
                metrics.RewardRuleLookups("retired", summary.Retired);
                metrics.RewardRuleLookups("expired", summary.Expired);
                metrics.CompletionMarks("new", summary.MarksNew);
                metrics.CompletionMarks("existing", summary.MarksExisting);
            }
        }

        await wallets.InvalidateAsync([.. handled.Where(p => p.Gems > 0).Select(p => p.PlayerId)]);
    }

    /// <summary>The payout consumer's settings (spec economy-split E14): <c>run.verified</c>, paused with settlement.</summary>
    public static FactConsumerSettings<RunFactsHandler> Settings(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<EconomyRunsOptions>>().Value;
        return SettingsFor<RunFactsHandler>(services, Group, FactTopics.RunVerified, "rpg-economy-runs", "payout.apply",
            EconomyRunsOptions.Runs(options, services.GetRequiredService<IOptions<SettlementOptions>>().Value));
    }

    /// <summary>The run-lock consumer's settings: <c>run.facts</c>, on whatever settlement says (<c>EconomyRuns:LocksEnabled</c>).</summary>
    public static FactConsumerSettings<RunLockFactsHandler> LockSettings(IServiceProvider services) =>
        SettingsFor<RunLockFactsHandler>(services, LockGroup, FactTopics.RunFacts, "rpg-economy-locks", "run_lock.apply",
            services.GetRequiredService<IOptions<EconomyRunsOptions>>().Value.LocksEnabled);

    private static FactConsumerSettings<T> SettingsFor<T>(IServiceProvider services, string group, string topic, string clientId,
        string span, bool enabled) where T : RunFactsHandler
    {
        var options = services.GetRequiredService<IOptions<EconomyRunsOptions>>().Value;
        return new FactConsumerSettings<T>
        {
            Name = "economy",
            ConsumerGroup = group,
            Topics = [topic],
            ClientId = clientId,
            DataSource = services.GetRequiredService<NpgsqlDataSource>(),
            Migrations = services.GetRequiredService<EconomyMigrations>(),
            Metrics = services.GetRequiredService<EconomyMetrics>().RunFacts,   // events labelled by topic; one parked table
            ParkedTable = "economy_parked_events",
            OffsetsTable = OffsetsTable,
            DeadLetterTopic = EconomyRunFacts.DeadLetter,
            DeadLetterClientId = clientId + "-dlq",
            Source = EconomyRunsOptions.Source,
            SpanName = span,
            Enabled = enabled,
            MaxBatch = options.MaxBatch,
            BatchWait = options.BatchWait,
            MaxAttempts = options.MaxAttempts,
        };
    }
}

/// <summary>The same handling, hosted in the run-lock group (<see cref="RunFactsHandler.LockGroup"/>) on <c>run.facts</c>.</summary>
public sealed class RunLockFactsHandler(NpgsqlDataSource dataSource, EconomyMigrations migrations, EconomyMetrics metrics,
    WalletCache wallets, IOptions<SettlementOptions> settlement, TimeProvider clock)
    : RunFactsHandler(dataSource, migrations, metrics, wallets, settlement, clock);
