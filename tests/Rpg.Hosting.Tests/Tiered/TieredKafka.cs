using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Confluent.Kafka;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Rpg.Hosting.Kafka;

namespace Rpg.Hosting.Tests.Tiered;

/// <summary>
/// Spec tiered-storage 6.3: the broker of compose with its store: the image built from <c>infra/kafka/</c>, started with the very
/// settings of <c>infra/docker-compose.yml</c> and the bucket made by <c>store-init.sh</c>. Different only: its address, its own
/// keys, a smaller heap, a cleanup and an upload round every second instead of minutes, and S3 timeouts of 10 s instead of 2 minutes. A topic with a local retention of a second
/// is then in the store only a few seconds after its last message. Linked into <c>Rpg.Analytics.Tests</c>.
/// </summary>
public sealed class TieredKafka : IAsyncLifetime
{
    private const string Image = "rpg-kafka:test";
    private const string AccessKey = "tieredtest";
    private const string SecretKey = "tieredtestsecret";
    private const string Cli = "/opt/kafka/bin/";

    private readonly INetwork _network = new NetworkBuilder().Build();
    private readonly int _port = FreePort();   // fixed, not mapped by Docker: the broker advertises it, and it must survive a restart
    private readonly int _metricsPort = FreePort();   // the same: a port Docker picks changes with a restart
    private IContainer? _store;
    private IContainer? _kafka;

    public string Bootstrap => $"127.0.0.1:{_port}";
    public IContainer Store => _store!;
    public IContainer Broker => _kafka!;

    private static string Root { get; } = FindRoot();
    private static string Infra(params string[] path) => Path.Combine([Root, "infra", .. path]);

