using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.Hosting.Facts;
using Rpg.Verification;
using StackExchange.Redis;
// Economy's side (spec economy-split PR 4b): the payout handler and what it needs, by name (both web projects are referenced).
using EconomyMetrics = Rpg.EconomyApi.EconomyMetrics;
using EconomyMigrations = Rpg.EconomyApi.EconomyMigrations;
using EconomyRedis = Rpg.EconomyApi.EconomyRedis;
using EconomyRunsOptions = Rpg.EconomyApi.EconomyRunsOptions;
using RunFactsHandler = Rpg.EconomyApi.RunFactsHandler;
using SettlementOptions = Rpg.EconomyApi.SettlementOptions;
using WalletCache = Rpg.EconomyApi.WalletCache;

namespace Rpg.VerifierWorker.Tests.Infrastructure;

/// <summary>Stands in for the Godot project's version lookup: a fixed ruleset version.</summary>
public sealed class FakeGodotProcess : IGodotProcess
{
    public const string Version = "4.7.2.stable.mono+aaaaaaaaaaaaaaaa";

    public Task<string> RulesetVersionAsync(CancellationToken ct) => Task.FromResult(Version);
}

/// <summary>
/// Stands in for the headless step runner (spec run-verify 6): by default an honest verifier, which reproduces what the
/// request claims; tests set <see cref="Handler"/> to tamper, fail or hang.
/// </summary>
public sealed class FakeStepRunner : IStepRunner
{
    private readonly List<StepRequest> _requests = [];
    private int _calls;

    public const string GenesisHash = "genesis-hash";

    /// <summary>The boss facts every battle in a step reports (null = an ordinary battle).</summary>
    public BattleFacts? Facts { get; set; }

    public Func<StepRequest, CancellationToken, Task<StepRun>>? Handler { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    public IReadOnlyList<StepRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public Task<StepRun> RunAsync(string requestJson, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        var request = JsonSerializer.Deserialize<StepRequest>(requestJson, RpgJson.Options)!;
        lock (_requests)
        {
            _requests.Add(request);
        }

        return Handler is { } handler ? handler(request, ct) : Task.FromResult(Honest(request));
    }

    /// <summary>The verdict of a verifier that agrees with the client: hashes as claimed, every battle Verified.</summary>
    public StepRun Honest(StepRequest request)
    {
        if (request.Kind == StepKind.Genesis)
        {
            var snapshot = JsonDocument.Parse("""{"schemaVersion":1,"genesis":true}""").RootElement.Clone();
            return Ok(new StepVerdict(ReplayVerdict.Verified, null, null, null, "", GenesisHash, snapshot, [], null, "", "fake",
                DateTimeOffset.UtcNow));
        }

        var battles = request.Actions.Where(a => a.Action.Battle is not null)
            .Select(a => new ReplayResult(1, a.Action.Battle!.BattleId, ReplayVerdict.Verified, null, null, null,
                BattleOutcome.Victory, 12, new string('c', 64), "fake-engine", Facts))
            .ToList();
        return Ok(new StepVerdict(ReplayVerdict.Verified, null, null, null, request.StartStateHash ?? "",
            request.Actions[^1].StateHash, null, battles, null, "", "fake", DateTimeOffset.UtcNow));
    }

    public static StepRun Ok(StepVerdict verdict) => new(ReplayRunStatus.Completed, verdict, "");

    /// <summary>A rejection of the step with <paramref name="reason"/> at <paramref name="seq"/>.</summary>
    public static StepRun Rejected(StepMismatchReason reason, int seq = 0, IReadOnlyList<ReplayResult>? battles = null) =>
        Ok(new StepVerdict(ReplayVerdict.Rejected, ReplayErrors.ReplayMismatchCode, ReplayErrors.ReplayMismatchName,
            new StepMismatch(reason, seq, "tampered"), "", "", null, battles ?? [], null, "", "fake", DateTimeOffset.UtcNow));

    public static StepRun Error(string detail = "boom") => new(ReplayRunStatus.RunnerError, null, detail);
}

public sealed record SeededBattle(string BattleId, Guid RunId, Guid PlayerId, int Seq, string Ruleset);

/// <summary>
/// The worker's services and, in the same container, Runs' side of verification (spec economy-split E4, E5: the step inputs,
/// the verdict applier and the verdict consumer, the API's own classes) over a database of its own, the shared Redis and the
/// shared Kafka broker (on a topic prefix of its own, spec kafka-jobs 6), with a fake runner. The worker reaches Runs through
/// <see cref="LocalStepInputSource"/> (the HTTP path has its own tests). Each connection can be pointed somewhere unreachable
/// to test the fail-open paths. Two harnesses given the same <c>Kafka:TopicPrefix</c> (and <c>postgres</c>) are two workers of
/// one group.
/// <para>Economy (spec economy-split PR 4b: the payouts left the API) lives in a second container, <see cref="EconomyServices"/>,
/// over a database of its own (<see cref="Economy"/>, migrated by <see cref="EconomyMigrations"/>) on the same Postgres server:
/// Economy's production payout handler (<see cref="RunFactsHandler"/>) with what it needs, and its consumer host on this
/// harness's topics. The two containers share the configuration, Redis and the broker, never a database.</para>
/// </summary>
public sealed class WorkerHarness : IAsyncDisposable
{
    private readonly Stack _stack;

