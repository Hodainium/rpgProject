using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Gateway.Tests.Infrastructure;
using Yarp.ReverseProxy.Configuration;

namespace Rpg.Gateway.Tests;

/// <summary>Spec api-gateway GW2, 3.1: the route table (T1, T2, T3, T6).</summary>
[Collection(GatewayCollection.Name)]
public class RoutingTests(RedisFixture redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One request per route of 3.1 (and the family root without a slash), with the cluster that must get it.</summary>
    public static readonly (string Method, string Path, string Cluster)[] OnePerRoute =
    [
        ("POST", "/api/v1/runs", "runs"),
        ("POST", "/api/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11/floors/2", "runs"),
        ("POST", "/api/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11/actions", "runs"),
        ("GET", "/api/v1/runs/current?probe=1", "runs"),
        ("GET", "/api/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11/floors/2", "runs"),
        ("POST", "/api/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11/abandon", "runs"),
        ("GET", "/api/v1/info", "runs"),
        ("POST", "/api/v1/admin/outbox/redrive", "runs"),
        ("POST", "/api/v1/admin/steps/redrive", "runs"),
        ("POST", "/api/v1/admin/verdicts/redrive", "runs"),
        ("GET", "/api/v1/admin/runs/awaiting-final-fact?limit=5", "runs"),
        ("POST", "/api/v1/account/session", "economy"),
        ("POST", "/api/v1/packs/refunds", "economy"),
        ("POST", "/api/v1/packs/descent-pack/buy", "economy"),
        ("POST", "/api/v1/packs/descent-pack/open", "economy"),
        ("POST", "/api/v1/cards/item.k1/dust", "economy"),
        ("POST", "/api/v1/cards/item.k1/craft", "economy"),
        ("POST", "/api/v1/economy/gifts/claim", "economy"),
        ("GET", "/api/v1/wallet", "economy"),
        ("GET", "/api/v1/wallet/ledger", "economy"),
        ("GET", "/api/v1/packs/unopened", "economy"),
        ("GET", "/api/v1/cards/catalog", "economy"),
        ("GET", "/api/v1/packs", "economy"),
        ("GET", "/api/v1/account/other", "economy"),
        ("GET", "/api/v1/economy/other", "economy"),
        ("PUT", "/api/v1/admin/reward-rules", "economy"),
        ("POST", "/api/v1/admin/reward-cycles/reset", "economy"),
        ("GET", "/api/v1/admin/pack-types", "economy"),
        ("PUT", "/api/v1/admin/card-rates", "economy"),
        ("POST", "/api/v1/admin/economy-runs/redrive", "economy"),
        ("POST", "/api/v1/admin/economy-grants/redrive", "economy"),
        ("POST", "/api/v1/admin/economy-outbox/redrive", "economy"),
        ("POST", "/api/v1/admin/gems/grant", "economy"),
        ("POST", "/api/v1/admin/economy/gifts", "economy"),
        ("POST", "/api/v1/inbox/prompts/ack", "inbox"),
        ("POST", "/api/v1/inbox/mail/read", "inbox"),
        ("POST", "/api/v1/inbox/mail/delete", "inbox"),
        ("GET", "/api/v1/inbox/mail?limit=5", "inbox"),
        ("GET", "/api/v1/inbox", "inbox"),
        ("POST", "/api/v1/admin/inbox/redrive", "inbox"),
        ("GET", "/api/v1/challenges", "challenges"),
        ("DELETE", "/api/v1/admin/challenges/weeks/2026-W50", "challenges"),
    ];

    /// <summary>T1: every family reaches its cluster with method, path, query, body, token and encoding unchanged; the answer comes back.</summary>
    [Fact]
    public async Task Routes_ForwardEachFamily()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        var token = factory.TokenFor("alice");
        using var http = factory.CreateClient();
        var body = Encoding.UTF8.GetBytes("""{"probe":7}""");

        foreach (var (method, path, cluster) in OnePerRoute)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Authorization = new("Bearer", token);
            if (method is "POST" or "PUT")
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new("application/json");
                request.Content.Headers.ContentEncoding.Add("identity");
            }

            using var response = await http.SendAsync(request, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {path}: {response.StatusCode}");
            Assert.Contains($"\"service\":\"{cluster}\"", await response.Content.ReadAsStringAsync(Ct));
            var received = Assert.Single(upstreams.Services[cluster].Requests, r => r.Method == method && r.PathAndQuery == path);
            if (path != "/api/v1/info")
            {
                Assert.Equal($"Bearer {token}", received.Authorization);
            }

            if (method is "POST" or "PUT")
            {
                Assert.Equal(body, received.Body);
                Assert.Equal("identity", received.ContentEncoding);
            }
        }

        Assert.Equal(OnePerRoute.Length, upstreams.AllRequests.Count());
    }

    /// <summary>T2: the shipped table passes GW2's check: every route is under /api/v1/ and labelled.</summary>
    [Fact]
    public async Task RouteTable_EveryPathUnderApiV1()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.CreateClient();

        var config = factory.Services.GetRequiredService<IProxyConfigProvider>().GetConfig();

        Assert.Equal(39, config.Routes.Count);   // spec 3.1, and runs-read and economy-wallet-ledger (spec read-optimization RS10, RS16)
        Assert.All(config.Routes, r =>
        {
            Assert.StartsWith("/api/v1/", r.Match.Path!, StringComparison.Ordinal);
            Assert.False(string.IsNullOrEmpty(r.Metadata?.GetValueOrDefault("MetricRoute")), r.RouteId);
            Assert.Null(Routing.RouteTableCheck.Problem(r, config.Clusters.SingleOrDefault(c => c.ClusterId == r.ClusterId)));
        });
        Assert.Equal(Upstreams.Clusters.Order(), config.Clusters.Select(c => c.ClusterId).Order());
    }

    /// <summary>T2: a route outside /api/v1/ (another service's /internal/**, a catch-all) stops the gateway from starting.</summary>
    [Theory]
    [InlineData("/internal/{**rest}")]
    [InlineData("/{**rest}")]
    [InlineData("/api/v1/{**rest}")]
    public async Task RouteTable_RefusesInternal_AtStartup(string path)
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:bad:ClusterId"] = "runs",
            ["ReverseProxy:Routes:bad:Match:Path"] = path,
            ["ReverseProxy:Routes:bad:Metadata:MetricRoute"] = "runs",
        });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Gateway route 'bad'", error.ToString());
    }

    /// <summary>T2: a cluster without its address (no default) stops the gateway from starting.</summary>
    [Fact]
    public async Task RouteTable_ClusterWithoutAddress_RefusesToStart()
    {
        await using var upstreams = await Upstreams.StartAsync();
        var addresses = upstreams.Addresses();
        addresses.Remove("inbox");
        await using var factory = new GatewayFactory(redis.ConnectionString, addresses);

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("Gateway cluster 'inbox'", error.ToString());
    }

    /// <summary>T3, F9: an unrouted path, /internal/** included, is the gateway's 404 and is never forwarded.</summary>
    [Fact]
    public async Task Unrouted_404_NothingForwarded()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.ClientFor("alice");

        foreach (var path in new[]
                 {
                     "/internal/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11", "/internal/v1/accounts/x/run-start", "/api/v1/nope",
                     "/api/v1/internal/challenges", "/api/v1/admin/other", "/api/v1/analytics/summary",
                 })
        {
            using var response = await http.GetAsync(path, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{path}: {response.StatusCode}");
        }

        // The gateway's own scrape, never a service's.
        Assert.Contains("service=\"rpg-gateway\"", await http.GetStringAsync("/metrics", Ct));
        Assert.Empty(upstreams.AllRequests);
    }

    /// <summary>T6: the routes with a bucket are exactly the endpoints mapped with <c>.RateLimited</c> before this slice, and the run reads added since.</summary>
    [Fact]
    public async Task RateLimitedRoutes_AreExactlyTodays()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.CreateClient();

        var limited = factory.Services.GetRequiredService<IProxyConfigProvider>().GetConfig().Routes
            .Where(r => r.Metadata?.ContainsKey("RateLimitBucket") == true)
            .Select(r => $"{string.Join(',', r.Match.Methods ?? [])} {r.Match.Path} {r.Metadata!["RateLimitBucket"]}")
            .Order(StringComparer.Ordinal);

        // Runs (RunEndpoints, RunActionEndpoints), EconomyProxy and InboxProxy as of 2026-12-16; ChallengesProxy had none.
        string[] before =
        [
            "POST /api/v1/runs runs",
            "POST /api/v1/runs/{runId}/floors/{floor} floors",
            "POST /api/v1/runs/{runId}/actions actions",
            "POST /api/v1/account/session actions",
            "POST /api/v1/packs/refunds actions",
            "POST /api/v1/packs/{packId}/buy actions",
            "POST /api/v1/packs/{packId}/open actions",
            "POST /api/v1/cards/{cardId}/dust actions",
            "POST /api/v1/cards/{cardId}/craft actions",
            "POST /api/v1/economy/gifts/claim actions",
            "POST /api/v1/inbox/prompts/ack actions",
            "POST /api/v1/inbox/mail/read actions",
            "POST /api/v1/inbox/mail/delete actions",
            "GET /api/v1/runs/{runId} reads",   // spec read-optimization RS10, 2026-12-26
        ];
        Assert.Equal(before.Order(StringComparer.Ordinal), limited);
    }
}
