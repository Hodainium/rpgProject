using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec economy-split PR 4b (user 2026-12-07): the alert rules are unit tested with promtool. <c>infra/prometheus/alerts.test.yml</c>
/// feeds series into <c>alerts.yml</c> and states which alerts fire when (EconomyUnreachable firing and clearing, VerifyDeadLetters,
/// RunsAwaitingFinalFact, both Economy lag alerts, the payout one excused while settlement is paused and the lock one not). It
/// runs <c>promtool test rules</c> in the Prometheus image docker-compose.yml deploys, so the rules are checked by the version
/// that evaluates them. Here, not in Rpg.Contracts.Tests: that suite needs no Docker.
/// </summary>
public sealed class AlertRuleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AlertRules_PassTheirPromtoolTests()
    {
        var root = RepoRoot();
        var rules = Path.Combine(root, "infra", "prometheus");
        Assert.True(File.Exists(Path.Combine(rules, "alerts.test.yml")), "infra/prometheus/alerts.test.yml is missing");

        await using var promtool = new ContainerBuilder(PrometheusImage(root))
            .WithEntrypoint("promtool")
            .WithCommand("test", "rules", "/rules/alerts.test.yml")
            .WithBindMount(rules, "/rules", DotNet.Testcontainers.Configurations.AccessMode.ReadOnly)
            .WithWorkingDirectory("/rules")
            .Build();
        await promtool.StartAsync(Ct);
        var exitCode = await promtool.GetExitCodeAsync(Ct);
        var (stdout, stderr) = await promtool.GetLogsAsync(ct: Ct);

        Assert.True(exitCode == 0, $"promtool test rules failed ({exitCode}):\n{stdout}\n{stderr}");
        Assert.Contains("SUCCESS", stdout + stderr, StringComparison.Ordinal);
    }

    /// <summary>The image docker-compose.yml runs, so the test and the deployment never disagree on the Prometheus version.</summary>
    private static string PrometheusImage(string root)
    {
        var compose = File.ReadAllText(Path.Combine(root, "infra", "docker-compose.yml"));
        var match = Regex.Match(compose, @"image:\s*(prom/prometheus:\S+)");
        Assert.True(match.Success, "infra/docker-compose.yml names no prom/prometheus image");
        return match.Groups[1].Value;
    }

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