    private WorkerHarness(Stack stack, ServiceProvider services, ServiceProvider economy, string postgres)
    {
        _stack = stack;
        Services = services;
        EconomyServices = economy;
        Postgres = postgres;
        Economy = new SqlDatabase(economy.GetRequiredService<NpgsqlDataSource>());
    }

    public ServiceProvider Services { get; }

    /// <summary>Economy's services: the payout handler and its consumer host over Economy's own database.</summary>
    public ServiceProvider EconomyServices { get; }

    public string Postgres { get; }

    /// <summary>Economy's database: wallets, the wallet ledger, completion marks, reward rules and resets, accounts.</summary>
    public SqlDatabase Economy { get; }

    public NpgsqlDataSource EconomyData => EconomyServices.GetRequiredService<NpgsqlDataSource>();

    public FakeReplayRunner Runner { get; } = new();

    private BattleSettler? _settler;

    /// <summary>Settles a seeded battle through the production settlement code (see BattleSettler).</summary>
    public BattleSettler Processor => _settler ??= new BattleSettler(Services, EconomyServices, Runner);

    /// <summary>A job through the worker's processor and, for what it publishes, Runs' applier: the pipeline in one call.</summary>
    public StepPipeline Steps => _steps ??= new StepPipeline(Services, ct => AutoPay && SettlementOn ? DrainPayoutsAsync(ct) : Task.CompletedTask);

    /// <summary>Settlement switched off pauses the payout consumer (user 2026-12-07): the drain waits, as the consumer would.</summary>
    private bool SettlementOn => EconomyServices.GetRequiredService<IOptions<SettlementOptions>>().Value.Enabled;

    /// <summary>Off: <see cref="Steps"/> leaves the facts in the outbox (a test that feeds the payout consumer through Kafka).</summary>
    public bool AutoPay { get; set; } = true;

    /// <summary>Economy's payout consumer (spec economy-split E3) on this harness's topics; started by the tests that need a broker.</summary>
    public FactConsumerHost<RunFactsHandler> PayoutConsumer => EconomyServices.GetRequiredService<FactConsumerHost<RunFactsHandler>>();

    /// <summary>Economy's payout handler (the consumer's, group <c>rpg-economy-runs</c>).</summary>
    public RunFactsHandler Payouts => EconomyServices.GetRequiredService<RunFactsHandler>();

    private StepPipeline? _steps;

    public VerdictApplier Applier => Services.GetRequiredService<VerdictApplier>();

    public FactConsumerHost<VerdictConsumer> VerdictConsumer => Services.GetRequiredService<FactConsumerHost<VerdictConsumer>>();

    public StepConsumer StepConsumer => Services.GetRequiredService<StepConsumer>();

    public FakeStepRunner StepRunner => (FakeStepRunner)Services.GetRequiredService<IStepRunner>();

    public NpgsqlDataSource Data => Services.GetRequiredService<NpgsqlDataSource>();

    public WorkerState State => Services.GetRequiredService<WorkerState>();

    public MetricsProbe Metrics { get; private set; } = null!;

    /// <summary>The topic and group prefix this worker reads and writes (spec kafka-jobs 3).</summary>
    public string TopicPrefix => Services.GetRequiredService<IConfiguration>()["Kafka:TopicPrefix"]!;

    public RetryRelay RetryRelay => Services.GetRequiredService<RetryRelay>();

    /// <summary>The worker's transactional producer (spec economy-split E6).</summary>
    public WorkerKafka Kafka => Services.GetRequiredService<WorkerKafka>();

    /// <summary>The prefix was made for this harness alone (a test that shares one between workers keeps its topics).</summary>
    private bool OwnsTopics { get; init; }

