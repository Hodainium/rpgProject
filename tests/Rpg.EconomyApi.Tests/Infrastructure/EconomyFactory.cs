using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.EconomyApi;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;

namespace Rpg.EconomyApi.Tests.Infrastructure;

/// <summary>
/// Hosts Rpg.EconomyApi in-process on a database of its own ("Testing": only these settings apply). Tokens are
/// <see cref="TestTokens"/>'s. Runs is <see cref="FakeRuns"/> (what the orphan check hears is the test's choice). The run-facts
/// consumer is off unless a test turns it on (<c>EconomyRuns:Enabled</c>); tests drive <see cref="Handler"/> directly.
/// </summary>
public sealed class EconomyFactory(string database, string redis, string kafka, string prefix,
    IReadOnlyDictionary<string, string?>? settings = null) : WebApplicationFactory<Program>
{
    public const string RunsService = "rpg-runs";

    public string Prefix => prefix;
    public string KafkaBootstrap => kafka;

    /// <summary>Services a test adds or replaces (set before the first request or <c>Services</c> read).</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    public static async Task<EconomyFactory> CreateAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null,
        string? database = null, string? redis = null, bool topics = false)
    {
        var prefix = $"e{Guid.NewGuid():N}.";
        if (topics)
        {
            await KafkaFacts.EnsureTopicsAsync(stack.KafkaBootstrap, prefix);
        }

        return new EconomyFactory(database ?? await stack.NewDatabaseAsync(), redis ?? stack.RedisConnectionString,
            stack.KafkaBootstrap, prefix, settings);
    }

    public FakeRuns Runs => Services.GetRequiredService<FakeRuns>();
    public RunFactsHandler Handler => Services.GetRequiredService<RunFactsHandler>();
    public RunLockFactsHandler LockHandler => Services.GetRequiredService<RunLockFactsHandler>();
    public FactConsumerHost<RunFactsHandler> Consumer => Services.GetRequiredService<FactConsumerHost<RunFactsHandler>>();
    public NpgsqlDataSource Data => Services.GetRequiredService<NpgsqlDataSource>();

    public Task MigrateAsync() =>
        Services.GetRequiredService<EconomyMigrations>().EnsureMigratedAsync(TestContext.Current.CancellationToken);

    /// <summary>A player's game client (the same id for the same name), as the game would call Economy through the proxy.</summary>
    public (GameServerClient Client, Guid PlayerId) Player(string name, params string[] roles)
    {
        var token = TestTokens.Issue(name, roles);
        return (new GameServerClient(CreateClient(), token.AccessToken), Guid.Parse(token.PlayerId));
    }

    /// <summary>An HTTP client with Runs' service token (client <c>rpg-runs</c>, role <c>economy-internal</c>), or other roles.</summary>
    public HttpClient Service(string client = RunsService, params string[] roles)
    {
        var http = CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestTokens.Issue("svc-" + client, roles.Length == 0 ? [PlayerAuth.EconomyInternalRole] : roles, client: client).AccessToken);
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

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await KafkaCleanup.DeleteTopicsAsync(kafka, prefix);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(config =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Economy"] = database,
                ["Retention:Enabled"] = "false",   // spec data-retention: tests run a pass themselves (RetentionHost.RunPassAsync)
                ["ConnectionStrings:Redis"] = redis,
                ["Kafka:BootstrapServers"] = kafka,
                ["Kafka:TopicPrefix"] = prefix,
                ["Kafka:SessionTimeoutMs"] = "6000",
                ["Kafka:FactPartitions"] = "2",   // economy.facts, created by every host (spec economy-split PR 5): a small test broker
                ["Auth:Authority"] = TestTokens.Issuer,
                ["Runs:BaseUrl"] = "http://runs.test",
                ["EconomyRuns:Enabled"] = "false",
                ["EconomyRuns:LocksEnabled"] = "false",
                ["EconomyGrants:Enabled"] = "false",   // spec challenges J12: the grant consumer runs only in the tests that turn it on
                ["Monitors:Interval"] = "00:00:01",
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
            services.AddSingleton<FakeRuns>();
            services.AddSingleton<RunsClient>(sp => sp.GetRequiredService<FakeRuns>());
            TestServices?.Invoke(services);
        });
    }
}

