using System.Diagnostics;
using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Migrations;

namespace Rpg.Hosting.Tests.Infrastructure;

/// <summary>
/// A second, dummy service (spec economy-split 6, PR 1): it keeps a ledger of the facts it consumed, parks into
/// <c>ledger_parked</c> (not analytics' <c>parked_events</c>) and writes its own outbox, <c>ledger_outbox</c>. Nothing in it is
/// analytics' or Runs': what passes here is the shared code's behaviour.
/// </summary>
public sealed class LedgerMigrations(NpgsqlDataSource dataSource)
    : EmbeddedMigrationRunner(dataSource, Scripts, 0x6C65646765720001, NullLogger.Instance)
{
    private static readonly IReadOnlyList<(string Name, string Sql)> Scripts =
    [
        ("0001_ledger.sql",
            """
            CREATE TABLE ledger (event_id uuid PRIMARY KEY, topic text NOT NULL, value text NOT NULL);
            CREATE TABLE ledger_parked (
              event_id uuid PRIMARY KEY, topic text NOT NULL, partition int NOT NULL, "offset" bigint NOT NULL, type text,
              key text, value bytea NOT NULL, headers jsonb NOT NULL, reason text NOT NULL, attempts int NOT NULL,
              parked_at timestamptz NOT NULL DEFAULT now());
            CREATE TABLE ledger_outbox (
              id uuid PRIMARY KEY, seq bigint GENERATED ALWAYS AS IDENTITY, destination text NOT NULL, topic text NOT NULL,
              key text NOT NULL, type text NOT NULL, payload jsonb NOT NULL, traceparent text,
              created_at timestamptz NOT NULL DEFAULT now(), published_at timestamptz, leased_until timestamptz,
              attempts int NOT NULL DEFAULT 0, dead_lettered_at timestamptz, dead_letter_reason text, lease_token uuid);
            """),
        // Spec data-retention DR6: the watermark, and an effect that is not the receipt (ledger is both today), so a test can purge
        // the receipts and see whether the effect happens again.
        ("0002_watermark.sql",
            """
            CREATE TABLE ledger_consumer_offsets (
              group_name text NOT NULL, topic text NOT NULL, partition int NOT NULL, applied_offset bigint NOT NULL,
              updated_at timestamptz NOT NULL, PRIMARY KEY (group_name, topic, partition));
            CREATE TABLE ledger_effects (topic text PRIMARY KEY, applied bigint NOT NULL);
            """),
        // Spec topic-ids TI1: as each service's own migration, a nullable column added to a table that has rows already.
        ("0003_topic_ids.sql", "ALTER TABLE ledger_consumer_offsets ADD COLUMN topic_id text;"),
    ];
}

/// <summary>
/// Stores each message's value under its event id (<c>ON CONFLICT DO NOTHING</c>: a redelivery is a duplicate). A value
/// <c>poison</c> is wrong in itself; <see cref="FailureHook"/> injects any other failure (a database that is down, a constraint).
/// </summary>
public sealed class LedgerHandler(NpgsqlDataSource dataSource, LedgerMigrations migrations) : IFactHandler
{
    public Func<FactMessage, Exception?>? FailureHook { get; set; }

    public int AfterCommits;

    /// <summary>The after-commit work fails (a Redis that is down): the redrive must still count the row as redriven.</summary>
    public bool AfterCommitThrows { get; set; }

    public Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct) =>
        HandleBatchAsync(batch, NoFactWatermark.Instance, ct);

    /// <summary>As every service's handler (spec data-retention DR6): the gate first, skip what it names, advance before the commit.</summary>
    public async Task<IReadOnlyList<string>> HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var gate = await watermark.BeginAsync(connection, transaction, batch, ct);
        var results = new List<string>(batch.Count);
        foreach (var message in batch)
        {
            results.Add(gate.Applied(message) ? FactResults.Duplicate : await StoreAsync(connection, transaction, message, ct));
        }

        await gate.AdvanceAsync(ct);
        await transaction.CommitAsync(ct);
        return results;
    }

    public async Task<FactHandled> HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct) =>
        new(await StoreAsync(connection, transaction, message, ct), (_, _) =>
        {
            Interlocked.Increment(ref AfterCommits);
            return AfterCommitThrows ? throw new InvalidOperationException("after-commit failed") : Task.CompletedTask;
        });

    private async Task<string> StoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct)
    {
        if (FailureHook?.Invoke(message) is { } injected)
        {
            throw injected;
        }

        var id = message.MessageId ?? throw new PoisonFactException("no message-id");
        var value = Encoding.UTF8.GetString(message.Value);
        if (value == "poison")
        {
            throw new PoisonFactException("a poison value");
        }

        await using var insert = new NpgsqlCommand(
            "INSERT INTO ledger (event_id, topic, value) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING", connection, transaction);
        insert.Parameters.Add(new NpgsqlParameter { Value = id });
        insert.Parameters.Add(new NpgsqlParameter { Value = message.Name });
        insert.Parameters.Add(new NpgsqlParameter { Value = value });
        if (await insert.ExecuteNonQueryAsync(ct) == 0)
        {
            return FactResults.Duplicate;
        }

        await using var effect = new NpgsqlCommand(
            """
            INSERT INTO ledger_effects (topic, applied) VALUES ($1, 1)
            ON CONFLICT (topic) DO UPDATE SET applied = ledger_effects.applied + 1
            """, connection, transaction);
        effect.Parameters.Add(new NpgsqlParameter { Value = message.Name });
        await effect.ExecuteNonQueryAsync(ct);
        return FactResults.Processed;
    }
}