    /// <param name="economy">Economy's database (default: a new one, migrated, with the harness's rules).</param>
    public static async Task<WorkerHarness> CreateAsync(Stack stack, Dictionary<string, string?>? settings = null,
        string? postgres = null, string? redis = null, FakeGodotProcess? runner = null, string environment = "Development",
        string? economy = null)
    {
        var database = await stack.NewDatabaseAsync();
        await using (var data = NpgsqlDataSource.Create(database))
        {
            await new MigrationRunner(data, NullLogger<MigrationRunner>.Instance).EnsureMigratedAsync(CancellationToken.None);
        }

        var economyDatabase = await stack.NewDatabaseAsync();
        await using (var data = NpgsqlDataSource.Create(economyDatabase))
        {
            await new EconomyMigrations(data, NullLogger<EconomyMigrations>.Instance).EnsureMigratedAsync(CancellationToken.None);
            // Spec economy-rewards: what a boss pays is a rule in the table (Economy's). These tests' bosses pay 10 unless a test
            // says otherwise. In force long before any seeded battle: settlement reads the rule as it stood at the battle (C10).
            await using var rules = data.CreateCommand(
                $"""
                INSERT INTO reward_rules (challenge_id, currency, amount, version, effective_from, created_by)
                SELECT 'boss/' || id, 'gems', 10, 1, '{LongAgo:O}', 'test' FROM unnest(ARRAY['boss.lich','boss.golem','boss.a','boss.b']) AS id
                """);
            await rules.ExecuteNonQueryAsync();
        }

        runner ??= new FakeGodotProcess();
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = postgres ?? database,
            ["ConnectionStrings:Economy"] = economy ?? economyDatabase,   // Economy's container only
            ["ConnectionStrings:Redis"] = redis ?? stack.RedisConnectionString,
            ["Kafka:BootstrapServers"] = stack.KafkaBootstrap,
            ["Kafka:TopicPrefix"] = $"w{Guid.NewGuid():N}.",
            ["Kafka:Partitions"] = "4",
            ["Kafka:RetryPartitions"] = "2",
            ["Kafka:FactPartitions"] = "2",   // spec game-analytics G3 (12 in a deployment): keeps the test broker small
            ["Kafka:FactDeadLetterPartitions"] = "1",
            ["Kafka:VerdictPartitions"] = "2",
            ["Verifier:InstanceId"] = $"worker-{Guid.NewGuid():N}",
            ["Verifier:RulesetVersion"] = FakeGodotProcess.Version,
        };
        foreach (var (key, value) in settings ?? [])
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new StubEnvironment(environment));
        services.AddVerifierWorker();
        services.AddSingleton<IGodotProcess>(runner);
        services.AddSingleton<IStepRunner>(new FakeStepRunner());
        // Runs (spec economy-split E4, E5): what the API registers for verification, over the harness's database and Redis.
        services.AddSingleton(sp => NpgsqlDataSource.Create(
            sp.GetRequiredService<IConfiguration>().GetConnectionString("Postgres")!));
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<RedisConnection>();
        services.AddSingleton<BuildInfo>();
        services.AddSingleton<RpgMetrics>();
        services.AddStepVerification();
        services.AddSingleton<RunSummaryCache>();
        services.AddSingleton<IStepInputSource, LocalStepInputSource>();
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<RedisConnection>().StartAsync(CancellationToken.None);
        await provider.GetRequiredService<VerdictRedisConnection>().StartAsync(CancellationToken.None);   // hosted in the API
        var economyProvider = await EconomyServicesAsync(configuration, environment);
        var harness = new WorkerHarness(stack, provider, economyProvider, database)
        {
            OwnsTopics = settings?.ContainsKey("Kafka:TopicPrefix") != true,
        };
        harness.Metrics = new MetricsProbe(provider.GetRequiredService<IMeterFactory>(), economyProvider.GetRequiredService<IMeterFactory>());
        return harness;
    }

    /// <summary>
    /// Economy's side of the payouts, registered as <c>Rpg.EconomyApi</c>'s Program registers it (spec economy-split E3, E14, E17):
    /// its database, migrations and metrics, the settlement and run-facts options (with Program's Development-only clock offset),
    /// Redis and the wallet cache, the payout handler and its consumer host (driven by <see cref="DrainPayoutsAsync"/>; started
    /// on a broker only by the tests that need one).
    /// </summary>
    private static async Task<ServiceProvider> EconomyServicesAsync(IConfiguration configuration, string environment)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton(configuration);
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new StubEnvironment(environment));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => NpgsqlDataSource.Create(configuration.GetConnectionString("Economy")!));
        services.AddSingleton<EconomyMigrations>();
        services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.Section);
        Rpg.EconomyApi.SettlementRegistration.AddSettlementOptions(services);   // production's registration, the clock-offset rule included
        services.AddOptions<EconomyRunsOptions>().BindConfiguration(EconomyRunsOptions.Section);
        services.AddSingleton<EconomyMetrics>();
        services.AddSingleton<EconomyRedis>();
        services.AddSingleton<WalletCache>();
        services.AddSingleton<RunFactsHandler>();
        services.AddFactConsumer(RunFactsHandler.Settings);
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<EconomyRedis>().StartAsync(CancellationToken.None);   // hosted in Economy
        return provider;
    }

    /// <summary>One run owned by a new player, with a Submitted battle at seq 2.</summary>
    public async Task<SeededBattle> SeedAsync(string? ruleset = null, string status = "Submitted", Guid? player = null,
        string runStatus = "Active", DateTimeOffset? submittedAt = null)
    {
        ruleset ??= FakeGodotProcess.Version;
        var runId = Guid.NewGuid();
        var playerId = player ?? Guid.NewGuid();
        var battleId = $"{runId:D}/f0/c5";
        var conditions = new BattleSnapshot(2, battleId, "1234567890123", "fixture.encounter.duel",
            [new PartyMemberSnapshot(1, "fixture.character.duelist", 1, Hp: 50000)], ScalingId: "fixture.scaling", Depth: 0);
        var log = new ActionLog(2, [new ActionEntry(1, "P1", "Ability.Attack", "E1")], BattleOutcome.Victory,
            new string('a', 64));
        await ExecuteAsync(
            "INSERT INTO players (player_id, display_name, created_at) VALUES ($1, 'p', now()) ON CONFLICT DO NOTHING", playerId);
        await EconomyAccountAsync(playerId);
        await ExecuteAsync(
            """
            INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, current_floor,
              last_seq, started_at) VALUES ($1, $2, $3, 'descent', ARRAY['warrior'], $4, 0, 2, now())
            """, runId, playerId, ruleset, runStatus);
        await ExecuteAsync(
            """
            INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, played_at, received_at)
            VALUES ($1, 2, 0, 'battle', '{}'::jsonb, 'h', now(), now())
            """, runId);
        await ExecuteAsync(
            """
            INSERT INTO battle_sessions (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status,
              submitted_at) VALUES ($1, $2, 2, 1234567890123, $3, $4::jsonb, $5::jsonb, 'Submitted', COALESCE($6, now() - interval '3 seconds'))
            """, battleId, runId, ruleset, JsonSerializer.Serialize(conditions, RpgJson.Options),
            JsonSerializer.Serialize(log, RpgJson.Options), submittedAt?.ToUniversalTime() ?? (object)DBNull.Value);
        if (status != "Submitted")
        {
            var verdict = JsonSerializer.Serialize(new BattleVerdict(ReplayVerdict.Verified, null, null, null,
                BattleOutcome.Victory, 1, "x", ruleset, "e", DateTimeOffset.UtcNow), RpgJson.Options);
            await ExecuteAsync(
                "UPDATE battle_sessions SET status = $2, verdict = $3::jsonb, verified_at = now() WHERE battle_id = $1",
                battleId, status, verdict);
        }

        return new SeededBattle(battleId, runId, playerId, 2, ruleset);
    }

    /// <summary>
    /// The player's account in Economy (spec economy-split E13), which Economy's run-start call makes before any run can be
    /// played: the wallet, the ledger and the marks hang on it.
    /// </summary>
    private Task EconomyAccountAsync(Guid playerId) => Economy.ExecuteAsync(
        "INSERT INTO accounts (player_id, display_name) VALUES ($1, 'p') ON CONFLICT DO NOTHING", playerId);

    /// <summary>
    /// When the harness's rule versions take effect unless a test says otherwise: long before any battle a test seeds, so a
    /// version is in force for the battles that follow it in the test. Settlement reads the rule as it stood at the battle's
    /// submit time (spec economy-challenges C10), so a test about the order of a rule and a battle passes its own time.
    /// </summary>
    public static readonly DateTimeOffset LongAgo = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A new version of a boss's rule (retired for 0), as the API would write it.</summary>
    public Task PutRuleAsync(string boss, int amount, int version, DateTimeOffset? effectiveFrom = null) =>
        PutChallengeAsync("boss/" + boss, version, amount, Rpg.Contracts.Economy.RewardCycles.Once, null, effectiveFrom);

    /// <summary>A new version of a challenge's reward (an amount of 0 retires it), in Economy's database.</summary>
    public Task PutChallengeAsync(string challengeId, int version, int amount) =>
        PutChallengeAsync(challengeId, version, amount, Rpg.Contracts.Economy.RewardCycles.Once, null);

    public Task PutChallengeAsync(string challengeId, int version, int amount, string cycle, DateTimeOffset? endsAt,
        DateTimeOffset? effectiveFrom = null) => Economy.ExecuteAsync(
        """
        INSERT INTO reward_rules (challenge_id, currency, amount, cycle, ends_at, version, effective_from, created_by)
        VALUES ($1, 'gems', $2, $3, $4, $5, $6, 'test')
        """,
        challengeId, amount, cycle, endsAt?.ToUniversalTime() ?? (object)DBNull.Value, version,
        (effectiveFrom ?? LongAgo).ToUniversalTime());

    public static VerifyBattleJob JobOf(SeededBattle battle) =>
        new(battle.BattleId, battle.RunId, battle.Seq, battle.Ruleset, DateTimeOffset.UtcNow);

    // ---- runs with steps (spec run-verify 2) -----------------------------------------------------------------------

    /// <summary>A run that went through the step pipeline: Active, floor 0, and its genesis step (step 0) Pending.</summary>
    public async Task<SeededRun> SeedRunAsync(string runStatus = "Active", int lastSeq = 0, Guid? player = null)
    {
        var runId = Guid.NewGuid();
        var playerId = player ?? Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO players (player_id, display_name, created_at) VALUES ($1, 'p', now()) ON CONFLICT DO NOTHING", playerId);
        await EconomyAccountAsync(playerId);
        await ExecuteAsync(
            """
            INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, current_floor,
              last_seq, started_at) VALUES ($1, $2, $3, 'descent', ARRAY['warrior'], $4, 0, $5, now())
            """, runId, playerId, FakeGodotProcess.Version, runStatus, lastSeq);
        await ExecuteAsync("INSERT INTO run_floors (run_id, floor, floor_seed, issued_at) VALUES ($1, 0, 11, now())", runId);
        await ExecuteAsync(
            """
            INSERT INTO run_steps (run_id, epoch, step_no, from_seq, to_seq, kind, status) VALUES ($1, 0, 0, 0, 1, 'genesis', 'Pending')
            """, runId);
        return new SeededRun(runId, playerId);
    }

    /// <summary>
    /// What an upload does for one action: the run_actions row (a snapshot-bearing one is a checkpoint and, after seq 1, closes
    /// a step) and, for a battle, its session. Hashes are "h&lt;seq&gt;" unless given.
    /// </summary>
    public async Task<int?> UploadAsync(SeededRun run, int seq, string type = "enter_room", bool snapshot = false,
        string? hash = null, int floor = 0, int epoch = 0)
    {
        var battle = type == RunActionTypes.Battle;
        await ExecuteAsync(
            """
            INSERT INTO run_actions (run_id, seq, floor, type, action, state_hash, snapshot, played_at, received_at)
            VALUES ($1, $2, $3, $4, $5::jsonb, $6, $7::jsonb, now(), now())
            """, run.RunId, seq, floor, type, $$"""{"type":"{{type}}","floor":{{floor}}}""", hash ?? $"h{seq}",
            snapshot ? """{"schemaVersion":1,"marker":1}""" : DBNull.Value);
        await ExecuteAsync("UPDATE runs SET last_seq = $2 WHERE run_id = $1", run.RunId, seq);
        if (type == RunActionTypes.NextFloor)
        {
            await ExecuteAsync("UPDATE run_floors SET end_seq = $3 WHERE run_id = $1 AND floor = $2", run.RunId, floor, seq);
        }

        if (battle)
        {
            var id = $"{run.RunId:D}/f{floor}/c{seq}";
            var conditions = new BattleSnapshot(2, id, "1234567890123", "fixture.encounter.duel",
                [new PartyMemberSnapshot(1, "fixture.character.duelist", 1, Hp: 50000)], ScalingId: "fixture.scaling", Depth: floor);
            var log = new ActionLog(2, [new ActionEntry(1, "P1", "Ability.Attack", "E1")], BattleOutcome.Victory,
                new string('a', 64));
            await ExecuteAsync(
                $$"""
                UPDATE run_actions SET action = '{"type":"battle","floor":{{floor}}}'::jsonb WHERE run_id = $1 AND seq = $2
                """, run.RunId, seq);
            await ExecuteAsync(
                """
                INSERT INTO battle_sessions (battle_id, run_id, run_seq, seed, ruleset_version, conditions, action_log, status,
                  submitted_at) VALUES ($1, $2, $3, 1234567890123, $4, $5::jsonb, $6::jsonb, 'Submitted', now())
                """, id, run.RunId, seq, FakeGodotProcess.Version, JsonSerializer.Serialize(conditions, RpgJson.Options),
                JsonSerializer.Serialize(log, RpgJson.Options));
        }

        // As the server cuts them (spec run-verify 2.6): a checkpoint closes a step, and so does a queued end (a death) without one.
        var queuedEnd = type == RunActionTypes.End && !snapshot;
        if ((!snapshot && !queuedEnd) || seq == 1)
        {
            return null;
        }

        var from = await ScalarAsync<int>("SELECT COALESCE(max(seq), 0) FROM run_actions WHERE run_id = $1 AND snapshot IS NOT NULL AND seq < $2",
            run.RunId, seq);
        var stepNo = await ScalarAsync<int>("SELECT COALESCE(max(step_no), -1) + 1 FROM run_steps WHERE run_id = $1", run.RunId);
        var kind = battle ? "battle" : type == RunActionTypes.End && !queuedEnd ? "end" : "segment";
        await ExecuteAsync(
            "INSERT INTO run_steps (run_id, epoch, step_no, from_seq, to_seq, kind, status) VALUES ($1, $2, $3, $4, $5, $6, 'Pending')",
            run.RunId, epoch, stepNo, from, seq, kind);
        return stepNo;
    }

    private long _paidUpTo;

    /// <summary>
    /// Pays what the verified prefix has reached so far (spec economy-split E3), standing in for the relay, the broker and the
    /// payout consumer: every <c>ActionVerified</c> outbox row written since the last call is split into one message per fact,
    /// with the headers the Kafka sink gives it, and handed to Economy's production consumer (<see cref="RunFactsHandler"/>) as
    /// one batch. The real path through Redpanda has its own tests (<c>PayoutConsumer_KilledAfterCommit</c>, Economy's suite).
    /// </summary>
    public async Task<IReadOnlyList<string>> DrainPayoutsAsync(CancellationToken ct)
    {
        var messages = new List<FactMessage>();
        await using (var command = Command(
            "SELECT seq, key, payload::text FROM outbox WHERE type = $1 AND seq > $2 ORDER BY seq",
            [Rpg.Contracts.Facts.FactTypes.ActionVerified, _paidUpTo]))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                _paidUpTo = reader.GetInt64(0);
                messages.AddRange(PayoutMessages(reader.GetString(1), reader.GetString(2), messages.Count));
            }
        }

        return messages.Count == 0 ? [] : await Payouts.HandleBatchAsync(messages, ct);
    }

    /// <summary>One outbox row of facts as the Kafka sink publishes it: one message per envelope, with its headers.</summary>
    public static IEnumerable<FactMessage> PayoutMessages(string key, string payloadJson, int offset = 0)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var envelopes = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().ToList()
            : [document.RootElement];
        var list = new List<FactMessage>();
        foreach (var envelope in envelopes)
        {
            var occurred = envelope.GetProperty("occurredAt").GetDateTimeOffset().ToUnixTimeMilliseconds();
            list.Add(new FactMessage("run.verified", "run.verified", 0, offset + list.Count, System.Text.Encoding.UTF8.GetBytes(key),
                System.Text.Encoding.UTF8.GetBytes(envelope.GetRawText()),
            [
                new("message-id", System.Text.Encoding.UTF8.GetBytes(envelope.GetProperty("eventId").GetGuid().ToString("D"))),
                new("fact-type", System.Text.Encoding.UTF8.GetBytes(envelope.GetProperty("type").GetString()!)),
                new("schema-version", "1"u8.ToArray()),
                new("occurred-at", System.Text.Encoding.UTF8.GetBytes(occurred.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            ]));
        }

        return list;
    }

    public static VerifyStepJob StepJobOf(SeededRun run, int stepNo, int epoch = 0) =>
        new(run.RunId, epoch, stepNo, FakeGodotProcess.Version, DateTimeOffset.UtcNow);

    /// <summary>The run's verified prefix, status, epoch and last_seq.</summary>
    public async Task<(string Status, int Epoch, int VerifiedSeq, int LastSeq)> RunStateAsync(SeededRun run)
    {
        await using var command = Command("SELECT status, epoch, verified_seq, last_seq FROM runs WHERE run_id = $1", [run.RunId]);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    // Runs' database. Economy's tables are read through Economy (SqlDatabase).

    private SqlDatabase Runs => _runs ??= new SqlDatabase(Data);

    private SqlDatabase? _runs;

    public Task<T?> ScalarAsync<T>(string sql, params object[] values) => Runs.ScalarAsync<T>(sql, values);

    /// <summary>The first column of every row, as a number.</summary>
    public Task<List<int>> IntsAsync(string sql, params object[] values) => Runs.IntsAsync(sql, values);

    /// <summary>The first column of every row, as text.</summary>
    public Task<List<string>> StringsAsync(string sql, params object[] values) => Runs.StringsAsync(sql, values);

    public Task ExecuteAsync(string sql, params object[] values) => Runs.ExecuteAsync(sql, values);

    private NpgsqlCommand Command(string sql, object[] values) => SqlDatabase.Command(Data, sql, values);

    public async Task<IDatabase> RedisAsync() =>
        (await ConnectionMultiplexer.ConnectAsync(_stack.RedisConnectionString)).GetDatabase();

    /// <summary>
    /// Starts the step consumer, the retry relay and (unless <paramref name="verdicts"/> is false) Runs' verdict consumer, and
    /// waits until the step consumer is attached to verify.steps.
    /// </summary>
    public async Task StartStepConsumerAsync(CancellationToken ct, bool verdicts = true)
    {
        if (verdicts)
        {
            await VerdictConsumer.StartAsync(ct);
        }

        await RetryRelay.StartAsync(ct);
        await StepConsumer.StartAsync(ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!State.Ready)
        {
            Assert.True(DateTime.UtcNow < deadline, "the step consumer did not become ready");
            await Task.Delay(100, ct);
        }

        // Runs' verdict consumer joins its own group (the broker's initial rebalance delay): a test that checks a step's status
        // right after the worker's commit would otherwise race it. A second harness of one group may get no partition at all,
        // so this waits a bounded time and never fails.
        var joined = DateTime.UtcNow.AddSeconds(15);
        while (verdicts && VerdictConsumer.Assigned.Count == 0 && DateTime.UtcNow < joined)
        {
            await Task.Delay(100, ct);
        }
    }

    private bool _disposed;

    /// <summary>Stops the consumers and disposes the services; safe to call twice (a test may stop a worker early).</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Metrics.Dispose();
        foreach (var service in new Microsoft.Extensions.Hosting.BackgroundService[] { StepConsumer, RetryRelay, VerdictConsumer, PayoutConsumer })
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await service.StopAsync(limit.Token);
            }
            catch (Exception)
            {
                // Never started, or crashed on purpose.
            }
        }

        var prefix = TopicPrefix;
        await Services.DisposeAsync();
        await EconomyServices.DisposeAsync();
        if (OwnsTopics)
        {
            await DeleteTopicsAsync(_stack.KafkaBootstrap, prefix);   // the shared broker caps partitions by memory
        }
    }

    /// <summary>Best effort: a second harness of the same group may still use them, so a failure is ignored.</summary>
    private static async Task DeleteTopicsAsync(string bootstrap, string prefix)
    {
        try
        {
            using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).SetLogHandler((_, _) => { }).Build();
            var topics = admin.GetMetadata(TimeSpan.FromSeconds(3)).Topics.Select(t => t.Topic)
                .Where(t => t.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (topics.Count > 0)
            {
                await admin.DeleteTopicsAsync(topics);
            }
        }
        catch (Exception)
        {
            // Unreachable, or already gone.
        }
    }
}

