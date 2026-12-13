using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Rpg.Hosting.Tests.Observability;

/// <summary>
/// Spec observability 6.1, 6.2: a Prometheus of the image docker-compose.yml deploys (as <see cref="AlertRuleTests"/>), its TSDB
/// backfilled with <see cref="SpikeScrape"/> before it starts, so the dashboards' queries are parsed by the version that runs
/// them, and the Overview's return the spike.
/// </summary>
public sealed partial class PrometheusFixture : IAsyncLifetime
{
    private IContainer? _container;
    private HttpClient? _http;

    public async ValueTask InitializeAsync()
    {
        _container = new ContainerBuilder(Image())
            .WithEntrypoint("/bin/sh", "-c")
            .WithCommand("promtool tsdb create-blocks-from openmetrics /fixture/spike.om /prometheus "
                + "&& exec prometheus --config.file=/etc/prometheus/prometheus.yml --storage.tsdb.path=/prometheus")
            .WithResourceMapping(Encoding.UTF8.GetBytes(SpikeScrape.OpenMetrics()), "/fixture/spike.om")
            .WithPortBinding(9090, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9090).ForPath("/-/ready")))
            .Build();
        await _container.StartAsync(TestContext.Current.CancellationToken);
        _http = new HttpClient { BaseAddress = new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(9090)}") };
    }

    /// <summary>Runs <paramref name="expr"/> at <paramref name="time"/>: the status, the error, and how many series came back.</summary>
    public async Task<(bool Ok, string? Error, int Series)> QueryAsync(string expr, long time, CancellationToken ct)
    {
        using var body = new FormUrlEncodedContent([new("query", expr), new("time", time.ToString(System.Globalization.CultureInfo.InvariantCulture))]);
        using var response = await _http!.PostAsync("/api/v1/query", body, ct);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var ok = json.GetProperty("status").GetString() == "success";
        var error = json.TryGetProperty("error", out var e) ? e.GetString() : null;
        var series = ok && json.GetProperty("data").GetProperty("result") is { ValueKind: JsonValueKind.Array } result
            ? result.GetArrayLength()
            : 0;
        return (ok, error, series);
    }

    public async ValueTask DisposeAsync()
    {
        _http?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    private static string Image()
    {
        var compose = File.ReadAllText(Path.Combine(Dashboards.Root, "infra", "docker-compose.yml"));
        var match = PrometheusImage().Match(compose);
        return match.Success ? match.Groups[1].Value : throw new InvalidOperationException("docker-compose.yml names no prom/prometheus image");
    }

    [GeneratedRegex(@"image:\s*(prom/prometheus:\S+)")]
    private static partial Regex PrometheusImage();
}