/// <summary>Records what the shared code reports, in memory.</summary>
public sealed class LedgerMetrics : IFactConsumerMetrics, IOutboxMetrics
{
    private readonly object _gate = new();
    public List<(string Topic, string Type, string Result)> Events { get; } = [];
    public List<int> Batches { get; } = [];
    public List<(string Type, string Result)> Published { get; } = [];
    public long Parked = -1;
    public int DlqFailures;
    public int CommitFailures;

    public int Count(string result)
    {
        lock (_gate)
        {
            return Events.Count(e => e.Result == result);
        }
    }

    public void Event(string topic, string type, string result)
    {
        lock (_gate)
        {
            Events.Add((topic, type, result));
        }
    }

    public void Process(string mode, TimeSpan elapsed)
    {
    }

    public void BatchSize(int messages)
    {
        lock (_gate)
        {
            Batches.Add(messages);
        }
    }

    public void EndToEnd(string topic, TimeSpan delay)
    {
    }

    public void CommitFailure() => Interlocked.Increment(ref CommitFailures);

    public void DlqFailure() => Interlocked.Increment(ref DlqFailures);

    public void SetParked(long rows) => Interlocked.Exchange(ref Parked, rows);

    public void OutboxPublished(string destination, string type, string result)
    {
        lock (_gate)
        {
            Published.Add((type, result));
        }
    }

    public void OutboxPublishDuration(string destination, TimeSpan duration)
    {
    }
}

/// <summary>The ledger service's Kafka producer, as the shared outbox sink needs it.</summary>
public sealed class LedgerKafka(KafkaOptions options) : IOutboxKafka, IDisposable
{
    private readonly Lazy<IProducer<string, byte[]>> _producer =
        new(() => new ProducerBuilder<string, byte[]>(KafkaClients.Producer(options, "ledger-relay")).Build());

    public KafkaOptions Options => options;

    public IProducer<string, byte[]> Producer => _producer.Value;

    public HashSet<string> Missing { get; } = [];

    public bool MissingFor(string topic, TimeSpan span) => Missing.Contains(topic);

    public void Dispose()
    {
        if (_producer.IsValueCreated)
        {
            _producer.Value.Flush(TimeSpan.FromSeconds(2));
            _producer.Value.Dispose();
        }
    }
}

/// <summary>One ledger service instance: a database, a topic prefix, a consumer group; started with <see cref="StartAsync"/>.</summary>
public sealed class LedgerService : IAsyncDisposable
{
    public const string Facts = "ledger.facts";
    public const string Other = "ledger.other";
    public const string DeadLetter = "ledger.dlq";
    public const string Jobs = "ledger.jobs";

    public static readonly ActivitySource Source = new("Rpg.Hosting.Tests");

    private readonly IHost _host;

