using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.Configuration;
using Rpg.Hosting.Facts;
using Rpg.Hosting.Lake;
using Rpg.Hosting.Tests.Observability;
using Testcontainers.Kafka;

namespace Rpg.Hosting.Tests.Lake;

/// <summary>A fact as it was produced, with the offset the broker gave it.</summary>
public sealed record SentFact(int Partition, long Offset, string Key, byte[] Value, IReadOnlyList<(string Key, string Value)> Headers);

/// <summary>
/// Spec data-lake 6.4: the real sink in Docker: a broker of its own, the store and the Connect worker from
/// <c>infra/kafka-connect/</c>, set up by the same <c>lake-init.sh</c> as compose. Two things differ from compose, both only to save
/// minutes of waiting: files rotate after 5 s instead of 60, and new topics are found after 2 s instead of Kafka's 5 minutes.
/// </summary>
public sealed class LakeFixture : IAsyncLifetime
{
    private const string ConnectImage = "rpg-kafka-connect:test";
    private const string AccessKey = "lake-test";
    private const string SecretKey = "lake-\\test\"secret";   // what lake-init must escape for curl

    private static readonly string Compose = File.ReadAllText(Path.Combine(Dashboards.Root, "infra", "docker-compose.yml"));
    private static readonly string StoreImage = Regex.Match(Compose, @"image: (chrislusf/seaweedfs:\S+)").Groups[1].Value;

    private readonly string _config = Directory.CreateTempSubdirectory("rpg-lake-").FullName;
    private readonly INetwork _network = new NetworkBuilder().Build();
    private KafkaContainer? _kafka;
    private IContainer? _store;
    private IContainer? _connect;

    public IContainer Kafka => _kafka!;
    public IContainer Store => _store!;
    public IContainer Connect => _connect!;

    /// <summary>Read once: the broker is paused but never restarted, and a paused container's ports cannot be asked.</summary>
    public KafkaOptions KafkaOptions { get; } = new();

    /// <summary>Read anew each time: a restarted container gets another host port.</summary>
    public LakeOptions LakeOptions => new()
    {
        ServiceUrl = $"http://{Store.Hostname}:{Store.GetMappedPublicPort(8333)}", AccessKey = AccessKey, SecretKey = SecretKey,
    };

