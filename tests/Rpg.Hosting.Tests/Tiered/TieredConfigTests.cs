using System.Text.RegularExpressions;
using Rpg.Hosting.Tests.Observability;

namespace Rpg.Hosting.Tests.Tiered;

/// <summary>Spec tiered-storage 6.2: the pinned plugin and store, and the metrics the alerts and panels read. Files only, no Docker.</summary>
public sealed class TieredConfigTests
{
    private static string Infra(params string[] path) => File.ReadAllText(Path.Combine([Dashboards.Root, "infra", .. path]));

    /// <summary>TS2. compose's image tag names both versions, so a stack never starts an older image with the plugin's settings.</summary>
    [Fact]
    public void ThePlugin_IsPinned_AndNamedInTheImagesTag()
    {
        var dockerfile = Infra("kafka", "Dockerfile");
        var downloads = Regex.Matches(dockerfile, @"ADD --checksum=sha256:([0-9a-f]{64}) [^\n]*\\\n\s+\S+/releases/download/v([\d.]+)/(core|s3)-([\d.]+)\.tgz")
            .ToDictionary(m => m.Groups[3].Value);

        Assert.Equal("8dab47726d459b9764796eca4952cfab79b1784ede93265911e423b83c11717a", downloads["core"].Groups[1].Value);
        Assert.Equal("9ae476e0f4a69e00a8adfa014e40ee179ee387bd92f58f02974f0cd942f18982", downloads["s3"].Groups[1].Value);
        var version = Assert.Single(downloads.Values.SelectMany(d => (string[])[d.Groups[2].Value, d.Groups[4].Value]).Distinct());
        var bases = Regex.Matches(dockerfile, @"(?m)^FROM (\S+)").Select(m => m.Groups[1].Value).Distinct();
        Assert.Equal(TestKafka.Image, Assert.Single(bases));
        Assert.Contains($"image: rpg-kafka:{TestKafka.Image.Split(':')[1]}-tiered-{version}", Infra("docker-compose.yml"));
    }

    [Fact]
    public void TheStore_HasOneTag() =>
        Assert.Single(Regex.Matches(Infra("docker-compose.yml"), @"image: (chrislusf/seaweedfs:\S+)").Select(m => m.Groups[1].Value).Distinct());

    /// <summary>The older facts are on this volume only: under another name the store would start empty, and they would be gone.</summary>
    [Fact]
    public void TheStoresVolume_KeepsItsName()
    {
        var compose = Infra("docker-compose.yml");
        Assert.Contains("      - lakedata:/data\n", compose);
        Assert.Contains("\n  lakedata:\n", compose);
        Assert.StartsWith("rpg", Regex.Match(compose, @"(?m)^name: (\S+)").Groups[1].Value, StringComparison.Ordinal);
    }

    /// <summary>RB1: StoreDown reads <c>up</c> of this target; a wrong port would fire for ever. Only Prometheus reaches it.</summary>
    [Fact]
    public void TheStoresMetricsPort_IsScraped_AndNotPublished()
    {
        var compose = Infra("docker-compose.yml");
        var port = Assert.Single(Regex.Matches(compose, @"""-metricsPort=(\d+)""")).Groups[1].Value;
        Assert.Contains($"- job_name: 'seaweedfs'\n    static_configs:\n      - targets: ['seaweedfs:{port}']\n", Infra("prometheus", "prometheus.yml"));
        Assert.DoesNotContain($":{port}\"", compose);
        Assert.Contains("up{job=\"seaweedfs\"} == 0", Dashboards.AlertQueries().Single(q => q.Where == "StoreDown").Expr);
    }

    /// <summary>The broker's credentials come from infra/.env; none is written down.</summary>
    [Fact]
    public void TheBrokersCredentials_ComeFromTheEnvironment()
    {
        var keys = Regex.Matches(Infra("docker-compose.yml"), @"KAFKA_RSM_CONFIG_STORAGE_AWS_(?:ACCESS_KEY_ID|SECRET_ACCESS_KEY): (\S+)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(2, keys.Count);
        Assert.All(keys, k => Assert.StartsWith("${STORE_", k, StringComparison.Ordinal));
        Assert.All(["STORE_ACCESS_KEY", "STORE_SECRET_KEY"], k => Assert.Contains($"\n{k}=", Infra(".env.example")));
    }

    /// <summary>A name the JMX exporter does not let through would leave an empty panel or a silent alert.</summary>
    [Fact]
    public void TheAlertsAndPanels_ReadOnlyExportedNames()
    {
        var exported = TieredKafka.ExportedNames();
        var read = Dashboards.QueriesOf(Path.Combine(Dashboards.Folder, "overview.json"))
            .Concat(Dashboards.AlertQueries().Where(q => q.Where is "KafkaTierCopyFailing" or "FactTopicExpires"))
            .SelectMany(q => Regex.Matches(q.Expr, @"\bkafka_\w+").Select(m => m.Value)).Distinct().ToList();

        Assert.Contains("kafka_server_brokertopicmetrics_remotelogsizebytes", read);
        Assert.Contains("kafka_log_log_start_offset", read);
        Assert.Empty(read.Except(exported));
    }
}
