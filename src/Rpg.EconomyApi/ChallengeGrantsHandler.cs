using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Economy;

namespace Rpg.EconomyApi;

/// <summary>What one grant did: the consumer result, and what to count and invalidate after the commit.</summary>
public sealed record GrantResult(string ConsumerResult, string? Grant = null, Guid PlayerId = default, int Gems = 0,
    DateTimeOffset? OccurredAt = null);

/// <summary>
/// Spec challenges J12, 2.3 (slice 4j): the group <c>rpg-economy-grants</c> on <c>challenge.facts</c>, run by the shared
/// <see cref="FactConsumerHost{THandler}"/>. Challenges decides what a completed tier pays; Economy applies it, once, in one
/// transaction of its own database: the processed-event row (shared table, F3), the account row, the ledger row (reason
/// <c>challenge_grant</c>, its unique idempotency key <c>challenge:{eventId}</c>, F3, F4), the wallet and its account version, and its
/// <c>GemsCredited</c> (4h E15) in Economy's outbox. A grant never fails for a business reason: an amount above
/// <c>EconomyGrants:MaxAmount</c> or a currency that is not gems is poison, parked in <c>economy_grant_parked_events</c> and never
/// paid (F12). Paused with the payouts while <c>Settlement:Enabled</c> is false (F25).
/// </summary>
public sealed class ChallengeGrantsHandler(NpgsqlDataSource dataSource, EconomyMigrations migrations, EconomyMetrics metrics,
    WalletCache wallets, IOptions<EconomyGrantOptions> grants, TimeProvider clock) : IFactHandler
{
    public const string Group = ChallengeConsumers.GrantsGroup;
    public const string ParkedTable = "economy_grant_parked_events";

    /// <summary>The one currency a grant pays (the ledger's <c>gems</c>).</summary>
    public const string Gems = "gems";

    /// <summary>Tests: runs between the commit and the return, where the consumer could die before its offset commit (F4).</summary>
    public Func<Task>? AfterCommitHook { get; set; }

    /// <summary>The ledger key of a grant: one per <c>ChallengeCompleted</c> event, ever.</summary>
    public static string LedgerKey(Guid eventId) => $"challenge:{eventId:D}";

    public Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct) =>
        HandleBatchAsync(batch, NoFactWatermark.Instance, ct);

    public async Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var handled = new List<GrantResult>(batch.Count);
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            // Spec data-retention DR6: a fact at or below the group's watermark was applied before.
            var gate = await watermark.BeginAsync(connection, transaction, batch, ct);
            foreach (var message in batch)
            {
                handled.Add(gate.Applied(message)
                    ? new GrantResult(FactResults.Duplicate)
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
        return [.. handled.Select(h => h.ConsumerResult)];
    }

    public async Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var handled = await HandleInAsync(connection, transaction, message, ct);
        // The redrive: the fact's age is how long it was parked, not a grant delay.
        return new FactHandled(handled.ConsumerResult, (_, _) => AfterCommitAsync([handled with { OccurredAt = null }]));
    }

    /// <summary>One fact inside the caller's transaction. Public for the tests.</summary>
    public async Task<GrantResult> HandleInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var type = message.Type ?? throw new PoisonFactException("the fact-type header is missing");
        if (type != ChallengeFactTypes.ChallengeCompleted)
        {
            return new GrantResult(FactResults.Ignored);   // a newer producer's type: a consumer reads what it knows
        }

        var eventId = message.MessageId ?? throw new PoisonFactException("the message-id header is missing or not a uuid");
        var envelope = JsonSerializer.Deserialize<FactEnvelope<ChallengeCompleted>>(message.Value, RpgJson.Options)
                       ?? throw new PoisonFactException("the envelope is null");
        if (envelope.Type != type || envelope.SchemaVersion != 1)
        {
            throw new NotSupportedException($"{envelope.Type} v{envelope.SchemaVersion} is not a version this consumer reads");
        }

        if (envelope.PlayerId == Guid.Empty || envelope.Payload is not { } grant || string.IsNullOrEmpty(grant.ChallengeId)
            || grant.Tier < 1 || string.IsNullOrEmpty(grant.CycleKey) || string.IsNullOrEmpty(grant.RewardRule))
        {
            throw new PoisonFactException("a grant without its player, challenge, tier, cycle or rule");
        }

        await using (var processed = new NpgsqlCommand(
                         "INSERT INTO economy_processed_events (event_id, group_name) VALUES ($1, $2) ON CONFLICT (event_id) DO NOTHING",
                         connection, transaction))
        {
            processed.Parameters.Add(new NpgsqlParameter { Value = eventId });
            processed.Parameters.Add(new NpgsqlParameter { Value = Group });
            if (await processed.ExecuteNonQueryAsync(ct) == 0)
            {
                return new GrantResult(FactResults.Duplicate, "duplicate");
            }
        }

        // F12: the guard at the money boundary. A bug or a compromise in Challenges cannot mint more than the cap per grant.
        // After the duplicate check (spec 2.3): a grant paid before a lowered cap is a duplicate when it comes again, never parked.
        // A throw rolls the processed row back with the rest.
        if (grant.Currency != Gems)
        {
            throw new PoisonFactException($"a grant in an unknown currency '{grant.Currency}'");
        }

        if (grant.Amount < 1 || grant.Amount > grants.Value.MaxAmount)
        {
            throw new PoisonFactException($"a grant of {grant.Amount} gems, outside 1 to EconomyGrants:MaxAmount ({grants.Value.MaxAmount})");
        }

        var playerId = envelope.PlayerId;
        var now = clock.GetUtcNow();
        await Exec(connection, transaction, "INSERT INTO accounts (player_id, display_name) VALUES ($1, '') ON CONFLICT (player_id) DO NOTHING",
            ct, playerId);
        var reward = $"{grant.ChallengeId}/t{grant.Tier}";
        var key = LedgerKey(eventId);
        var inserted = await Exec(connection, transaction,
            """
            INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key, created_at, challenge_id, rule_version, cycle_key,
                                       status, released_at, rule_ref)
            VALUES ($1, 'gems', $2, $3, $4, $5, $6, NULL, $7, 'released', $5, $8) ON CONFLICT (idempotency_key) DO NOTHING
            """, ct, playerId, grant.Amount, GemsCreditedReasons.ChallengeGrant, key, now.ToUniversalTime(), reward, grant.CycleKey,
            $"{grant.RewardRule}@v{grant.RuleVersion}");
        if (inserted == 0)
        {
            return new GrantResult(FactResults.Duplicate, "duplicate");   // paid before (its processed row was swept or lost)
        }

        long balance, accountVersion;
        await using (var wallet = new NpgsqlCommand(
                         """
                         INSERT INTO wallets (player_id, gems, account_version, updated_at) VALUES ($1, $2, 1, $3)
                         ON CONFLICT (player_id) DO UPDATE
                           SET gems = wallets.gems + EXCLUDED.gems, account_version = wallets.account_version + 1,
                               updated_at = EXCLUDED.updated_at
                         RETURNING gems, account_version
                         """, connection, transaction))
        {
            wallet.Parameters.Add(new NpgsqlParameter { Value = playerId });
            wallet.Parameters.Add(new NpgsqlParameter { Value = (long)grant.Amount });
            wallet.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
            await using var reader = await wallet.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            (balance, accountVersion) = (reader.GetInt64(0), reader.GetInt64(1));
        }

        // 4h E15: every gem credit has its fact, in the grant's transaction, named by its ledger key. The Inbox ignores this reason
        // (its prompt comes from ChallengeCompleted, player-inbox F19). Spec analytics-economy AE12: the fact carries the challenge
        // and the tier as two fields (Analytics matches the payment to its completion); the ledger keeps its combined key.
        await EconomyFactWriter.WriteAsync(connection, transaction, EconomyFactWriter.OutboxTable, EconomyFactIds.GemsCredited(key),
            EconomyFactTypes.GemsCredited, playerId, envelope.RunId,
            new GemsCredited(grant.Amount, balance, GemsCreditedReasons.ChallengeGrant, grant.ChallengeId, null, null, grant.CycleKey,
                null, accountVersion, Tier: grant.Tier), now, ct);
        return new GrantResult(FactResults.Processed, "paid", playerId, grant.Amount, message.OccurredAt ?? envelope.OccurredAt);
    }

    /// <summary>After the commit, best effort: the metrics and the paid wallets' cached copies (fail open, 60 s TTL).</summary>
    private async Task AfterCommitAsync(IReadOnlyList<GrantResult> handled)
    {
        var now = clock.GetUtcNow();
        foreach (var grant in handled.Where(h => h.Grant is not null))
        {
            metrics.Grant(grant.Grant!, grant.Gems, grant.OccurredAt is { } at ? now - at : null);
        }

        await wallets.InvalidateAsync([.. handled.Where(h => h.Gems > 0).Select(h => h.PlayerId).Distinct()]);
    }

    private static async Task<int> Exec(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct,
        params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Whether the grant consumer runs: its own switch and settlement's (J12: one money switch).</summary>
    public static bool Runs(EconomyGrantOptions options, SettlementOptions settlement) => options.Enabled && settlement.Enabled;

    /// <summary>The grant consumer's settings (spec challenges 3.6): <c>challenge.facts</c>, its own parked table and dead-letter topic.</summary>
    public static FactConsumerSettings<ChallengeGrantsHandler> Settings(IServiceProvider services)
    {
        var runs = services.GetRequiredService<IOptions<EconomyRunsOptions>>().Value;
        var metrics = services.GetRequiredService<EconomyMetrics>();
        return new FactConsumerSettings<ChallengeGrantsHandler>
        {
            Name = "economy-grants",
            ConsumerGroup = Group,
            Topics = [ChallengeFactTopics.ChallengeFacts],
            ClientId = "rpg-economy-grants",
            DataSource = services.GetRequiredService<NpgsqlDataSource>(),
            Migrations = services.GetRequiredService<EconomyMigrations>(),
            Metrics = metrics.Grants,
            ParkedTable = ParkedTable,
            OffsetsTable = RunFactsHandler.OffsetsTable,
            DeadLetterTopic = ChallengeConsumers.GrantsDeadLetter,
            DeadLetterClientId = "rpg-economy-grants-dlq",
            Source = EconomyRunsOptions.Source,
            SpanName = "grant.apply",
            Enabled = Runs(services.GetRequiredService<IOptions<EconomyGrantOptions>>().Value,
                services.GetRequiredService<IOptions<SettlementOptions>>().Value),
            MaxBatch = runs.MaxBatch,
            BatchWait = runs.BatchWait,
            MaxAttempts = runs.MaxAttempts,
        };
    }
}