/// <summary>Collects the counters for one harness (the meters of its own IMeterFactories only).</summary>
public sealed class MetricsProbe : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly Dictionary<string, long> _counts = [];
    private readonly Dictionary<string, List<double>> _values = [];

    /// <param name="factory">The worker's and Runs' container.</param>
    /// <param name="economy">Economy's container (the payouts, spec economy-split PR 4b).</param>
    public MetricsProbe(IMeterFactory factory, IMeterFactory economy)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            // The worker's and, since spec economy-split E5, Runs' (the verdict applier's) instruments; Economy's (the payouts).
            if ((instrument.Meter.Name is WorkerMetrics.MeterName or RpgMetrics.MeterName && ReferenceEquals(instrument.Meter.Scope, factory))
                || (instrument.Meter.Name == EconomyMetrics.MeterName && ReferenceEquals(instrument.Meter.Scope, economy)))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument.Name, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            Add(instrument.Name + ".count", 1, tags);
            lock (_counts)
            {
                (_values.TryGetValue(instrument.Name, out var list) ? list : _values[instrument.Name] = []).Add(value);
            }
        });
        _listener.Start();
    }

    private void Add(string name, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var key = name + string.Concat(tags.ToArray().OrderBy(t => t.Key).Select(t => $"|{t.Key}={t.Value}"));
        lock (_counts)
        {
            _counts[key] = _counts.GetValueOrDefault(key) + value;
        }
    }

    /// <summary>The sum of <paramref name="name"/> for the label set, e.g. <c>Count("rpg.verify_jobs", "result=verified")</c>.</summary>
    public long Count(string name, params string[] labels)
    {
        lock (_counts)
        {
            return _counts.Where(kv => kv.Key.StartsWith(name + "|", StringComparison.Ordinal) || kv.Key == name)
                .Where(kv => labels.All(l => kv.Key.Contains("|" + l, StringComparison.Ordinal)))
                .Sum(kv => kv.Value);
        }
    }

    /// <summary>Every value recorded by the histogram <paramref name="name"/>, any labels.</summary>
    public IReadOnlyList<double> Values(string name)
    {
        lock (_counts)
        {
            return _values.TryGetValue(name, out var list) ? [.. list] : [];
        }
    }

    public void Dispose() => _listener.Dispose();
}

