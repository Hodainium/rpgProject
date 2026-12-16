using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Rpg.Contracts.Serialization;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>
/// Hosts the real server in-process with the dependency addresses a test chooses. The environment defaults to
/// "Testing" (skips appsettings.Development.json and user secrets, so only these settings apply); run tests use
/// "Development", with every setting they rely on given here (rate limits far above what a test does, unless the test sets
/// its own). Tokens (spec player-auth A13): the API trusts <see cref="TestTokens"/>'s in-process key in place of a realm's
/// JWKS, unless <see cref="RealIdentityProvider"/> is set (the Keycloak tests).
/// </summary>
public sealed class ApiFactory(string postgres, string redis, string kafka, string environment = "Testing",
    IReadOnlyDictionary<string, string?>? settings = null) : WebApplicationFactory<Program>
{
    /// <summary>
    /// Spec kafka-jobs 6: every factory has topics and groups of its own (a prefix), so tests never read each other's jobs.
    /// A test can set its own with the <c>Kafka:TopicPrefix</c> setting.
    /// </summary>
    public string TopicPrefix { get; } = settings?.GetValueOrDefault("Kafka:TopicPrefix") ?? $"t{Guid.NewGuid():N}.";

    public string KafkaBootstrap => kafka;

    /// <summary>Spec player-auth 6.2: validate against the realm at <c>Auth:Authority</c> (a real Keycloak), not the test key.</summary>
    public bool RealIdentityProvider { get; init; }

    /// <summary>
    /// Spec economy-split PR 4b: the Economy service as Runs reaches it (the run start and the fence) and as the game reaches it
    /// through the gateway (<see cref="GameClient"/>: the account session), a stand-in (the real service is tested in its own suite).
    /// </summary>
    public FakeEconomy Economy { get; } = new();

    /// <summary>
    /// Spec api-gateway: an HttpClient as the game has one, whose base URL is the gateway. The economy paths (the account session a
    /// fenced run start needs) are answered by <see cref="Economy"/>, as the gateway would route them; every other path by Runs. The
    /// gateway itself is tested in its own suite (<c>Rpg.Gateway.Tests</c>); <see cref="WebApplicationFactory{T}.CreateClient()"/>
    /// still reaches Runs alone.
    /// </summary>
    public HttpClient GameClient() => CreateDefaultClient(ClientOptions.BaseAddress, new EconomyEdge(Economy));

    /// <summary>The economy paths of the gateway's route table (spec api-gateway 3.1) go to the stand-in, the rest on to Runs.</summary>
    private sealed class EconomyEdge(FakeEconomy economy) : DelegatingHandler
    {
        private static readonly string[] EconomyPaths = ["/api/v1/account", "/api/v1/wallet", "/api/v1/cards", "/api/v1/packs", "/api/v1/economy"];
        private readonly HttpMessageInvoker _economy = new(economy.Handler());

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            EconomyPaths.Any(p => new Microsoft.AspNetCore.Http.PathString(request.RequestUri!.AbsolutePath).StartsWithSegments(p))
                ? _economy.SendAsync(request, cancellationToken)
                : base.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// A token for a test player, with this factory's id for the name (<see cref="PlayerIdFor"/>). Names listed under
    /// <c>Test:Admins</c> in this factory's settings carry the economy-admin and ops-admin realm roles (they replace the old
    /// <c>Auth:DevAdmins</c>).
    /// </summary>
    public TestToken TokenFor(string name) => TestTokens.Issue(name,
        settings?.Any(kv => kv.Key.StartsWith("Test:Admins:", StringComparison.Ordinal) && kv.Value == name) == true
            ? [PlayerAuth.EconomyAdminRole, PlayerAuth.OpsAdminRole]
            : [], playerId: PlayerIdFor(name));

    /// <summary>
    /// A random salt per factory: "alice" is a different player in every factory. Factories share one Redis, whose per-player
    /// keys (the current run, its summary) would otherwise leak from one test into the next, and the test order decides which
    /// (it follows the test assembly's path). Random, not a counter, so no id depends on the order again.
    /// </summary>
    public Guid PlayerSalt { get; } = Guid.NewGuid();

    /// <summary>The player id this factory's tokens carry for <paramref name="name"/>: use it wherever a test expects a player's id.</summary>
    public Guid PlayerIdFor(string name) => TestTokens.IdOf($"{PlayerSalt:N}|{name}");

    /// <summary>
    /// Deletes this factory's topics after the host stopped: the shared broker caps partitions by memory, and a full run starts
    /// hundreds of factories (12 partitions each).
    /// </summary>
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (settings?.ContainsKey("Kafka:TopicPrefix") != true)
        {
            await KafkaCleanup.DeleteTopicsAsync(kafka, TopicPrefix);   // a prefix the test chose may be shared: kept
        }
    }

    /// <summary>Waits until the server has created its job topics (KafkaConnection runs in the background).</summary>
    public async Task KafkaReadyAsync(TimeSpan? limit = null)
    {
        var connection = Services.GetRequiredService<Rpg.GameServerApi.Infrastructure.KafkaConnection>();
        var deadline = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(30));
        while (!connection.IsHealthy || !connection.FactTopicsReady)   // the fact topics are ensured apart (game-analytics G3)
        {
            Assert.True(DateTime.UtcNow < deadline, "the server's Kafka topics were not ready in time");
            await Task.Delay(100);
        }
    }

    public const string TestSeedSecret = "test-floor-seed-secret-0123456789abcdef";
    public const string TestRuleset = "4.7.2.stable.mono+0123456789abcdef";

    public static ApiFactory AllUp(StackFixture stack) =>
        new(stack.PostgresConnectionString, stack.RedisConnectionString, stack.KafkaBootstrap);

    /// <summary>The whole stack, a database of its own, Development, accepting only <see cref="TestRuleset"/>.</summary>
    public static async Task<ApiFactory> RunsAsync(StackFixture stack, string? redis = null,
        string environment = "Development", IReadOnlyDictionary<string, string?>? settings = null) =>
        new(await stack.NewDatabaseAsync(), redis ?? stack.RedisConnectionString, stack.KafkaBootstrap, environment,
            settings);

    /// <summary>Services a test adds or replaces (set before the first request or <c>Services</c> read).</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        // Spec observability F1: Program reads OTEL_* from builder.Configuration before Build(), where the app configuration
        // below is not visible yet; host settings are.
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            if (key.StartsWith("OTEL_", StringComparison.Ordinal))
            {
                builder.UseSetting(key, value);
            }
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(Rpg.GameServerApi.Economy.EconomyClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(Economy.Handler);
            // rpg-runs' client-credentials token from a stand-in token endpoint (required in Production, which some tests host).
            services.AddHttpClient(Rpg.Hosting.Auth.ClientCredentialsTokens.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(FakeEconomy.TokenEndpoint);
        });
        if (TestServices is { } testServices)
        {
            builder.ConfigureTestServices(testServices);
        }

        builder.ConfigureAppConfiguration(config =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = postgres,
                ["ConnectionStrings:Redis"] = redis,
                ["Kafka:BootstrapServers"] = kafka,
                ["Kafka:TopicPrefix"] = TopicPrefix,
                ["Kafka:Partitions"] = "4",
                ["Kafka:RetryPartitions"] = "2",
                ["Kafka:FactPartitions"] = "2",   // spec game-analytics G3 (12 in a deployment): keeps the test broker small
                ["Kafka:FactDeadLetterPartitions"] = "1",
                ["Kafka:VerdictPartitions"] = "2",   // spec economy-split E5 (16 in a deployment)
                ["Verify:StaleStepSweeperEnabled"] = "false",   // StaleStepTests drive the sweeper themselves
                ["Retention:Enabled"] = "false",   // spec data-retention: tests run a pass themselves (RetentionHost.RunPassAsync)
                ["Seeds:Secret"] = TestSeedSecret,
                ["Ruleset:AcceptAny"] = "false",
                ["Ruleset:Accepted:0"] = TestRuleset,
                ["Auth:Authority"] = TestTokens.Issuer,
                ["Economy:BaseUrl"] = "http://economy.test",   // spec economy-split E7: the stand-in above answers it
                ["Economy:TokenEndpoint"] = "http://keycloak.test/token",   // the stand-in token endpoint above, not the local Keycloak
                ["Economy:ClientSecret"] = "test-secret",
            };

            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                values[key] = value;
            }

            config.AddInMemoryCollection(values);
        });
        if (!RealIdentityProvider)
        {
            // The configuration the realm's discovery document would give, with the test key: no metadata fetch.
            builder.ConfigureTestServices(services => services.PostConfigure<JwtBearerOptions>(
                JwtBearerDefaults.AuthenticationScheme, jwt =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                    configuration.SigningKeys.Add(TestTokens.Key);
                    jwt.Configuration = configuration;
                    // The handler reads keys through its configuration manager (made from the authority before this runs).
                    jwt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                }));
        }
    }
}

