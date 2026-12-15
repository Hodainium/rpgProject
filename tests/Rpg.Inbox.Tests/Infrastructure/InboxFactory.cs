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
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Inbox.Tests.Infrastructure;

/// <summary>
/// Hosts Rpg.Inbox in-process on a database and a topic prefix of its own ("Testing": only these settings apply). Tokens are
/// <see cref="TestTokens"/>'s. The consumer is off unless a test turns it on (<c>Inbox:ConsumerEnabled</c>); tests drive
/// <see cref="Handler"/> directly. The economy facts are produced by the tests, as Economy's relay would.
/// </summary>
public sealed class InboxFactory(string database, string kafka, string prefix, IReadOnlyDictionary<string, string?>? settings = null)
    : WebApplicationFactory<Program>
{
    public string Prefix => prefix;
    public string KafkaBootstrap => kafka;

    /// <summary>Services a test adds or replaces (set before the first request or <c>Services</c> read).</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    public static async Task<InboxFactory> CreateAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null,
        string? database = null, bool topics = false)
    {
        var prefix = $"i{Guid.NewGuid():N}.";
        if (topics)
        {
            await EconomyFactsTopic.EnsureAsync(stack.KafkaBootstrap, prefix);
        }

        return new InboxFactory(database ?? await stack.NewDatabaseAsync(), stack.KafkaBootstrap, prefix, settings);
    }

    public InboxFactsHandler Handler => Services.GetRequiredService<InboxFactsHandler>();
    public FactConsumerHost<InboxFactsHandler> Consumer => Services.GetRequiredService<FactConsumerHost<InboxFactsHandler>>();
    public NpgsqlDataSource Data => Services.GetRequiredService<NpgsqlDataSource>();

    public Task MigrateAsync() =>
        Services.GetRequiredService<InboxMigrations>().EnsureMigratedAsync(TestContext.Current.CancellationToken);

    /// <summary>A player's game client (the same id for the same name), as the game would call the Inbox through the proxy.</summary>
    public (GameServerClient Client, Guid PlayerId) Player(string name, params string[] roles)
    {
        var token = TestTokens.Issue(name, roles);
        // Plain bodies: the API's request decompression runs before its proxy, so the Inbox never receives a Brotli body.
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

    /// <summary>Hands the facts to the handler as one batch, as the consumer would.</summary>
    public Task<IReadOnlyList<string>> HandleAsync(params FactMessage[] facts) =>
        Handler.HandleBatchAsync(facts, TestContext.Current.CancellationToken);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await EconomyFactsTopic.DeleteAsync(kafka, prefix);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(config =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Inbox"] = database,
                ["Retention:Enabled"] = "false",   // spec data-retention: tests run a pass themselves (RetentionHost.RunPassAsync)
                ["Kafka:BootstrapServers"] = kafka,
                ["Kafka:TopicPrefix"] = prefix,
                ["Kafka:SessionTimeoutMs"] = "6000",
                ["Auth:Authority"] = TestTokens.Issuer,
                ["Inbox:ConsumerEnabled"] = "false",
                ["Inbox:MonitorInterval"] = "00:00:01",
                ["Inbox:DownBackoffStart"] = "00:00:00.200",
                ["Inbox:DownBackoffMax"] = "00:00:01",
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
}

/// <summary>The economy facts as Economy publishes them (envelope and headers, keyed by player), for the handler and the broker.</summary>
public static class EconomyFactsTopic
{
    public static async Task EnsureAsync(string bootstrap, string prefix)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        try
        {
            await admin.CreateTopicsAsync([
                new TopicSpecification { Name = prefix + EconomyFactTopics.EconomyFacts, NumPartitions = 2, ReplicationFactor = 1 },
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

    /// <summary>A fact on economy.facts, at a made-up position.</summary>
    public static FactMessage Message<T>(string type, Guid playerId, T payload, Guid? eventId = null, int schemaVersion = 1,
        DateTimeOffset? occurredAt = null, int offset = 0) where T : notnull
    {
        var id = eventId ?? Guid.NewGuid();
        var at = occurredAt ?? DateTimeOffset.UtcNow;
        var value = JsonSerializer.SerializeToUtf8Bytes(new FactEnvelope<T>(id, type, schemaVersion, at, playerId, Guid.Empty, payload),
            RpgJson.Options);
        return new FactMessage("t." + EconomyFactTopics.EconomyFacts, EconomyFactTopics.EconomyFacts, 0, offset,
            Encoding.UTF8.GetBytes(playerId.ToString("D")), value,
            [
                new(FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(id.ToString("D"))),
                new(FactTopics.TypeHeader, Encoding.UTF8.GetBytes(type)),
                new(FactTopics.SchemaVersionHeader, Encoding.UTF8.GetBytes(schemaVersion.ToString(CultureInfo.InvariantCulture))),
                new(FactTopics.OccurredAtHeader,
                    Encoding.UTF8.GetBytes(at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))),
            ]);
    }

    /// <summary>A completion mark (a boss battle's challenge paid to one party character), as Economy's payout writes it.</summary>
    public static FactMessage Mark(Guid playerId, string battleId, string challengeId, int gems, string? cycleKey = null,
        Guid? eventId = null, DateTimeOffset? occurredAt = null, string character = "warrior") =>
        Message(EconomyFactTypes.GemsCredited, playerId,
            new GemsCredited(gems, 100 + gems, GemsCreditedReasons.CompletionMark, challengeId, character, battleId, cycleKey, 1, 2),
            eventId, occurredAt: occurredAt);

    public static FactMessage Credit(Guid playerId, string reason, int gems, Guid? giftId = null, Guid? eventId = null) =>
        Message(EconomyFactTypes.GemsCredited, playerId,
            new GemsCredited(gems, 100 + gems, reason, null, null, null, null, null, 3, giftId), eventId);

    public static FactMessage Gift(Guid playerId, Guid giftId, int gems, string title = "A gift", Guid? eventId = null,
        DateTimeOffset? occurredAt = null) =>
        Message(EconomyFactTypes.GiftSent, playerId, new GiftSent(giftId, gems, title, "For you.", "developers"), eventId,
            occurredAt: occurredAt);

    public static FactMessage Claim(Guid playerId, Guid giftId, int gems, Guid? eventId = null) =>
        Credit(playerId, GemsCreditedReasons.GiftClaim, gems, giftId, eventId);

    /// <summary>Produces the facts onto the prefixed topic, keyed by player (as Economy's relay).</summary>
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