/// <summary>The job topics seen from outside, on one harness's prefix: produce a job, read what a topic holds, the lag.</summary>
public sealed class KafkaTools : IDisposable
{
    private readonly string _bootstrap;
    private readonly IProducer<string, byte[]> _producer;
    private readonly IAdminClient _admin;

    private KafkaTools(string bootstrap, string prefix)
    {
        _bootstrap = bootstrap;
        Prefix = prefix;
        _producer = new ProducerBuilder<string, byte[]>(new ProducerConfig
        {
            BootstrapServers = bootstrap, Acks = Acks.All, EnableIdempotence = true, Partitioner = VerifyKafka.KeyPartitioner,
        }).Build();
        _admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
    }

    public string Prefix { get; }

    /// <summary>Tools on <paramref name="worker"/>'s topics, which are created here (the worker would create them too).</summary>
    public static async Task<KafkaTools> OpenAsync(Stack stack, WorkerHarness worker)
    {
        var tools = new KafkaTools(stack.KafkaBootstrap, worker.TopicPrefix);
        var options = worker.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<KafkaOptions>>().Value;
        await VerifyKafka.EnsureTopicsAsync(tools._admin, options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            CancellationToken.None);
        return tools;
    }

    public string Topic(string name) => Prefix + name;

    /// <summary>The run fact topics and their dead-letter topics (Runs' outbox relay would create them).</summary>
    public async Task EnsureFactTopicsAsync(WorkerHarness worker)
    {
        var options = worker.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<KafkaOptions>>().Value;
        await VerifyKafka.EnsureFactTopicsAsync(_admin, options, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            CancellationToken.None);
    }

