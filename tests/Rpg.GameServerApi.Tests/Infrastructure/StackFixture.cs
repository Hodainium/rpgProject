using System.Net;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using Npgsql;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>
/// Real Postgres, Redis and Kafka in Docker, using the same images as infra/docker-compose.yml (the broker: <see cref="TestKafka"/>).
/// Redis is for the suites that link this file (Economy, Analytics); Runs uses none (spec read-optimization RS8).
/// Docker is required: these tests fail (not skip) without it (spec project-skeleton, Decisions 2).
/// </summary>
public sealed class StackFixture : IAsyncLifetime
{
    public const string PostgresImage = "postgres:16-alpine";
    public const string RedisImage = "redis:7-alpine";

    /// <summary>
    /// Spec apache-kafka AK4, AK6: the broker's address for other containers on <see cref="Network"/> (G11's schema registry keeps
    /// its schemas in a topic of this broker).
    /// </summary>
    public const string KafkaNetworkAddress = "kafka:19094";

    /// <summary>A Docker network of this fixture's own, which the broker joins under the alias <c>kafka</c>.</summary>
    public INetwork Network { get; } = new NetworkBuilder().Build();
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder(PostgresImage).Build();
    public RedisContainer Redis { get; } = new RedisBuilder(RedisImage).Build();
    public KafkaContainer Kafka { get; }

    public StackFixture() =>
        Kafka = TestKafka.Builder().WithNetwork(Network).WithListener(KafkaNetworkAddress).Build();

    public string PostgresConnectionString => Postgres.GetConnectionString();
    public string RedisConnectionString => Redis.GetConnectionString() + ",abortConnect=false";
    /// <summary>host:port of the broker. Every ApiFactory isolates on a topic prefix of its own.</summary>
    public string KafkaBootstrap => TestKafka.Bootstrap(Kafka);

    public async ValueTask InitializeAsync() =>
        await Task.WhenAll(Postgres.StartAsync(), Redis.StartAsync(), StartBrokerAsync());

    private async Task StartBrokerAsync()
    {
        await Network.CreateAsync();
        await Kafka.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Postgres.DisposeAsync();
        await Redis.DisposeAsync();
        await Kafka.DisposeAsync();
        await Network.DisposeAsync();
    }

    /// <summary>
    /// A new empty database in the shared Postgres container, so every run test migrates and writes on its own
    /// schema. Returns its connection string.
    /// </summary>
    public async Task<string> NewDatabaseAsync()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(PostgresConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(PostgresConnectionString) { Database = name }.ConnectionString;
    }

    /// <summary>Addresses where nothing listens, for "dependency unreachable" tests.</summary>
    public static class Unreachable
    {
        public static string Postgres => $"Host=127.0.0.1;Port={ClosedPort()};Username=postgres;Password=x;Timeout=2";
        public static string Redis => $"127.0.0.1:{ClosedPort()},abortConnect=false";
        public static string Kafka => $"127.0.0.1:{ClosedPort()}";
    }

    /// <summary>A port that was free a moment ago: bind to port 0, read the port, release it.</summary>
    public static int ClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

[CollectionDefinition(Name)]
public sealed class StackCollection : ICollectionFixture<StackFixture>
{
    public const string Name = "stack";
}