    public async ValueTask InitializeAsync()
    {
        var compose = File.ReadAllText(Infra("docker-compose.yml"));
        // The Docker CLI, not Testcontainers' image builder: the Dockerfile's checksummed ADD needs BuildKit.
        await DockerAsync("build", "-q", "-t", Image, Infra("kafka"));
        await _network.CreateAsync();
        var storeImage = Regex.Match(compose, @"image: (chrislusf/seaweedfs:\S+)").Groups[1].Value;
        _store = new ContainerBuilder(storeImage).WithNetwork(_network).WithNetworkAliases("seaweedfs")
            .WithCommand("server", "-s3", "-dir=/data", "-ip=seaweedfs", "-ip.bind=0.0.0.0", "-volume.max=0", "-master.volumeSizeLimitMB=1024")
            .WithEnvironment("AWS_ACCESS_KEY_ID", AccessKey).WithEnvironment("AWS_SECRET_ACCESS_KEY", SecretKey)
            .Build();
        await _store.StartAsync();
        await StoreInitAsync(storeImage);

        var environment = Environment(compose);
        environment["KAFKA_ADVERTISED_LISTENERS"] = $"INTERNAL://kafka:9092,EXTERNAL://{Bootstrap}";
        environment["KAFKA_RSM_CONFIG_STORAGE_AWS_ACCESS_KEY_ID"] = AccessKey;
        environment["KAFKA_RSM_CONFIG_STORAGE_AWS_SECRET_ACCESS_KEY"] = SecretKey;
        environment["KAFKA_LOG_INITIAL_TASK_DELAY_MS"] = "1000";
        environment["KAFKA_LOG_RETENTION_CHECK_INTERVAL_MS"] = "1000";
        environment["KAFKA_REMOTE_LOG_MANAGER_TASK_INTERVAL_MS"] = "1000";
        environment["KAFKA_RSM_CONFIG_STORAGE_S3_API_CALL_ATTEMPT_TIMEOUT"] = "5000";
        environment["KAFKA_RSM_CONFIG_STORAGE_S3_API_CALL_TIMEOUT"] = "10000";
        environment["KAFKA_OFFSETS_TOPIC_NUM_PARTITIONS"] = "1";
        environment["RPG_BROKER_HEAP"] = "-Xms512m -Xmx512m";
        _kafka = new ContainerBuilder(Image).WithNetwork(_network).WithNetworkAliases("kafka")
            .WithEnvironment(environment)
            .WithPortBinding(_port, 19092).WithPortBinding(_metricsPort, 9404)
            .Build();
        await _kafka.StartAsync();
        await WaitForBrokerAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in new IAsyncDisposable?[] { _kafka, _store, _network })
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }
    }

    /// <summary>The broker process dies at once, mid-work; then it starts again on the same disk.</summary>
    public async Task KillAndStartBrokerAsync(Func<Task> whileDown)
    {
        await DockerAsync("kill", Broker.Id);
        await whileDown();
        await DockerAsync("start", Broker.Id);
        await WaitForBrokerAsync();
    }

    /// <summary>
    /// Waits until the broker's disk holds nothing of the topics that match <paramref name="topics"/> (a regular expression) before
    /// their ends: what a consumer reads of them now comes from the store.
    /// </summary>
    public async Task WaitUntilOnlyInStoreAsync(string topics)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var ends = await OffsetsAsync(topics, "latest");
            var local = await OffsetsAsync(topics, "earliest-local");
            if (ends.Values.Any(e => e > 0) && ends.All(e => local.TryGetValue(e.Key, out var first) && first == e.Value))
            {
                return;
            }

            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(2), $"still on the disk after 2 minutes: ends {string.Join(", ", ends)}; first on the disk {string.Join(", ", local)}");
            await Task.Delay(500);
        }
    }

    /// <summary>"topic:partition" and its offset, from the broker's own tool (the .NET client cannot ask for <c>earliest-local</c>).</summary>
    public async Task<IReadOnlyDictionary<string, long>> OffsetsAsync(string topics, string time)
    {
        var result = await Broker.ExecAsync(["env", "KAFKA_OPTS=", "KAFKA_HEAP_OPTS=-Xmx256m", Cli + "kafka-get-offsets.sh",
            "--bootstrap-server", "localhost:9092", "--topic", topics, "--time", time]);
        return Regex.Matches(result.Stdout, @"(?m)^([^:\s]+:\d+):(\d+)\r?$").ToDictionary(m => m.Groups[1].Value, m => long.Parse(m.Groups[2].Value));
    }

    /// <summary>The broker's metrics as Prometheus scrapes them.</summary>
    public async Task<string> MetricsAsync()
    {
        using var http = new HttpClient();
        return await http.GetStringAsync($"http://127.0.0.1:{_metricsPort}/metrics");
    }

    /// <summary>The sum of a metric over a topic's series; null when there is none.</summary>
    public async Task<double?> MetricAsync(string name, string topic)
    {
        var values = Regex.Matches(await MetricsAsync(), $"(?m)^{Regex.Escape(name)}\\{{[^}}]*topic=\"{Regex.Escape(topic)}\"[^}}]*\\}} (\\S+)")
            .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        return values.Count == 0 ? null : values.Sum();
    }

    /// <summary>The names <c>jmx-exporter.yml</c> can publish, as Prometheus stores them.</summary>
    public static IReadOnlySet<string> ExportedNames()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match rule in Regex.Matches(File.ReadAllText(Infra("kafka", "jmx-exporter.yml")), @"- pattern: '(?<pattern>.+)'\r?\n\s+name: (?<name>\S+)"))
        {
            var choices = Regex.Match(rule.Groups["pattern"].Value, @"name=\(([^)]+)\)").Groups[1].Value.Split('|');
            names.UnionWith(choices.Select(c => rule.Groups["name"].Value.Replace("$1", c, StringComparison.Ordinal).ToLowerInvariant()));
        }

        return names;
    }

    /// <summary>compose's one-shot.</summary>
    private async Task StoreInitAsync(string image)
    {
        await using var init = new ContainerBuilder(image).WithNetwork(_network)
            .WithEntrypoint("/bin/sh", "/kafka/store-init.sh")
            .WithEnvironment("AWS_ACCESS_KEY_ID", AccessKey).WithEnvironment("AWS_SECRET_ACCESS_KEY", SecretKey)
            .WithBindMount(Infra("kafka", "store-init.sh"), "/kafka/store-init.sh", AccessMode.ReadOnly)
            .Build();
        await init.StartAsync();
        var exit = await init.GetExitCodeAsync();
        var (stdout, stderr) = await init.GetLogsAsync();
        Assert.True(exit == 0, $"store-init failed ({exit}):\n{stdout}\n{stderr}");
    }

    private async Task WaitForBrokerAsync()
    {
        var clock = Stopwatch.StartNew();
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = Bootstrap, LogConnectionClose = false })
            .SetLogHandler((_, _) => { }).Build();
        while (true)
        {
            try
            {
                if (admin.GetMetadata(TimeSpan.FromSeconds(2)).Brokers.Count > 0)
                {
                    return;
                }
            }
            catch (KafkaException) when (clock.Elapsed < TimeSpan.FromSeconds(90))
            {
                // Still starting.
            }

            if (clock.Elapsed > TimeSpan.FromSeconds(90))
            {
                var (stdout, _) = await Broker.GetLogsAsync();
                Assert.Fail("the broker did not answer within 90 s:\n" + stdout[^Math.Min(4000, stdout.Length)..]);
            }

            await Task.Delay(250);
        }
    }

    /// <summary>The environment of compose's kafka service, as written there (the two keys' placeholders are replaced by the caller).</summary>
    private static Dictionary<string, string> Environment(string compose)
    {
        var service = Regex.Match(compose, @"(?ms)^  kafka:\r?\n(.*?)^    ports:").Groups[1].Value;
        var environment = Regex.Matches(service, "(?m)^      (?<name>[A-Z_0-9]+): (?:\"(?<value>[^\"]*)\"|(?<value>.*?))(?:\\s+#.*)?\\r?$")
            .ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value);
        Assert.Contains("KAFKA_REMOTE_LOG_STORAGE_SYSTEM_ENABLE", environment);
        Assert.Contains("KAFKA_RSM_CONFIG_STORAGE_S3_API_CALL_TIMEOUT", environment);
        return environment;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task DockerAsync(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("docker", arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"docker {arguments[0]} failed ({process.ExitCode}):\n{await output}\n{await error}");
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found");
    }
}