    /// <summary>A fact message as the outbox sink produced it (its key, body and headers).</summary>
    public Task<DeliveryResult<string, byte[]>> ProduceFactAsync(FactMessage message)
    {
        var headers = new Headers();
        foreach (var (name, value) in message.Headers)
        {
            headers.Add(name, value);
        }

        return ProduceAsync(message.Name, System.Text.Encoding.UTF8.GetString(message.Key!), message.Value, headers);
    }

    /// <summary>A step job as the outbox relay produces it: key runId:stepNo, a message-id, x-attempt 0.</summary>
    public Task<DeliveryResult<string, byte[]>> PublishStepAsync(VerifyStepJob job, int? partition = null, Headers? headers = null) =>
        ProduceAsync(VerifyTopics.Steps, VerifyTopics.Key(job.RunId, job.StepNo), VerifyKafka.Body(job),
            headers ?? VerifyKafka.Headers(Guid.NewGuid().ToString("D"), 0), partition);

    public Task<DeliveryResult<string, byte[]>> PublishRawStepAsync(byte[] body, string key = "poison", int? partition = null) =>
        ProduceAsync(VerifyTopics.Steps, key, body, VerifyKafka.Headers(Guid.NewGuid().ToString("D"), 0), partition);

    public async Task<DeliveryResult<string, byte[]>> ProduceAsync(string topic, string key, byte[] value, Headers headers,
        int? partition = null)
    {
        var message = new Message<string, byte[]> { Key = key, Value = value, Headers = headers };
        return partition is { } p
            ? await _producer.ProduceAsync(new TopicPartition(Topic(topic), new Partition(p)), message)
            : await _producer.ProduceAsync(Topic(topic), message);
    }

