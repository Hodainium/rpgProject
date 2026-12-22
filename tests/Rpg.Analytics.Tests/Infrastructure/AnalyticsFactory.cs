using System.Net.Http.Headers;
using Confluent.Kafka;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;

namespace Rpg.Analytics.Tests.Infrastructure;

/// <summary>
/// Hosts Rpg.Analytics in-process on a database of its own and a topic prefix of its own ("Testing": only these settings
/// apply). Tokens are <see cref="TestTokens"/>'s, as in the API tests. The refresher is off unless a test turns it on; tests
/// refresh with <see cref="RefreshAsync"/>. Redis keys live under the topic prefix too (<c>Analytics:RedisKeyPrefix</c>), so
/// instances that share a prefix share their leaderboards, as replicas of one deployment do.
/// </summary>
public sealed class AnalyticsFactory(string database, string kafka, string prefix, IReadOnlyDictionary<string, string?>? settings = null,
    string? redis = null)
    : WebApplicationFactory<Program>
{
    /// <summary>The prefix of this instance's Redis keys (3.7's <c>analytics:</c>, made unique per test).</summary>
    public string RedisKeyPrefix => $"{prefix}analytics:";

    public string Database => database;
    public string Prefix => prefix;
    public string KafkaBootstrap => kafka;

    /// <summary>Services a test adds or replaces (set before the first request or <c>Services</c> read).</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    /// <param name="economyTopics">Also create economy.facts and challenge.facts (spec analytics-economy: only the tests that read them
    /// from Kafka; the test broker's partitions are a budget every test of the run shares).</param>
    /// <param name="kafkaTopics">False: no topic at all (the tests that drive the projectors themselves and never read Kafka).</param>
    public static async Task<AnalyticsFactory> CreateAsync(StackFixture stack, string? prefix = null,
        IReadOnlyDictionary<string, string?>? settings = null, string? database = null, bool economyTopics = false,
        bool kafkaTopics = true)
    {
        var topics = prefix ?? $"a{Guid.NewGuid():N}.";
        if (kafkaTopics)
        {
            await Topics.EnsureAsync(stack.KafkaBootstrap, topics, economyTopics);
        }

        return new AnalyticsFactory(database ?? await stack.NewDatabaseAsync(), stack.KafkaBootstrap, topics, settings,
            stack.RedisConnectionString);
    }

    public FactProjector Projector => Services.GetRequiredService<FactProjector>();
    public FactConsumerHost<FactProjector> Consumer => Services.GetRequiredService<FactConsumerHost<FactProjector>>();

    /// <summary>Spec analytics-economy AE2: the economy and challenge handlers and the economy consumer.</summary>
    public EconomyFactProjector EconomyProjector => Services.GetRequiredService<EconomyFactProjector>();
    public ChallengeFactProjector ChallengeProjector => Services.GetRequiredService<ChallengeFactProjector>();
    public FactConsumerHost<EconomyFactProjector> EconomyConsumer => Services.GetRequiredService<FactConsumerHost<EconomyFactProjector>>();

    public Task<bool> RefreshAsync() => Services.GetRequiredService<ViewRefresher>().RefreshNowAsync(TestContext.Current.CancellationToken);

    public HttpClient ClientWith(params string[] roles)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestTokens.Issue("reader-" + string.Join('-', roles), roles).AccessToken);
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(config =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Analytics"] = database,
                ["Retention:Enabled"] = "false",   // spec data-retention: tests run a pass themselves (RetentionHost.RunPassAsync)
                ["ConnectionStrings:Redis"] = redis ?? StackFixture.Unreachable.Redis,
                ["Analytics:RedisKeyPrefix"] = RedisKeyPrefix,
                ["Kafka:BootstrapServers"] = kafka,
                ["Kafka:TopicPrefix"] = prefix,
                ["Kafka:SessionTimeoutMs"] = "6000",
                ["Auth:Authority"] = TestTokens.Issuer,
                ["Analytics:RefreshEnabled"] = "false",
                ["Analytics:MonitorInterval"] = "00:00:01",
                ["Analytics:DownBackoffStart"] = "00:00:00.200",
                ["Analytics:DownBackoffMax"] = "00:00:01",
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
            TestServices?.Invoke(services);
        });
    }

    /// <summary>The analytics database, for assertions.</summary>
    public NpgsqlDataSource Data => Services.GetRequiredService<NpgsqlDataSource>();

    /// <summary>Migrates (the startup migration runs in the background).</summary>
    public Task MigrateAsync() =>
        Services.GetRequiredService<AnalyticsMigrations>().EnsureMigratedAsync(TestContext.Current.CancellationToken);
}