    /// <summary>The settings as <c>tools/lake.sh</c> hands them to the service binary.</summary>
    public IConfiguration Configuration => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Kafka:BootstrapServers"] = KafkaOptions.BootstrapServers,
        ["Lake:ServiceUrl"] = LakeOptions.ServiceUrl, ["Lake:AccessKey"] = AccessKey, ["Lake:SecretKey"] = SecretKey,
    }).Build();

    public async ValueTask InitializeAsync()
    {
        var source = Path.Combine(Dashboards.Root, "infra", "kafka-connect");
        // The Docker CLI, not Testcontainers' image builder: the Dockerfile's checksummed ADD needs BuildKit.
        await DockerAsync("build", "-q", "-t", ConnectImage, source);
        File.Copy(Path.Combine(source, "lake-init.sh"), Path.Combine(_config, "lake-init.sh"));
        File.WriteAllText(Path.Combine(_config, "lake-sink.json"), Regex.Replace(File.ReadAllText(Path.Combine(source, "lake-sink.json")),
            "(\"rotate\\.(?:schedule\\.)?interval\\.ms\": )\"60000\"", "$1\"5000\""));

        await _network.CreateAsync();
        _kafka = TestKafka.Builder().WithNetwork(_network).WithListener(StackFixture.KafkaNetworkAddress).Build();
        _store = new ContainerBuilder(StoreImage).WithNetwork(_network).WithNetworkAliases("seaweedfs")
            .WithCommand("server", "-s3", "-dir=/data", "-ip=seaweedfs", "-ip.bind=0.0.0.0", "-volume.max=0", "-master.volumeSizeLimitMB=1024")
            .WithEnvironment("AWS_ACCESS_KEY_ID", AccessKey).WithEnvironment("AWS_SECRET_ACCESS_KEY", SecretKey)
            .WithPortBinding(8333, true)
            .Build();
        _connect = new ContainerBuilder(ConnectImage).WithNetwork(_network).WithNetworkAliases("kafka-connect")
            .WithEnvironment("RPG_CONNECT_BOOTSTRAP", StackFixture.KafkaNetworkAddress)
            .WithEnvironment("RPG_CONNECT_EXTRA", "consumer.metadata.max.age.ms=2000")
            .WithEnvironment("AWS_ACCESS_KEY_ID", AccessKey).WithEnvironment("AWS_SECRET_ACCESS_KEY", SecretKey)
            .WithPortBinding(8083, true)
            .Build();
        await Task.WhenAll(_kafka.StartAsync(), _store.StartAsync());
        KafkaOptions.BootstrapServers = TestKafka.Bootstrap(_kafka);
        await _connect.StartAsync();
        await LakeInitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in new IAsyncDisposable?[] { _connect, _store, _kafka, _network })
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }

        Directory.Delete(_config, recursive: true);
    }

    /// <summary>compose's one-shot: the bucket, the connector, and a restart of failed tasks. Waits for the store and Connect itself.</summary>
    public async Task LakeInitAsync()
    {
        await using var init = new ContainerBuilder(StoreImage).WithNetwork(_network)
            .WithEntrypoint("/bin/sh", "/lake/lake-init.sh")
            .WithEnvironment("AWS_ACCESS_KEY_ID", AccessKey).WithEnvironment("AWS_SECRET_ACCESS_KEY", SecretKey)
            .WithBindMount(_config, "/lake", AccessMode.ReadOnly)
            .Build();
        await init.StartAsync();
        var exit = await init.GetExitCodeAsync();
        var (stdout, stderr) = await init.GetLogsAsync();
        Assert.True(exit == 0, $"lake-init failed ({exit}):\n{stdout}\n{stderr}");
    }

    /// <summary>A fact topic of the test's own: <c>&lt;prefix&gt;.run.facts</c>.</summary>
    public async Task<string> NewTopicAsync(string prefix, int partitions = 2)
    {
        var topic = $"{prefix}.run.facts";
        using var admin = new AdminClientBuilder(KafkaClients.Admin(KafkaOptions)).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = partitions, ReplicationFactor = 1 }]);
        return topic;
    }

    /// <param name="at">The i-th record's timestamp; null: now.</param>
    public async Task<List<SentFact>> ProduceAsync(string topic, int count, Func<int, DateTimeOffset>? at = null)
    {
        var config = KafkaClients.Producer(KafkaOptions, "lake-test");
        config.MessageTimeoutMs = 60000;   // outlives a paused broker
        using var producer = new ProducerBuilder<string, byte[]>(config).Build();
        var sent = new List<Task<SentFact>>();
        for (var i = 0; i < count; i++)
        {
            var key = $"player-{i % 97} \"ü\"";   // a key decides the partition
            var value = Encoding.UTF8.GetBytes($$"""{"type": "RunStarted", "n": {{i}}, "id": "{{Guid.NewGuid()}}", "typed": "a\nb \u00e9 é 日本 \\ \" \t"}""");
            (string Key, string Value)[] headers = [("message-id", Guid.NewGuid().ToString()), ("fact-type", "RunStarted"), ("schema-version", "1"),
                ("occurred-at", $"{1796518415179 + i}"), ("traceparent", "00-5d738b0d381a7b9cb6a7bd98b7d796d7-793816f10ba7cb1e-01")];
            var message = new Message<string, byte[]>
            {
                Key = key, Value = value, Headers = [], Timestamp = new Timestamp(at?.Invoke(i) ?? DateTimeOffset.UtcNow),
            };
            foreach (var (name, text) in headers)
            {
                message.Headers.Add(name, Encoding.UTF8.GetBytes(text));
            }

            sent.Add(SendAsync(producer, topic, message, headers));
        }

        return [.. await Task.WhenAll(sent)];
    }

    /// <summary>The topic of that name is deleted and made again, as an operator's accident does it; returns its new id as Kafka prints it.</summary>
    public async Task<string> RecreateTopicAsync(string topic, int partitions)
    {
        using var admin = new AdminClientBuilder(KafkaClients.Admin(KafkaOptions)).Build();
        await admin.DeleteTopicsAsync([topic]);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = partitions, ReplicationFactor = 1 }]);
                break;
            }
            catch (CreateTopicsException) when (clock.Elapsed < TimeSpan.FromSeconds(30))   // the delete is still going on
            {
                await Task.Delay(500);
            }
        }

        while (true)
        {
            try
            {
                var described = await admin.DescribeTopicsAsync(TopicCollection.OfTopicNames([topic]), new DescribeTopicsOptions());
                return KafkaFactTopicIds.Format(described.TopicDescriptions.Single().TopicId);
            }
            catch (DescribeTopicsException) when (clock.Elapsed < TimeSpan.FromSeconds(30))   // created, but not in the broker's metadata yet
            {
                await Task.Delay(500);
            }
        }
    }

    /// <summary>Connect's REST API for <c>lake-sink</c>, as the runbooks call it.</summary>
    public async Task SinkAsync(HttpMethod method, string action, CancellationToken ct)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(method, $"http://{Connect.Hostname}:{Connect.GetMappedPublicPort(8083)}/connectors/lake-sink/{action}");
        using var response = await http.SendAsync(request, ct);
        Assert.True(response.IsSuccessStatusCode, $"{method} {action}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}");
    }

    /// <summary>Edits <c>topics.dir</c> in the connector's file; <see cref="LakeInitAsync"/> applies it.</summary>
    public void SetTopicsDir(string directory)
    {
        var file = Path.Combine(_config, "lake-sink.json");
        File.WriteAllText(file, Regex.Replace(File.ReadAllText(file), "(\"topics\\.dir\": )\"[^\"]*\"", $"$1\"{directory}\""));
    }

    public async Task PutAsync(string name, string text, CancellationToken ct)
    {
        using var client = new AmazonS3Client(new BasicAWSCredentials(AccessKey, SecretKey),
            new AmazonS3Config { ServiceURL = LakeOptions.ServiceUrl, AuthenticationRegion = LakeOptions.Region, ForcePathStyle = true });
        await client.PutObjectAsync(new PutObjectRequest { BucketName = LakeOptions.Bucket, Key = name, ContentBody = text, UseChunkEncoding = false }, ct);
    }

    /// <summary>Waits until the check passes with nothing still to come.</summary>
    public async Task WaitUntilCompleteAsync(string topic, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        LakeReport? report = null;
        while (clock.Elapsed < TimeSpan.FromMinutes(2))
        {
            report = await CheckAsync(topic, ct);
            if (report.Complete && report.Partitions.All(p => p.LakeEnd == p.State.End))
            {
                return;
            }

            await Task.Delay(1000, ct);
        }

        Assert.Fail($"The lake of {topic} is not complete after 2 minutes: " + string.Join("; ", report!.Problems)
            + " " + string.Join(", ", report.Partitions.Select(p => $"{p.State.Partition}: lake {p.LakeEnd}, topic {p.State.End}, committed {p.State.Committed}")));
    }

    public async Task<LakeReport> CheckAsync(string topic, CancellationToken ct)
    {
        using var store = new S3LakeStore(LakeOptions);
        return await new LakeCheck(new LakeReader(store, LakeOptions), KafkaOptions, TimeProvider.System).RunAsync([topic], ct);
    }

    public async Task<(LakeTopic Topic, List<LakeRecord> Records)> ReadAsync(string topic, CancellationToken ct)
    {
        using var store = new S3LakeStore(LakeOptions);
        var reader = new LakeReader(store, LakeOptions);
        var listed = await reader.ListAsync(topic, await reader.LivesAsync(ct), ct);
        var records = new List<LakeRecord>();
        foreach (var partition in listed.Objects.Select(o => o.Partition).Distinct())
        {
            await foreach (var record in reader.ReadPartitionAsync(listed, partition, ct))
            {
                records.Add(record);
            }
        }

        return (listed, records);
    }

    /// <summary>The states of the sink's tasks, as Connect's REST API tells them (RUNNING, FAILED, …); empty when it does not answer.</summary>
    public async Task<IReadOnlyList<string>> TaskStatesAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            var status = await http.GetStringAsync($"http://{Connect.Hostname}:{Connect.GetMappedPublicPort(8083)}/connectors/lake-sink/status", ct);
            return [.. Regex.Matches(status, "\"id\":\\d+,\"state\":\"(\\w+)\"").Select(m => m.Groups[1].Value)];
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return [];
        }
    }

    public static async Task DockerAsync(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"docker {arguments[0]} failed ({process.ExitCode}):\n{await output}\n{await error}");
    }

    private static async Task<SentFact> SendAsync(IProducer<string, byte[]> producer, string topic, Message<string, byte[]> message,
        IReadOnlyList<(string, string)> headers)
    {
        var result = await producer.ProduceAsync(topic, message);
        return new SentFact(result.Partition.Value, result.Offset.Value, message.Key, message.Value, headers);
    }
}