    /// <summary>Every message <paramref name="topic"/> holds (read with a group of its own), waiting up to <paramref name="wait"/> for <paramref name="atLeast"/>.</summary>
    public List<ConsumeResult<string, byte[]>> Read(string topic, TimeSpan? wait = null, int atLeast = 1)
    {
        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = _bootstrap, GroupId = "tools-" + Guid.NewGuid().ToString("N"), EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            IsolationLevel = IsolationLevel.ReadCommitted,   // what Runs reads: an open or aborted transaction is invisible
        }).Build();
        consumer.Subscribe(Topic(topic));
        var messages = new List<ConsumeResult<string, byte[]>>();
        var deadline = DateTime.UtcNow + (wait ?? TimeSpan.FromSeconds(10));
        var quiet = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(200));
            if (result?.Message is null)
            {
                if (messages.Count >= atLeast && DateTime.UtcNow - quiet > TimeSpan.FromMilliseconds(800))
                {
                    break;
                }

                continue;
            }

            quiet = DateTime.UtcNow;
            messages.Add(result);
        }

        consumer.Close();
        return messages;
    }

    /// <summary>Messages of the verifier group still unfinished on verify.steps (end minus committed, from the oldest kept).</summary>
    public async Task<long> LagAsync(string group = VerifyTopics.VerifierGroup, string topic = VerifyTopics.Steps)
    {
        var metadata = _admin.GetMetadata(Topic(topic), TimeSpan.FromSeconds(5));
        var tps = metadata.Topics.Single().Partitions.Select(p => new TopicPartition(Topic(topic), new Partition(p.PartitionId))).ToList();
        var ends = await _admin.ListOffsetsAsync(tps.Select(tp => new TopicPartitionOffsetSpec { TopicPartition = tp, OffsetSpec = OffsetSpec.Latest() }));
        var starts = await _admin.ListOffsetsAsync(tps.Select(tp => new TopicPartitionOffsetSpec { TopicPartition = tp, OffsetSpec = OffsetSpec.Earliest() }));
        var committed = Committed(Prefix + group, tps).ToDictionary(p => p.Partition.Value, p => p.Offset.Value);
        var startBy = starts.ResultInfos.ToDictionary(r => r.TopicPartitionOffsetError.Partition.Value, r => r.TopicPartitionOffsetError.Offset.Value);
        return ends.ResultInfos.Sum(r =>
        {
            var p = r.TopicPartitionOffsetError.Partition.Value;
            var from = Math.Max(committed.GetValueOrDefault(p, -1), startBy.GetValueOrDefault(p, 0));
            return Math.Max(0, r.TopicPartitionOffsetError.Offset.Value - from);
        });
    }

    /// <summary>The group's committed offset on one partition (-1 = none).</summary>
    public async Task<long> CommittedAsync(int partition, string group = VerifyTopics.VerifierGroup)
    {
        var tp = new TopicPartition(Topic(VerifyTopics.Steps), new Partition(partition));
        var offset = (await Task.Run(() => Committed(Prefix + group, [tp]))).Single().Offset.Value;
        return offset < 0 ? -1 : offset;
    }

    /// <summary>
    /// Committed offsets through an unsubscribed consumer of the group (it never joins it), as the API reads them: the admin
    /// client's ListConsumerGroupOffsetsAsync can crash the process natively (spec kafka-jobs 5.1).
    /// </summary>
    private List<TopicPartitionOffset> Committed(string group, IEnumerable<TopicPartition> partitions)
    {
        using var reader = new ConsumerBuilder<Ignore, Ignore>(new ConsumerConfig
        {
            BootstrapServers = _bootstrap, GroupId = group, EnableAutoCommit = false,
        }).Build();
        return reader.Committed(partitions, TimeSpan.FromSeconds(10));
    }

    /// <summary>Spec kafka-jobs F21: the broker forgets the group's offsets (as after offsets.retention with an idle group).</summary>
    public async Task DeleteGroupAsync(string group = VerifyTopics.VerifierGroup) =>
        await _admin.DeleteGroupsAsync([Prefix + group]);

    public async Task WaitUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? limit = null)
    {
        var deadline = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting for {what}");
            await Task.Delay(100);
        }
    }

    public static string? Header(ConsumeResult<string, byte[]> message, string name) => VerifyKafka.Header(message.Message.Headers, name);

    public void Dispose()
    {
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
        _admin.Dispose();
    }
}