public sealed record ReadyReport(string Status, List<ReadyCheck> Checks)
{
    public string StatusOf(string check) => Checks.Single(c => c.Name == check).Status;
}

public sealed record ReadyCheck(string Name, string Status, string? Description);

public static class ReadyProbe
{
    public static async Task<(HttpStatusCode Code, ReadyReport Report)> GetAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        var report = await response.Content.ReadFromJsonAsync<ReadyReport>(RpgJson.Options,
            TestContext.Current.CancellationToken);
        return (response.StatusCode, report!);
    }

    /// <summary>Polls /health/ready until the condition holds (connections are made in the background).</summary>
    public static async Task<(HttpStatusCode Code, ReadyReport Report)> WaitUntilAsync(
        HttpClient client, Func<ReadyReport, bool> condition, TimeSpan? timeout = null)
    {
        var deadline = Stopwatch.StartNew();
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        while (true)
        {
            var result = await GetAsync(client);
            if (condition(result.Report))
            {
                return result;
            }

            if (deadline.Elapsed > limit)
            {
                Assert.Fail($"Readiness condition not met within {limit}. Last report: {result.Report}");
            }

            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>Best-effort removal of one test's prefixed topics (an unreachable broker is simply skipped).</summary>
public static class KafkaCleanup
{
    public static async Task DeleteTopicsAsync(string bootstrap, string prefix)
    {
        try
        {
            using var admin = new Confluent.Kafka.AdminClientBuilder(new Confluent.Kafka.AdminClientConfig
            {
                BootstrapServers = bootstrap, SocketTimeoutMs = 3000,
            }).SetLogHandler((_, _) => { }).Build();
            var topics = admin.GetMetadata(TimeSpan.FromSeconds(3)).Topics.Select(t => t.Topic)
                .Where(t => t.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (topics.Count > 0)
            {
                await admin.DeleteTopicsAsync(topics);
            }
        }
        catch (Exception)
        {
            // Unreachable, or already gone: nothing to free.
        }
    }
}