/// <summary>The fact topics of a prefix, and producing a stream onto them as the API's relay would.</summary>
public static class Topics
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static KafkaOptions Options(string bootstrap, string prefix) => new()
    {
        BootstrapServers = bootstrap, TopicPrefix = prefix, FactPartitions = 3, FactDeadLetterPartitions = 1,
    };

    /// <param name="localRetention">Tiered topics (spec tiered-storage): only on a broker that has tiered storage.</param>
    public static async Task EnsureAsync(string bootstrap, string prefix, bool economy = false, TimeSpan? localRetention = null)
    {
        await Gate.WaitAsync();
        try
        {
            using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
            var options = Options(bootstrap, prefix);
            options.FactLocalRetention = localRetention;
            await VerifyKafka.EnsureFactTopicsAsync(admin, options, NullLogger.Instance, CancellationToken.None);
            if (!economy)
            {
                return;
            }

            // Spec analytics-economy: the topics Economy and Challenges create in a deployment, as their outboxes do.
            await VerifyKafka.EnsureTopicListAsync(admin, options,
                [
                    new JobTopic(Rpg.Contracts.Facts.EconomyFactTopics.EconomyFacts, options.FactPartitions, JobTopic.Forever, localRetention),
                    new JobTopic(Rpg.Contracts.Facts.ChallengeFactTopics.ChallengeFacts, options.FactPartitions, JobTopic.Forever, localRetention),
                ], NullLogger.Instance, CancellationToken.None);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Produces the facts in order, keyed by player (one partition per player, as the relay does).</summary>
    public static async Task ProduceAsync(string bootstrap, string prefix, IEnumerable<StreamFact> facts)
    {
        using var producer = new ProducerBuilder<byte[], byte[]>(KafkaClients.Producer(Options(bootstrap, prefix), "test-relay")).Build();
        foreach (var fact in facts)
        {
            await ProduceAsync(producer, prefix, fact.Topic, System.Text.Encoding.UTF8.GetBytes(fact.PlayerId.ToString("D")),
                fact.Value, fact.Headers(DateTimeOffset.UtcNow));
        }
    }

    public static Task<DeliveryResult<byte[], byte[]>> ProduceAsync(IProducer<byte[], byte[]> producer, string prefix,
        string topic, byte[] key, byte[] value, IEnumerable<KeyValuePair<string, byte[]>> headers)
    {
        var kafkaHeaders = new Headers();
        foreach (var header in headers)
        {
            kafkaHeaders.Add(header.Key, header.Value);
        }

        return producer.ProduceAsync(prefix + topic, new Message<byte[], byte[]> { Key = key, Value = value, Headers = kafkaHeaders });
    }

    /// <summary>Messages on a topic (all partitions), read from the start with a throwaway group.</summary>
    public static List<ConsumeResult<byte[], byte[]>> ReadAll(string bootstrap, string topic, int expected, TimeSpan timeout)
    {
        using var consumer = new ConsumerBuilder<byte[], byte[]>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = "reader-" + Guid.NewGuid().ToString("N"),
            AutoOffsetReset = AutoOffsetReset.Earliest, EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe(topic);
        var results = new List<ConsumeResult<byte[], byte[]>>();
        var deadline = DateTime.UtcNow + timeout;
        while (results.Count < expected && DateTime.UtcNow < deadline)
        {
            if (consumer.Consume(TimeSpan.FromMilliseconds(250)) is { Message: not null } result)
            {
                results.Add(result);
            }
        }

        consumer.Close();
        return results;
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