/// <summary>
/// What the settlement tests feed <see cref="BattleSettler"/>: one battle to settle. It was the RabbitMQ battle job until
/// spec kafka-jobs K8 removed it from the contracts (since run-verify every battle verifies inside its step; only these
/// tests still name a single battle).
/// </summary>
public sealed record VerifyBattleJob(string BattleId, Guid RunId, int RunSeq, string RulesetVersion, DateTimeOffset SubmittedAt);

public sealed record SeededRun(Guid RunId, Guid PlayerId);

/// <summary>Plain SQL against one database (Runs' or Economy's), parameters by position.</summary>
public sealed class SqlDatabase(NpgsqlDataSource data)
{
    public NpgsqlDataSource Data => data;

    public async Task<T?> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var command = Command(data, sql, values);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }

    /// <summary>The first column of every row, as a number.</summary>
    public async Task<List<int>> IntsAsync(string sql, params object[] values) =>
        [.. (await StringsAsync(sql, values)).Select(int.Parse)];

    /// <summary>The first column of every row, as text.</summary>
    public async Task<List<string>> StringsAsync(string sql, params object[] values)
    {
        await using var command = Command(data, sql, values);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            rows.Add(reader.GetValue(0).ToString()!);
        }

        return rows;
    }

    public async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var command = Command(data, sql, values);
        await command.ExecuteNonQueryAsync();
    }

    public static NpgsqlCommand Command(NpgsqlDataSource data, string sql, object[] values)
    {
        var command = data.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }
}

internal sealed class StubEnvironment(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
{
    public string EnvironmentName { get; set; } = name;

    public string ApplicationName { get; set; } = "test";

    public string ContentRootPath { get; set; } = "";

    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
}
