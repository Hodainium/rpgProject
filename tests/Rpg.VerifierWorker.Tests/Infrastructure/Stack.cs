using Npgsql;
using Rpg.GameServerApi.Tests.Infrastructure;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;

namespace Rpg.VerifierWorker.Tests.Infrastructure;

/// <summary>
/// Real Postgres and Kafka in Docker (the broker: <see cref="TestKafka"/>), the same images as infra/docker-compose.yml. Docker is required: these
/// tests fail (not skip) without it, like the server's.
/// </summary>
public sealed class Stack : IAsyncLifetime
{
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder("postgres:16-alpine").Build();
    public KafkaContainer Kafka { get; } = TestKafka.Builder().Build();

    /// <summary>host:port of the broker; every harness isolates on a topic prefix of its own.</summary>
    public string KafkaBootstrap => TestKafka.Bootstrap(Kafka);

    public async ValueTask InitializeAsync() =>
        await Task.WhenAll(Postgres.StartAsync(), Kafka.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await Postgres.DisposeAsync();
        await Kafka.DisposeAsync();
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