/// <summary>Runs as the orphan check hears it: every run exists unless the test says otherwise. Counts the calls.</summary>
public sealed class FakeRuns(IHttpClientFactory clients, RunsTokens tokens, IOptions<RunsOptions> options, ILogger<RunsClient> logger)
    : RunsClient(clients, tokens, options, logger)
{
    private int _calls;

    public Func<Guid, RunLookup> Answer { get; set; } = _ => RunLookup.Exists;

    public int Calls => Volatile.Read(ref _calls);

    public override Task<RunLookup> LookUpAsync(Guid runId, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(Answer(runId));
    }
}

/// <summary>The run facts, as Runs publishes them (envelope and headers), for the handler and the broker.</summary>
public static class KafkaFacts
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static KafkaOptions Options(string bootstrap, string prefix) => new()
    {
        BootstrapServers = bootstrap, TopicPrefix = prefix, FactPartitions = 2, FactDeadLetterPartitions = 1,
    };

    public static async Task EnsureTopicsAsync(string bootstrap, string prefix)
    {
        await Gate.WaitAsync();
        try
        {
            using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
            await VerifyKafka.EnsureFactTopicsAsync(admin, Options(bootstrap, prefix), NullLogger.Instance, CancellationToken.None);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>A fact message on its topic (unprefixed name), at a made-up position.</summary>
    public static FactMessage Message<T>(string type, Guid playerId, Guid runId, T payload, Guid? eventId = null, int schemaVersion = 1,
        DateTimeOffset? occurredAt = null, int offset = 0) where T : notnull
    {
        var id = eventId ?? Guid.NewGuid();
        var at = occurredAt ?? DateTimeOffset.UtcNow;
        var value = JsonSerializer.SerializeToUtf8Bytes(new FactEnvelope<T>(id, type, schemaVersion, at, playerId, runId, payload),
            RpgJson.Options);
        var topic = FactTypes.TopicOf(type);
        return new FactMessage("t." + topic, topic, 0, offset, Encoding.UTF8.GetBytes(playerId.ToString("D")), value,
        [
            new(FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(id.ToString("D"))),
            new(FactTopics.TypeHeader, Encoding.UTF8.GetBytes(type)),
            new(FactTopics.SchemaVersionHeader, Encoding.UTF8.GetBytes(schemaVersion.ToString(CultureInfo.InvariantCulture))),
            new(FactTopics.OccurredAtHeader,
                Encoding.UTF8.GetBytes(at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))),
        ]);
    }

    /// <summary>A verified battle (a boss win by default) as Runs' ActionVerified.</summary>
    public static FactMessage Verified(Guid playerId, Guid runId, int seq, BattleFacts? facts, BattleOutcome? outcome = BattleOutcome.Victory,
        DateTimeOffset? receivedAt = null, Guid? eventId = null)
    {
        var battleId = $"{runId:D}/f1/c{seq}";
        var conditions = new BattleSnapshot(2, battleId, "42", facts?.EncounterId ?? "enc.boss",
            [new PartyMemberSnapshot(1, "warrior", 1)], Depth: 1);
        var action = new RunAction(RunActionTypes.Battle, 1, Cell: seq,
            Battle: new BattleSubmission(battleId, conditions, new ActionLog(2, [], outcome ?? BattleOutcome.Victory, new string('0', 64))));
        var received = receivedAt ?? DateTimeOffset.UtcNow;
        return Message(FactTypes.ActionVerified, playerId, runId,
            new ActionVerified(0, seq, 1, action, received, received, received, facts, facts is null ? null : outcome), eventId);
    }

    public static FactMessage Started(Guid playerId, Guid runId) =>
        Message(FactTypes.RunStarted, playerId, runId, new RunStarted("ruleset", "run.the_descent", ["warrior"], DateTimeOffset.UtcNow));

    public static FactMessage Ended(Guid playerId, Guid runId, RunStatus status = RunStatus.Won) =>
        Message(FactTypes.RunEnded, playerId, runId, new RunEnded(status, 0, 5, 5, 3, DateTimeOffset.UtcNow));

    /// <summary>Produces messages onto the prefixed topics, keyed by player (as Runs' relay).</summary>
    public static async Task ProduceAsync(string bootstrap, string prefix, IEnumerable<FactMessage> messages)
    {
        using var producer = new ProducerBuilder<byte[], byte[]>(KafkaClients.Producer(Options(bootstrap, prefix), "test-relay")).Build();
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

/// <summary>Best-effort removal of one test's prefixed topics.</summary>
public static class KafkaCleanup
{
    public static async Task DeleteTopicsAsync(string bootstrap, string prefix)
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