    /// <param name="watermark">Spec data-retention DR6: keep the group's watermark in <c>ledger_consumer_offsets</c>.</param>
    /// <param name="topicIds">Spec topic-ids: where the host learns the topic ids; null: Kafka's admin API.</param>
    /// <param name="topics">The topics consumed; null: <see cref="Facts"/> and <see cref="Other"/>.</param>
    /// <param name="bootstrap">Another broker than the stack's (the tiered one).</param>
    public LedgerService(StackFixture stack, string database, string prefix, string group = "ledger", bool consumerEnabled = true,
        bool watermark = false, Func<KafkaOptions, IFactTopicIds>? topicIds = null, IReadOnlyList<string>? topics = null,
        string? bootstrap = null, TimeSpan? batchWait = null)
    {
        Database = database;
        Prefix = prefix;
        Kafka = new KafkaOptions { BootstrapServers = bootstrap ?? stack.KafkaBootstrap, TopicPrefix = prefix, SessionTimeoutMs = 6000 };
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(Logs);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(Options.Create(Kafka));
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(database));
        builder.Services.AddSingleton<LedgerMigrations>();
        builder.Services.AddSingleton<LedgerHandler>();
        builder.Services.AddSingleton(Metrics);
        builder.Services.AddFactConsumer(sp => new FactConsumerSettings<LedgerHandler>
        {
            Name = "ledger",
            ConsumerGroup = group,
            Topics = topics ?? [Facts, Other],
            ClientId = "ledger",
            DataSource = sp.GetRequiredService<NpgsqlDataSource>(),
            Migrations = sp.GetRequiredService<LedgerMigrations>(),
            Metrics = Metrics,
            ParkedTable = "ledger_parked",
            OffsetsTable = watermark ? "ledger_consumer_offsets" : null,
            TopicIds = topicIds,
            DeadLetterTopic = DeadLetter,
            DeadLetterClientId = "ledger-dlq",
            Source = Source,
            SpanName = "ledger.handle",
            Enabled = consumerEnabled,
            MaxBatch = 200,
            BatchWait = batchWait ?? TimeSpan.FromMilliseconds(100),
            DownBackoffStart = TimeSpan.FromMilliseconds(200),
            DownBackoffMax = TimeSpan.FromSeconds(1),
        });
        _host = builder.Build();
    }

    public string Database { get; }
    public string Prefix { get; }
    public KafkaOptions Kafka { get; }
    public LedgerMetrics Metrics { get; } = new();
    public LedgerLogs Logs { get; } = new();
    public IServiceProvider Services => _host.Services;
    public LedgerHandler Handler => Services.GetRequiredService<LedgerHandler>();
    public FactConsumerHost<LedgerHandler> Consumer => Services.GetRequiredService<FactConsumerHost<LedgerHandler>>();
    public NpgsqlDataSource Data => Services.GetRequiredService<NpgsqlDataSource>();
    public LedgerMigrations Migrations => Services.GetRequiredService<LedgerMigrations>();
    public FactWatermark<LedgerHandler> Watermark => Services.GetRequiredService<FactWatermark<LedgerHandler>>();

    public Task StartAsync() => _host.StartAsync(TestContext.Current.CancellationToken);

    public Task MigrateAsync() => Migrations.EnsureMigratedAsync(TestContext.Current.CancellationToken);

    public async Task<long> CountAsync(string sql)
    {
        await using var command = Data.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
    }

    /// <summary>Creates the ledger's topics under <paramref name="prefix"/> (3 partitions each, the dead letters 1).</summary>
    public static async Task EnsureTopicsAsync(string bootstrap, string prefix)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        try
        {
            await admin.CreateTopicsAsync(
            [
                new TopicSpecification { Name = prefix + Facts, NumPartitions = 3, ReplicationFactor = 1 },
                new TopicSpecification { Name = prefix + Other, NumPartitions = 3, ReplicationFactor = 1 },
                new TopicSpecification { Name = prefix + DeadLetter, NumPartitions = 1, ReplicationFactor = 1 },
                new TopicSpecification { Name = prefix + Jobs, NumPartitions = 1, ReplicationFactor = 1 },
            ]);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists))
        {
        }
    }

    /// <summary>A fact as a producer would send it: <c>message-id</c>, <c>fact-type</c>, <c>occurred-at</c> headers.</summary>
    public static Message<byte[], byte[]> Message(Guid id, string key, string value, string type = "LedgerFact") => new()
    {
        Key = Encoding.UTF8.GetBytes(key),
        Value = Encoding.UTF8.GetBytes(value),
        Headers = new Headers
        {
            { FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(id.ToString("D")) },
            { FactTopics.TypeHeader, Encoding.UTF8.GetBytes(type) },
            { FactTopics.OccurredAtHeader, Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString()) },
        },
    };

    public static async Task ProduceAsync(string bootstrap, string prefix, string topic, IEnumerable<Message<byte[], byte[]>> messages)
    {
        using var producer = new ProducerBuilder<byte[], byte[]>(new ProducerConfig { BootstrapServers = bootstrap }).Build();
        foreach (var message in messages)
        {
            await producer.ProduceAsync(prefix + topic, message);
        }
    }

    /// <summary>Messages on a topic (all partitions), read from the start with a throwaway group.</summary>
    public static List<ConsumeResult<string, byte[]>> ReadAll(string bootstrap, string topic, int expected, TimeSpan timeout)
    {
        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = "reader-" + Guid.NewGuid().ToString("N"),
            AutoOffsetReset = AutoOffsetReset.Earliest, EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe(topic);
        var results = new List<ConsumeResult<string, byte[]>>();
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

/// <summary>What the service's code logged, in memory (warnings and above).</summary>
public sealed class LedgerLogs : ILoggerProvider, ILogger
{
    private readonly object _gate = new();
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_gate)
            {
                return [.. _lines];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            lock (_gate)
            {
                _lines.Add(formatter(state, exception));
            }
        }
    }

    public void Dispose()
    {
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
