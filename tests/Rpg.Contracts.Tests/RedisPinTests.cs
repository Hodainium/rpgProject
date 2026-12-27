using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec read-optimization RS1, 6 "Config pins": the gateway and Economy each have a Redis of their own, and no other service has
/// one. Pure file checks over compose, the Development settings, the e2e harness and Prometheus' targets.
/// </summary>
public partial class RedisPinTests
{
    private static readonly Dictionary<string, string> DevAddresses = new()
    {
        ["Rpg.Gateway"] = "127.0.0.1:6379", ["Rpg.EconomyApi"] = "127.0.0.1:6380",
    };

    [Fact]
    public void Development_GivesTheGatewayAndEconomyTheirOwnRedis_AndNoOtherServiceOne()
    {
        var found = new Dictionary<string, string>();
        foreach (var file in Directory.GetDirectories(Path.Combine(RepoRoot(), "src"))
                     .SelectMany(d => Directory.GetFiles(d, "appsettings*.json")))
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(file),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (settings.RootElement.TryGetProperty("ConnectionStrings", out var strings) && strings.TryGetProperty("Redis", out var redis))
            {
                found[Path.GetFileName(Path.GetDirectoryName(file)!)] = redis.GetString()!.Split(',')[0];
            }
        }

        Assert.Equal(DevAddresses.OrderBy(e => e.Key), found.OrderBy(e => e.Key));
    }

    /// <summary>Compose publishes each instance where Development looks for it, keeps nothing on disk and bounds its memory.</summary>
    [Fact]
    public void Compose_RunsOneRedisPerService()
    {
        var services = ComposeServices();
        var instances = services.Where(s => s.Value.Contains("image: redis:", StringComparison.Ordinal)).ToDictionary();
        Assert.Equal(["economy-redis", "gateway-redis"], instances.Keys.Order());
        Assert.Contains("\"127.0.0.1:6379:6379\"", instances["gateway-redis"]);
        Assert.Contains("\"127.0.0.1:6380:6379\"", instances["economy-redis"]);
        Assert.Contains("\"--maxmemory\", \"64mb\", \"--maxmemory-policy\", \"volatile-ttl\"", instances["gateway-redis"]);
        Assert.Contains("\"--maxmemory\", \"128mb\", \"--maxmemory-policy\", \"allkeys-lru\"", instances["economy-redis"]);
        Assert.All(instances.Values, s => Assert.Contains("\"--save\", \"\", \"--appendonly\", \"no\"", s));

        var users = services.Where(s => s.Value.Contains("ConnectionStrings__Redis", StringComparison.Ordinal)).ToList();
        Assert.Equal("economy", Assert.Single(users).Key);   // the gateway runs on the host only
        Assert.Contains("ConnectionStrings__Redis: economy-redis:6379", users[0].Value);
    }

    [Fact]
    public void TheE2eHarness_GivesEachServiceItsOwnInstance()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "tools", "e2e.sh"));
        var addresses = E2eAddress().Matches(script).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(DevAddresses.Values.Order(), addresses.Order());
    }

    [Fact]
    public void Prometheus_ScrapesBothInstances()
    {
        var config = File.ReadAllText(Path.Combine(RepoRoot(), "infra", "prometheus", "prometheus.yml"));
        Assert.Equal(["economy", "gateway"], ScrapeTarget().Matches(config).Select(m =>
        {
            Assert.Equal(m.Groups[1].Value, m.Groups[2].Value);   // the label names the instance's owner
            return m.Groups[2].Value;
        }).Order());
    }

    /// <summary>Each compose service's own lines, by name.</summary>
    private static Dictionary<string, string> ComposeServices()
    {
        var found = new Dictionary<string, List<string>>();
        List<string>? current = null;
        foreach (var line in File.ReadAllLines(Path.Combine(RepoRoot(), "infra", "docker-compose.yml")))
        {
            if (ServiceStart().Match(line) is { Success: true } start)
            {
                current = found[start.Groups[1].Value] = [];
            }
            else if (!line.TrimStart().StartsWith('#'))
            {
                current?.Add(line);
            }
        }

        return found.ToDictionary(s => s.Key, s => string.Join("\n", s.Value));
    }

    [GeneratedRegex(@"^  ([a-z0-9-]+):\s*$")]
    private static partial Regex ServiceStart();

    [GeneratedRegex(@"ConnectionStrings__Redis=([0-9.:]+)")]
    private static partial Regex E2eAddress();

    [GeneratedRegex(@"targets: \['redis://([a-z]+)-redis:6379'\]\s+labels: \{ service: '([a-z]+)' \}")]
    private static partial Regex ScrapeTarget();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found");
    }
}
