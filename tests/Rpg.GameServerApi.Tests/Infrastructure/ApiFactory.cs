using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Serialization;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>
/// Hosts the real server in-process with the dependency addresses a test chooses. The environment defaults to
/// "Testing" (skips appsettings.Development.json and user secrets, so only these settings apply); run tests use
/// "Development", where dev tokens are issued, with every setting they rely on given here (rate limits far above
/// what a test does, unless the test sets its own).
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
        while (!connection.IsHealthy)
        {
            Assert.True(DateTime.UtcNow < deadline, "the server's Kafka topics were not ready in time");
            await Task.Delay(100);
        }
    }

    public const string TestSeedSecret = "test-floor-seed-secret-0123456789abcdef";
    public const string TestRuleset = "4.7.2.stable.mono+0123456789abcdef";
    public const string TestSigningKey = "test-jwt-signing-key-0123456789abcdef";

    public static ApiFactory AllUp(StackFixture stack) =>
        new(stack.PostgresConnectionString, stack.RedisConnectionString, stack.KafkaBootstrap);

    /// <summary>The whole stack, a database of its own, Development, accepting only <see cref="TestRuleset"/>.</summary>
    public static async Task<ApiFactory> RunsAsync(StackFixture stack, string? redis = null,
        string environment = "Development", IReadOnlyDictionary<string, string?>? settings = null) =>
        new(await stack.NewDatabaseAsync(), redis ?? stack.RedisConnectionString, stack.KafkaBootstrap, environment,
            settings);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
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
                ["Verify:StaleStepSweeperEnabled"] = "false",   // StaleStepTests drive the sweeper themselves
                ["Seeds:Secret"] = TestSeedSecret,
                ["Ruleset:AcceptAny"] = "false",
                ["Ruleset:Accepted:0"] = TestRuleset,
                ["Auth:SigningKey"] = TestSigningKey,
                ["Auth:DevTokens"] = "true",
                ["Cards:Enabled"] = "false",   // spec card-collection: the card tests turn it on over their own fixtures

            };
            foreach (var bucket in new[] { "actions", "runs", "floors" })
            {
                values[$"RateLimit:Buckets:{bucket}:Capacity"] = "100000";
                values[$"RateLimit:Buckets:{bucket}:RefillPerSecond"] = "100000";
            }

            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                values[key] = value;
            }

            config.AddInMemoryCollection(values);
        });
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
