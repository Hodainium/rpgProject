using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Gateway.Tests.Infrastructure;

namespace Rpg.Gateway.Tests;

/// <summary>Spec api-gateway 5 (T12) and GW10 (T13): bounded labels, the trace across the hop, readiness.</summary>
[Collection(GatewayCollection.Name)]
public class ObservabilityTests(RedisFixture redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HashSet<string> MetricRoutes =
        ["runs", "runs-admin", "economy", "economy-admin", "inbox", "inbox-admin", "challenges", "challenges-admin"];

    /// <summary>T12: the route label is only 3.1's MetricRoute values (never a path); the unavailable counter has only cluster and status (D6).</summary>
    [Fact]
    public async Task Metrics_RouteLabels_Bounded()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString,
            upstreams.Addresses(new Dictionary<string, string> { ["challenges"] = GatewayFactory.Down() }));
        using var http = factory.ClientFor("alice");

        foreach (var (method, path, _) in RoutingTests.OnePerRoute)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            using var response = await http.SendAsync(request, Ct);
        }

        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("route=\"challenges-admin\""));
        var routes = Scrape.LabelValues(metrics, "rpg_proxy_requests_total", "route");
        Assert.Equal(MetricRoutes.Order(), routes.Order());
        Assert.Empty(Scrape.LabelValues(metrics, "rpg_proxy_unavailable_total", "error"));
        var failed = Scrape.NonZero(metrics, "rpg_proxy_unavailable_total");
        Assert.All(failed, l => Assert.Contains("cluster=\"challenges\"", l));
        Assert.NotEmpty(failed);
        Assert.DoesNotContain(metrics.Split('\n'), l => l.StartsWith("rpg_", StringComparison.Ordinal) && l.Contains("0193b3c1", StringComparison.Ordinal));
    }

    /// <summary>
    /// Spec api-gateway D6: every cluster's 503, 504 and 502 series exist at 0 before any request, so the first failure is a 0 → 1
    /// change Prometheus' increase() sees (GatewayUpstreamUnreachable counts it).
    /// </summary>
    [Fact]
    public async Task UnavailableSeries_PrecreatedAtZero()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());

        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("rpg_proxy_unavailable_total{"));

        foreach (var cluster in Upstreams.Clusters)
        {
            foreach (var status in new[] { "503", "504", "502" })
            {
                Assert.Equal("0", Scrape.Value(metrics, "rpg_proxy_unavailable_total", $"cluster=\"{cluster}\"", $"status=\"{status}\""));
            }
        }

        Assert.Equal(12, metrics.Split('\n').Count(l => l.StartsWith("rpg_proxy_unavailable_total{", StringComparison.Ordinal)));
        Assert.Empty(upstreams.AllRequests);
    }

    /// <summary>D6: a cluster added by a reload of the route table gets its three series at 0 too.</summary>
    [Fact]
    public async Task UnavailableSeries_PrecreatedForAClusterAddedByReload()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        await Scrape.UntilAsync(factory, text => text.Contains("rpg_proxy_unavailable_total{"));

        var configuration = (IConfigurationRoot)factory.Services.GetRequiredService<IConfiguration>();
        configuration["ReverseProxy:Clusters:extra:Destinations:main:Address"] = GatewayFactory.Down();
        configuration["ReverseProxy:Clusters:extra:HttpRequest:ActivityTimeout"] = "00:00:10";
        configuration.Reload();

        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("cluster=\"extra\""));
        foreach (var status in new[] { "503", "504", "502" })
        {
            Assert.Equal("0", Scrape.Value(metrics, "rpg_proxy_unavailable_total", "cluster=\"extra\"", $"status=\"{status}\""));
        }
    }

    /// <summary>T12, 5.2: YARP forwards traceparent; the service's parent is the gateway's span, in the caller's trace.</summary>
    [Fact]
    public async Task Trace_ParentForwarded()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        // A client that sends the caller's traceparent as it is (an in-process HttpClient would put its own span in between).
        using var http = new HttpClient(new SocketsHttpHandler { ActivityHeadersPropagator = null }) { BaseAddress = factory.CreateClient().BaseAddress };
        http.DefaultRequestHeaders.Authorization = new("Bearer", factory.TokenFor("alice"));
        var traceId = ActivityTraceId.CreateRandom();
        var callerSpan = ActivitySpanId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/wallet");
        request.Headers.Add("traceparent", $"00-{traceId}-{callerSpan}-01");

        using var response = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var forwarded = Assert.Single(upstreams.Economy.Requests).Traceparent;
        Assert.True(ActivityContext.TryParse(forwarded, null, out var context), forwarded);
        Assert.Equal(traceId, context.TraceId);
        Assert.NotEqual(callerSpan, context.SpanId);   // a span of the gateway's own sits between
    }

    /// <summary>T13, F5: Redis down → ready, degraded; the gateway keeps routing (limits fail open).</summary>
    [Fact]
    public async Task Ready_WithRedisDown_Degraded()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(GatewayFactory.RedisDown(), upstreams.Addresses());
        using var http = factory.CreateClient();

        var (code, report) = await ReadyAsync(http);

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Contains("\"name\":\"redis\",\"status\":\"Degraded\"", report);
        Assert.Equal(HttpStatusCode.OK, (await factory.ClientFor("alice").GetAsync("/api/v1/wallet", Ct)).StatusCode);
    }

    /// <summary>T13, GW10: every upstream down → still ready (no upstream is part of readiness).</summary>
    [Fact]
    public async Task Ready_WithEveryUpstreamDown_StillReady()
    {
        await using var factory = new GatewayFactory(redis.ConnectionString,
            Upstreams.Clusters.ToDictionary(c => c, _ => GatewayFactory.Down()));
        using var http = factory.CreateClient();

        var (code, report) = await ReadyAsync(http);

        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Contains("\"status\":\"Healthy\"", report);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await factory.ClientFor("alice").GetAsync("/api/v1/wallet", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live", Ct)).StatusCode);
    }

    /// <summary>/health/ready once Redis has had its chance to connect (or fail).</summary>
    private static async Task<(HttpStatusCode, string)> ReadyAsync(HttpClient http)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            using var response = await http.GetAsync("/health/ready", Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            if (body.Contains("\"name\":\"redis\",\"status\":\"Healthy\"") || DateTime.UtcNow > deadline
                || (body.Contains("Degraded") && body.Contains("Redis not connected")))
            {
                return (response.StatusCode, body);
            }

            await Task.Delay(200, Ct);
        }
    }
}
