using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Economy;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.Hosting.Facts;
using Rpg.Verification;

namespace Rpg.GameServerApi.Economy;

/// <summary>Configuration section <c>EconomyRuns</c>: the payout consumer (spec economy-split E3, 2.2).</summary>
public sealed class EconomyRunsOptions
{
    public const string Section = "EconomyRuns";

    /// <summary>The consumer span's source (upload → job → worker → verdict apply → ActionVerified → payout, spec economy-split 5).</summary>
    public static readonly ActivitySource Source = new("Rpg.GameServerApi.Payouts");

    /// <summary>
    /// Off: the consumer does not run (tests that drive the handler themselves). <c>Settlement:Enabled</c> false stops it too
    /// (user 2026-12-07): settlement switched off <b>pauses</b> payouts; the facts wait on <c>run.verified</c> (kept forever) and
    /// are paid once it is back on, each decided at its battle's time, so a late payout is the same payout.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Whether the payout consumer runs: its own switch and settlement's.</summary>
    public static bool Runs(EconomyRunsOptions options, SettlementOptions settlement) => options.Enabled && settlement.Enabled;

    /// <summary>Facts gathered per poll, paid in one transaction.</summary>
    public int MaxBatch { get; set; } = 200;

    public TimeSpan BatchWait { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Attempts before a fact failing for its content is parked.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>The shared host's settings, from these options.</summary>
    public static FactConsumerSettings<RunPayouts> Settings(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<EconomyRunsOptions>>().Value;
        return new FactConsumerSettings<RunPayouts>
        {
            Name = "economy",
            ConsumerGroup = EconomyRunFacts.Group,
            Topics = [FactTopics.RunVerified],
            ClientId = "rpg-economy-runs",
            DataSource = services.GetRequiredService<NpgsqlDataSource>(),
            Migrations = services.GetRequiredService<MigrationRunner>(),
            Metrics = services.GetRequiredService<RpgMetrics>().EconomyRuns,
            ParkedTable = "economy_parked_events",
            DeadLetterTopic = EconomyRunFacts.DeadLetter,
            DeadLetterClientId = "rpg-economy-runs-dlq",
            Source = Source,
            SpanName = "payout.apply",
            Enabled = Runs(options, services.GetRequiredService<IOptions<SettlementOptions>>().Value),
            MaxBatch = options.MaxBatch,
            BatchWait = options.BatchWait,
            MaxAttempts = options.MaxAttempts,
        };
    }
}

/// <summary>What one fact paid: the <c>rpg_economy_payouts_total</c> label (null: not a battle, nothing counted) and the grants.</summary>
public sealed record PayoutResult(string ConsumerResult, string? Payout = null, Guid PlayerId = default,
    SettlementSummary? Settlement = null, DateTimeOffset? OccurredAt = null)
{
    public int Gems => Settlement?.Grants.Sum(g => g.Gems) ?? 0;
}

/// <summary>
/// Economy's payouts from final facts (spec economy-split E3, 2.2), hosted by the API until Economy is its own service (PR 4):
/// the shared <see cref="FactConsumerHost{THandler}"/> in the group <c>rpg-economy-runs</c> on <c>run.verified</c>. A battle's
/// <c>ActionVerified</c> with <c>Outcome = Victory</c> and <c>Facts</c> pays each challenge it reached to each party character,
/// once per cycle (spec economy-challenges), in one transaction with <c>economy_processed_events</c>: a fact delivered twice is
/// skipped by its event id (F3), and even without that the completion mark and the ledger key pay once. The cycle is decided at
/// the battle's server receipt (<c>ReceivedAt</c>, equal to <c>battle_sessions.submitted_at</c>), so a replayed fact computes
/// the same key. Nothing is voided: a rolled-back battle never reaches <c>run.verified</c> (F8). Facts that are not battles,
/// <c>RunVerified</c> and <c>RunRejected</c> are <c>unused</c> here (the run locks of PR 4 read <c>run.facts</c>).
/// </summary>
public sealed class RunPayouts(NpgsqlDataSource dataSource, MigrationRunner migrations, RpgMetrics metrics,
    VerdictRedisConnection redis, IOptions<SettlementOptions> settlement, TimeProvider clock, ILogger<RunPayouts> logger) : IFactHandler
{
    /// <summary>Tests: runs between the commit and the return, where the consumer could die before its offset commit (F4).</summary>
    public Func<Task>? AfterCommitHook { get; set; }

    public async Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var paid = new List<PayoutResult>(batch.Count);
        await using (var connection = await dataSource.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            foreach (var message in batch)
            {
                paid.Add(await PayInAsync(connection, transaction, message, ct));
            }

            await transaction.CommitAsync(ct);
        }

        if (AfterCommitHook is { } hook)
        {
            await hook();
        }

        await AfterCommitAsync(paid);
        return [.. paid.Select(p => p.ConsumerResult)];
    }

