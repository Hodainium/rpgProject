using Npgsql;
using Testcontainers.PostgreSql;
using Testcontainers.Redpanda;
using Testcontainers.Redis;

namespace Rpg.VerifierWorker.Tests.Infrastructure;

/// <summary>
/// Real Postgres, Redis and Kafka (Redpanda) in Docker, the same images as infra/docker-compose.yml. Docker is required: these
/// tests fail (not skip) without it, like the server's.
/// </summary>
public sealed class Stack : IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:16-alpine").Build();
    public RedisContainer Redis { get; } = new RedisBuilder("redis:7-alpine").Build();
    public RedpandaContainer Redpanda { get; } =
        new RedpandaBuilder("docker.redpanda.com/redpandadata/redpanda:v26.2.7").Build();   // spec kafka-jobs K1, pinned

    /// <summary>host:port of the broker; every harness isolates on a topic prefix of its own.</summary>
    public string KafkaBootstrap => $"{Redpanda.Hostname}:{Redpanda.GetMappedPublicPort(9092)}";

    public string RedisConnectionString => Redis.GetConnectionString() + ",abortConnect=false";

    public async ValueTask InitializeAsync() =>
        await Task.WhenAll(Postgres.StartAsync(), Redis.StartAsync(), StartBrokerAsync());

    /// <summary>
    /// Like infra/docker-compose.yml: auto-create off (spec kafka-jobs 2, "Startup"), so a misspelt or deleted topic is an
    /// error, never a new one-partition topic.
    /// </summary>
    private async Task StartBrokerAsync()
    {
        await Redpanda.StartAsync();
        var result = await Redpanda.ExecAsync(["rpk", "cluster", "config", "set", "auto_create_topics_enabled", "false"]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Redpanda config failed: {result.Stderr}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Postgres.DisposeAsync();
        await Redis.DisposeAsync();
        await Redpanda.DisposeAsync();
    }

    /// <summary>A new empty database in the shared Postgres container; returns its connection string.</summary>
    public async Task<string> NewDatabaseAsync()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(Postgres.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(Postgres.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

[CollectionDefinition(Name)]
public sealed class StackCollection : ICollectionFixture<Stack>
{
    public const string Name = "stack";
}
