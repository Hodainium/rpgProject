using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Verification;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Challenges.Tests.Infrastructure;

/// <summary>
/// Hosts Rpg.Challenges in-process on a database and a topic prefix of its own ("Testing": only these settings apply, nothing is
/// seeded). Tokens are <see cref="TestTokens"/>'s. The consumer is off unless a test turns it on (<c>Challenges:ConsumerEnabled</c>);
/// tests drive <see cref="Handler"/> directly. The run facts are produced by the tests, as Runs' relay would.
/// </summary>
public sealed class ChallengesFactory(string database, string kafka, string prefix, IReadOnlyDictionary<string, string?>? settings = null)
    : WebApplicationFactory<Program>
{
    public string Prefix => prefix;
    public string KafkaBootstrap => kafka;

    /// <summary>Services a test adds or replaces (set before the first request or <c>Services</c> read).</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    public static async Task<ChallengesFactory> CreateAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null,
        string? database = null, bool topics = false)
    {
        var prefix = $"c{Guid.NewGuid():N}.";
        if (topics)
        {
            await RunFacts.EnsureTopicAsync(stack.KafkaBootstrap, prefix);
        }

        return new ChallengesFactory(database ?? await stack.NewDatabaseAsync(), stack.KafkaBootstrap, prefix, settings);
    }

    public ChallengeFactsHandler Handler => Services.GetRequiredService<ChallengeFactsHandler>();
    public FactConsumerHost<ChallengeFactsHandler> Consumer => Services.GetRequiredService<FactConsumerHost<ChallengeFactsHandler>>();
    public NpgsqlDataSource Data => Services.GetRequiredService<NpgsqlDataSource>();

    public Task MigrateAsync() =>
        Services.GetRequiredService<ChallengeMigrations>().EnsureMigratedAsync(TestContext.Current.CancellationToken);

    /// <summary>
    /// Migrated, the cutover moved to 2020 (so facts of any time in a test count), the reward rules and a catalog in force from
    /// 2020: the state of a service seeded long ago.
    /// </summary>
    public async Task ReadyAsync(IReadOnlyList<ChallengeEntry> entries, IReadOnlyList<string>? partyPool = null,
        IReadOnlyDictionary<string, int>? rules = null)
    {
        await MigrateAsync();
        await ExecuteAsync("UPDATE challenge_cutover SET enabled_at = '2020-01-01T00:00:00Z' WHERE id = 1");
        foreach (var (rule, amount) in rules ?? new Dictionary<string, int> { ["standard"] = 100 })
        {
            await AddRuleAsync(rule, amount, Epoch);
        }

        await AddCatalogAsync(entries, Epoch, partyPool);
    }

    public static readonly DateTimeOffset Epoch = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A catalog version in force from <paramref name="from"/> (written as the admin PUT writes it, at a chosen time).</summary>
    public async Task<int> AddCatalogAsync(IReadOnlyList<ChallengeEntry> entries, DateTimeOffset from, IReadOnlyList<string>? partyPool = null)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await Data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var response = await ChallengeStore.InsertCatalogAsync(connection, transaction,
            new ChallengeCatalogRequest(entries, partyPool ?? Classes), "test", from, ct);
        await transaction.CommitAsync(ct);
        return response.Version;
    }

    public async Task AddRuleAsync(string ruleId, int amount, DateTimeOffset from)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await Data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ChallengeStore.InsertRuleAsync(connection, transaction, ruleId, new ChallengeRewardRuleRequest("gems", amount), "test", from, ct);
        await transaction.CommitAsync(ct);
    }

    public static readonly IReadOnlyList<string> Classes = ["warrior", "cleric", "rogue", "mage", "lich", "ranger"];

    /// <summary>A player's game client (the same id for the same name), as the game would call Challenges through the proxy.</summary>
    public (GameServerClient Client, Guid PlayerId) Player(string name, params string[] roles)
    {
        var token = TestTokens.Issue(name, roles);
        return (new GameServerClient(CreateClient(), token.AccessToken, new UploadCompression(Enabled: false)), Guid.Parse(token.PlayerId));
    }

    /// <summary>An HTTP client with a token of <paramref name="client"/> (a service client's, not a player's).</summary>
    public HttpClient Service(string client, params string[] roles)
    {
        var http = CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestTokens.Issue("svc-" + client, roles, client: client).AccessToken);
        return http;
    }

    public async Task<T> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var command = Data.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    public async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var command = Data.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A player's counter in a cycle (0 when there is none).</summary>
    public async Task<long> ProgressAsync(Guid playerId, string challengeId, string cycleKey = ChallengeCycles.Once)
    {
        await using var command = Data.CreateCommand(
            "SELECT value FROM challenge_progress WHERE player_id = $1 AND challenge_id = $2 AND cycle_key = $3");
        foreach (var value in new object[] { playerId, challengeId, cycleKey })
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) is long v ? v : 0;
    }

    public Task<long> CountAsync(string sql, params object[] values) => ScalarAsync<long>(sql, values);

    /// <summary>The ChallengeCompleted envelopes in the outbox, oldest first.</summary>
    public async Task<IReadOnlyList<FactEnvelope<ChallengeCompleted>>> OutboxAsync()
    {
        var facts = new List<FactEnvelope<ChallengeCompleted>>();
        await using var command = Data.CreateCommand("SELECT payload::text FROM challenge_outbox ORDER BY seq");
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            facts.Add(JsonSerializer.Deserialize<FactEnvelope<ChallengeCompleted>>(reader.GetString(0), RpgJson.Options)!);
        }

        return facts;
    }

    /// <summary>Hands the facts to the handler as one batch, as the consumer would.</summary>
    /// <summary>
    /// The service's clock: the system's unless a test pins it. Spec data-retention DR7: a fact is counted only while its cycle is
    /// open, so a test whose facts carry a fixed date pins the clock inside that cycle.
    /// </summary>
    public TestClock Clock { get; } = new();

    public Task<IReadOnlyList<string>> HandleAsync(params FactMessage[] facts) =>
        Handler.HandleBatchAsync(facts, TestContext.Current.CancellationToken);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await RunFacts.DeleteAsync(kafka, prefix);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(config =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Challenges"] = database,
                ["Retention:Enabled"] = "false",   // spec data-retention: tests run a pass themselves (RetentionHost.RunPassAsync)
                ["Kafka:BootstrapServers"] = kafka,
                ["Kafka:TopicPrefix"] = prefix,
                ["Kafka:SessionTimeoutMs"] = "6000",
                ["Kafka:FactPartitions"] = "2",
                ["Kafka:FactDeadLetterPartitions"] = "1",
                ["Auth:Authority"] = TestTokens.Issuer,
                ["Challenges:ConsumerEnabled"] = "false",
                ["Challenges:MonitorInterval"] = "00:00:01",
                ["Challenges:DownBackoffStart"] = "00:00:00.200",
                ["Challenges:DownBackoffMax"] = "00:00:01",
            };
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                values[key] = value;
            }

            config.AddInMemoryCollection(values);
        });
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                configuration.SigningKeys.Add(TestTokens.Key);
                jwt.Configuration = configuration;
                jwt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
            services.AddSingleton<TimeProvider>(Clock);
            TestServices?.Invoke(services);
        });
    }
}