    public async Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var paid = await PayInAsync(connection, transaction, message, ct);
        // The redrive: the fact's age is how long it was parked, not a payout delay (it would fire EconomyPayoutsLagging).
        return new FactHandled(paid.ConsumerResult, (_, _) => AfterCommitAsync([paid with { OccurredAt = null }]));
    }

    /// <summary>
    /// Pays one fact inside the caller's transaction: <c>processed</c>, <c>duplicate</c> (its event id was paid before),
    /// <c>unused</c> (not a battle's ActionVerified) or <c>ignored</c> (a type this consumer does not know). Throws
    /// <see cref="PoisonFactException"/> (or a <see cref="JsonException"/>) for a message that cannot be read: parked.
    /// </summary>
    public async Task<PayoutResult> PayInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        var type = message.Type ?? throw new PoisonFactException("the fact-type header is missing");
        if (!FactTypes.All.Contains(type))
        {
            return new PayoutResult(FactResults.Ignored);   // a newer producer's type: a consumer reads what it knows
        }

        if (type != FactTypes.ActionVerified)
        {
            return new PayoutResult(FactResults.Unused);
        }

        var id = message.MessageId ?? throw new PoisonFactException("the message-id header is missing or not a uuid");
        var envelope = JsonSerializer.Deserialize<FactEnvelope<ActionVerified>>(message.Value, RpgJson.Options)
                       ?? throw new PoisonFactException("the envelope is null");
        if (envelope.Type != type || envelope.SchemaVersion != 1)
        {
            // A version this consumer does not read is parked, never paid from fields that happen to bind (as Analytics).
            throw new NotSupportedException($"{envelope.Type} v{envelope.SchemaVersion} is not a version this consumer reads");
        }

        if (envelope.PlayerId == Guid.Empty || envelope.RunId == Guid.Empty)
        {
            throw new PoisonFactException("the envelope has no player or run");
        }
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

        return await PayBattleAsync(connection, transaction, id, envelope.PlayerId, envelope.RunId, battle.BattleId, verified,
            message.OccurredAt ?? envelope.OccurredAt, ct);
    }

    /// <summary>
    /// The payout of one verified battle (the fact already read), in the caller's transaction. Public for the tests that pay a
    /// battle without a broker.
    /// </summary>
    public async Task<PayoutResult> PayBattleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId,
        Guid playerId, Guid runId, string battleId, ActionVerified verified, DateTimeOffset? occurredAt, CancellationToken ct)
    {
        await using (var processed = new NpgsqlCommand(
            """
            INSERT INTO economy_processed_events (event_id, group_name) VALUES ($1, $2) ON CONFLICT (event_id) DO NOTHING
            """, connection, transaction))
        {
            processed.Parameters.Add(new NpgsqlParameter { Value = eventId });
            processed.Parameters.Add(new NpgsqlParameter { Value = EconomyRunFacts.Group });
            if (await processed.ExecuteNonQueryAsync(ct) == 0)
            {
                return new PayoutResult(FactResults.Duplicate);
            }
        }

        if (verified.Facts is not { } facts)
        {
            return new PayoutResult(FactResults.Processed, "no_facts", playerId, OccurredAt: occurredAt);   // a fact from before 4h
        }

        var options = settlement.Value;
        if (verified.Outcome != BattleOutcome.Victory
            || (facts.BossIds.Count == 0 && facts.Completions is not { Count: > 0 }))
        {
            return new PayoutResult(FactResults.Processed, "no_reward", playerId, OccurredAt: occurredAt);
        }

        var summary = await ChallengeSettlement.SettleAsync(connection, transaction,
            new SettlementContext(playerId, runId, battleId, verified.ReceivedAt + options.CycleClockOffset), facts,
            clock.GetUtcNow(), ct);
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

    /// <summary>After the commit, best effort: the metrics and the stale wallets (fail open, as every cache write).</summary>
    public async Task AfterCommitAsync(IReadOnlyList<PayoutResult> paid)
    {
        var now = clock.GetUtcNow();
        foreach (var payout in paid.Where(p => p.Payout is not null))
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

        // The paid wallets' cached copies, one delete per batch, on the consumer side's own Redis client (1 s timeouts, as the
        // verdict consumer's): a hung Redis costs a batch at most a second, and a client not connected costs nothing. A copy
        // left behind expires with its 60 s TTL.
        var wallets = paid.Where(p => p.Gems > 0).Select(p => (StackExchange.Redis.RedisKey)VerifyPolicy.WalletKey(p.PlayerId))
            .Distinct().ToArray();
        if (wallets.Length == 0)
        {
            return;
        }

        if (redis.Multiplexer is not { IsConnected: true } multiplexer)
        {
            metrics.CacheError("delete");
            logger.LogDebug("Redis is not connected; {Count} paid wallets keep their cached copy until its TTL", wallets.Length);
            return;
        }

        try
        {
            await multiplexer.GetDatabase().KeyDeleteAsync(wallets);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("delete");
            logger.LogWarning("The paid wallets' cache was not cleared (60 s TTL): {Message}", ex.Message);
        }
    }
}

/// <summary>Registration of the payout consumer (spec economy-split E3); Program and the worker's tests call it.</summary>
public static class RunPayoutServices
{
    /// <summary>
    /// The payout consumer on <c>run.verified</c>. Needs what the API registers anyway: the data source, <c>MigrationRunner</c>,
    /// <c>VerdictRedisConnection</c>, <c>RpgMetrics</c>, <c>KafkaOptions</c>, a TimeProvider, and the <c>Settlement</c> options
    /// (<see cref="StepVerificationServices.AddStepVerification"/> binds them).
    /// </summary>
    public static IServiceCollection AddRunPayouts(this IServiceCollection services)
    {
        services.AddSingleton<RunPayouts>();
        services.AddOptions<EconomyRunsOptions>().BindConfiguration(EconomyRunsOptions.Section);
        services.AddFactConsumer(EconomyRunsOptions.Settings);
        return services;
    }
}