/// <summary>The verified run facts as Runs publishes them on run.verified (envelope and headers, keyed by run), for the handler and the broker.</summary>
public static class RunFacts
{
    public static async Task EnsureTopicAsync(string bootstrap, string prefix)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        try
        {
            await admin.CreateTopicsAsync([
                new TopicSpecification { Name = prefix + FactTopics.RunVerified, NumPartitions = 2, ReplicationFactor = 1 },
            ]);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.TopicAlreadyExists or ErrorCode.NoError))
        {
            // Already there.
        }
    }

    public static async Task DeleteAsync(string bootstrap, string prefix)
    {
        try
        {
            using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap, SocketTimeoutMs = 3000 })
                .SetLogHandler((_, _) => { }).Build();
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

    /// <summary>A fact on run.verified, at a made-up position.</summary>
    public static FactMessage Message<T>(string type, Guid playerId, Guid runId, T payload, Guid? eventId = null, int schemaVersion = 1,
        DateTimeOffset? occurredAt = null, int offset = 0) where T : notnull
    {
        var id = eventId ?? Guid.NewGuid();
        var at = occurredAt ?? DateTimeOffset.UtcNow;
        var value = JsonSerializer.SerializeToUtf8Bytes(new FactEnvelope<T>(id, type, schemaVersion, at, playerId, runId, payload),
            RpgJson.Options);
        return new FactMessage("t." + FactTopics.RunVerified, FactTopics.RunVerified, 0, offset,
            Encoding.UTF8.GetBytes(runId.ToString("D")), value,
            [
                new(FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(id.ToString("D"))),
                new(FactTopics.TypeHeader, Encoding.UTF8.GetBytes(type)),
                new(FactTopics.SchemaVersionHeader, Encoding.UTF8.GetBytes(schemaVersion.ToString(CultureInfo.InvariantCulture))),
                new(FactTopics.OccurredAtHeader,
                    Encoding.UTF8.GetBytes(at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))),
            ]);
    }

    /// <summary>A verified battle with its kills (enemy id, count), received at <paramref name="receivedAt"/>.</summary>
    public static FactMessage Kills(Guid playerId, Guid runId, int seq, IReadOnlyList<(string Enemy, int Count)> kills,
        DateTimeOffset? receivedAt = null, DateTimeOffset? runStartedAt = null, Guid? eventId = null)
    {
        var at = receivedAt ?? DateTimeOffset.UtcNow;
        var facts = new BattleFacts("encounter.test", [], ["warrior"], null, [.. kills.Select(k => new KillCount(k.Enemy, k.Count))]);
        return Message(FactTypes.ActionVerified, playerId, runId,
            new ActionVerified(0, seq, 1, new RunAction(RunActionTypes.Battle, 1), at, at, at, facts, BattleOutcome.Victory,
                RunStartedAt: runStartedAt ?? at.AddMinutes(-5)),
            eventId ?? FactIds.Verified(runId, seq));
    }

    /// <summary>A verified action that held milestones.</summary>
    public static FactMessage Milestones(Guid playerId, Guid runId, int seq, IReadOnlyList<string> milestones, DateTimeOffset? receivedAt = null)
    {
        var at = receivedAt ?? DateTimeOffset.UtcNow;
        return Message(FactTypes.ActionVerified, playerId, runId,
            new ActionVerified(0, seq, 1, new RunAction("buy", 1), at, at, at, Milestones: milestones, RunStartedAt: at.AddMinutes(-5)),
            FactIds.Verified(runId, seq));
    }

    /// <summary>Spec daily-challenges: a verified action with the run stats its replay counted (null: a verifier without stats).</summary>
    public static FactMessage Stats(Guid playerId, Guid runId, int seq, IReadOnlyList<(string Stat, int Count)>? stats,
        DateTimeOffset? receivedAt = null)
    {
        var at = receivedAt ?? DateTimeOffset.UtcNow;
        return Message(FactTypes.ActionVerified, playerId, runId,
            new ActionVerified(0, seq, 1, new RunAction("buy", 1), at, at, at, RunStartedAt: at.AddMinutes(-5),
                Stats: stats is null ? null : [.. stats.Select(s => new StatCount(s.Stat, s.Count))]),
            FactIds.Verified(runId, seq));
    }

    /// <summary>A verified run.</summary>
    public static FactMessage Run(Guid playerId, Guid runId, RunStatus status, IReadOnlyList<string> party, int floor,
        IReadOnlyList<string>? chapters = null, DateTimeOffset? endedAt = null, string structure = "run.the_descent",
        DateTimeOffset? startedAt = null)
    {
        var ended = endedAt ?? DateTimeOffset.UtcNow;
        return Message(FactTypes.RunVerified, playerId, runId,
            new RunVerified(status, "ruleset", party, 100, floor, 50, startedAt ?? ended.AddMinutes(-30), ended.AddSeconds(5),
                chapters ?? [], ended, structure),
            FactIds.RunVerified(runId));
    }

    /// <summary>Produces the facts onto the prefixed topic, keyed by run (as Runs' relay).</summary>
    public static async Task ProduceAsync(string bootstrap, string prefix, IEnumerable<FactMessage> messages)
    {
        using var producer = new ProducerBuilder<byte[], byte[]>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        foreach (var message in messages)
        {
            var headers = new Headers();
            foreach (var header in message.Headers)
            {
                headers.Add(header.Key, header.Value);
            }

            await producer.ProduceAsync(prefix + message.Name,
                new Message<byte[], byte[]> { Key = message.Key!, Value = message.Value, Headers = headers });
        }
    }
}

/// <summary>Polls a condition (the consumer runs in the background).</summary>
public static class Eventually
{
    public static async Task TrueAsync(Func<Task<bool>> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting until {what}");
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>A clock a test can pin (<see cref="Now"/>); the system's time while it is null.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset? Now { get; set; }

    public override DateTimeOffset GetUtcNow() => Now ?? System.GetUtcNow();
}
