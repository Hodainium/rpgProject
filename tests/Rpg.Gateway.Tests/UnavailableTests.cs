using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Rpg.Contracts.Api.V1;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rpg.Gateway.Routing;
using Rpg.Gateway.Tests.Infrastructure;
using Yarp.ReverseProxy.Forwarder;

namespace Rpg.Gateway.Tests;

/// <summary>
/// Spec api-gateway GW7, GW8: a service down, slow or broken, and the gateway never retrying (T8, T9, T10; F1-F3b, F8, F13, F14).
/// </summary>
[Collection(GatewayCollection.Name)]
public class UnavailableTests(RedisFixture redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One read per cluster (all unlimited).</summary>
    private static readonly Dictionary<string, string> ReadOf = new()
    {
        ["runs"] = "/api/v1/runs/current", ["economy"] = "/api/v1/wallet", ["inbox"] = "/api/v1/inbox/summary", ["challenges"] = "/api/v1/challenges",
    };

    /// <summary>
    /// F1, F2: a cluster that cannot be reached answers 503 1501 with Retry-After 5 on its routes only; the other services are served.
    /// For Runs: the wallet, the inbox and the challenges keep working (the reason for the slice).
    /// </summary>
    [Theory]
    [InlineData("runs")]
    [InlineData("economy")]
    [InlineData("inbox")]
    [InlineData("challenges")]
    public async Task ServiceDown_503_1501_OnItsRoutesOnly(string down)
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString,
            upstreams.Addresses(new Dictionary<string, string> { [down] = GatewayFactory.Down() }));
        using var http = factory.ClientFor("alice");

        foreach (var (cluster, path) in ReadOf)
        {
            using var response = await http.GetAsync(path, Ct);
            if (cluster == down)
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
                var problem = await response.Content.ReadAsStringAsync(Ct);
                Assert.Contains($"\"errorCode\":{ApiErrors.ServiceUnavailable}", problem);
                Assert.Contains($"\"title\":\"{char.ToUpperInvariant(down[0])}{down[1..]} unavailable\"", problem);
            }
            else
            {
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{cluster} with {down} down: {response.StatusCode}");
            }
        }

        var metrics = await Scrape.UntilAsync(factory, text => Scrape.NonZero(text, "rpg_proxy_unavailable_total").Count > 0);
        Assert.Equal("1", Scrape.Value(metrics, "rpg_proxy_unavailable_total", $"cluster=\"{down}\"", "status=\"503\""));
        Assert.Single(Scrape.NonZero(metrics, "rpg_proxy_unavailable_total"));   // that cluster's 503 only
    }

    /// <summary>F13: whatever a service answers itself, its own 503 1501 included, is passed through unchanged.</summary>
    [Fact]
    public async Task ServiceError_PassedThrough()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.ClientFor("alice");
        upstreams.Economy.Answer = context => Problem(context, 409, ApiErrors.CardLockedByRun, "Card locked");
        upstreams.Runs.Answer = context => Problem(context, 413, null, "Request body too large");
        upstreams.Inbox.Answer = async context =>
        {
            context.Response.Headers.RetryAfter = "17";
            await Problem(context, 503, ApiErrors.ServiceUnavailable, "Database unavailable");
        };
        upstreams.Challenges.Answer = context =>
        {
            context.Response.StatusCode = 404;   // an empty answer stays empty: no status code page is added
            return Task.CompletedTask;
        };

        using var economy = await http.PostAsJsonAsync("/api/v1/packs/p/open", new { }, Ct);
        using var runs = await http.PostAsJsonAsync($"/api/v1/runs/{Guid.CreateVersion7()}/actions", new { }, Ct);
        using var inbox = await http.GetAsync("/api/v1/inbox/summary", Ct);
        using var challenges = await http.GetAsync("/api/v1/challenges/missing", Ct);

        Assert.Equal(HttpStatusCode.Conflict, economy.StatusCode);
        Assert.Contains($"\"errorCode\":{ApiErrors.CardLockedByRun}", await economy.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, runs.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, inbox.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(17), inbox.Headers.RetryAfter?.Delta);
        Assert.Contains("Database unavailable", await inbox.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.NotFound, challenges.StatusCode);
        Assert.Empty(await challenges.Content.ReadAsByteArrayAsync(Ct));
        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("route=\"challenges\""));
        Assert.Empty(Scrape.NonZero(metrics, "rpg_proxy_unavailable_total"));   // none was the gateway's own
        Assert.Equal("1", Scrape.Value(metrics, "rpg_proxy_requests_total", "route=\"inbox\"", "status_class=\"5xx\""));
    }

    /// <summary>F3: reached, no answer within the cluster's ActivityTimeout → 504, no errorCode, no Retry-After (it may have done the work).</summary>
    [Fact]
    public async Task SlowService_504_AfterActivityTimeout_NoRetryAfter()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:runs:HttpRequest:ActivityTimeout"] = "00:00:01",
        });
        using var http = factory.ClientFor("alice");
        upstreams.Runs.Answer = async context => await Task.Delay(TimeSpan.FromSeconds(5), context.RequestAborted);

        using var response = await http.PostAsJsonAsync("/api/v1/runs", new { }, Ct);

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Null(response.Headers.RetryAfter);
        var problem = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"title\":\"Runs timed out\"", problem);
        Assert.DoesNotContain("errorCode", problem);
        Assert.Single(upstreams.Runs.Requests);   // it reached Runs
        var metrics = await Scrape.UntilAsync(factory, text => Scrape.NonZero(text, "rpg_proxy_unavailable_total").Count > 0);
        Assert.Equal("1", Scrape.Value(metrics, "rpg_proxy_unavailable_total", "cluster=\"runs\"", "status=\"504\""));
    }

    /// <summary>F3b: reached, and the connection broke before an answer → 502, no errorCode, no Retry-After.</summary>
    [Fact]
    public async Task ConnectionBroken_502()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var broken = new BrokenService();
        await using var factory = new GatewayFactory(redis.ConnectionString,
            upstreams.Addresses(new Dictionary<string, string> { ["economy"] = broken.Address }));
        using var http = factory.ClientFor("alice");

        using var response = await http.PostAsJsonAsync("/api/v1/packs/p/open", new { }, Ct);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Null(response.Headers.RetryAfter);
        var problem = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"title\":\"Economy failed\"", problem);
        Assert.DoesNotContain("errorCode", problem);
        var metrics = await Scrape.UntilAsync(factory, text => Scrape.NonZero(text, "rpg_proxy_unavailable_total").Count > 0);
        Assert.Equal("1", Scrape.Value(metrics, "rpg_proxy_unavailable_total", "cluster=\"economy\"", "status=\"502\""));
    }

    /// <summary>GW7 (a): refused → 503 1501 and the service saw nothing (it was stopped before the call).</summary>
    [Fact]
    public async Task Refused_503_1501_NothingSent()
    {
        var stopped = await StandIn.StartAsync("runs");
        var address = stopped.Address;
        await stopped.DisposeAsync();
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString,
            upstreams.Addresses(new Dictionary<string, string> { ["runs"] = address }));

        using var response = await factory.ClientFor("alice").PostAsJsonAsync("/api/v1/runs", new { }, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains($"\"errorCode\":{ApiErrors.ServiceUnavailable}", await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(stopped.Requests);
    }

    /// <summary>
    /// GW7 (a), review fix: a service that never accepts the connection (its host drops the packets) is "not reached" too: once the
    /// connect timeout passes, 503 1501 with Retry-After, never a 504 or no answer. The connect never completes here (a callback that
    /// waits forever), so the gateway's own <see cref="GatewayHttpClientFactory.ConnectTimeout"/> cuts it, as a dropped SYN would.
    /// </summary>
    [Fact]
    public async Task ConnectTimeout_503_1501()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        factory.TestServices = services => services.AddSingleton<IForwarderHttpClientFactory, NeverConnects>();

        using var response = await factory.ClientFor("alice").PostAsJsonAsync("/api/v1/runs", new { }, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains($"\"errorCode\":{ApiErrors.ServiceUnavailable}", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
        Assert.Empty(upstreams.AllRequests);
        var metrics = await Scrape.UntilAsync(factory, text => Scrape.NonZero(text, "rpg_proxy_unavailable_total").Count > 0);
        Assert.Equal("1", Scrape.Value(metrics, "rpg_proxy_unavailable_total", "cluster=\"runs\"", "status=\"503\""));
    }

    /// <summary>The gateway's client settings, but a connect that never completes (only the connect timeout ends it).</summary>
    private sealed class NeverConnects(ILogger<ForwarderHttpClientFactory> logger) : ForwarderHttpClientFactory(logger)
    {
        protected override void ConfigureHandler(ForwarderHttpClientContext context, SocketsHttpHandler handler)
        {
            base.ConfigureHandler(context, handler);
            handler.ConnectTimeout = GatewayHttpClientFactory.ConnectTimeout;
            handler.ConnectCallback = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            };
        }
    }

    /// <summary>F8: the player goes away mid-request: YARP cancels the upstream call; nothing is counted as unavailable.</summary>
    [Fact]
    public async Task ClientGone_NoAnswer_NotCountedUnavailable()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        var cancelled = new TaskCompletionSource();
        upstreams.Runs.Answer = async context =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
            }
        };
        using var http = factory.ClientFor("alice");
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        gone.CancelAfter(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => http.GetAsync("/api/v1/runs/current", gone.Token));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);   // the upstream call was cancelled too

        using var after = await http.GetAsync("/api/v1/wallet", Ct);
        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("route=\"economy\""));
        Assert.Empty(Scrape.NonZero(metrics, "rpg_proxy_unavailable_total"));
        Assert.Null(Scrape.Value(metrics, "rpg_proxy_requests_total", "route=\"runs\""));
    }

    /// <summary>
    /// F14, GW8: the gateway sends one upstream request per incoming one; a write that reached a service and failed is not tried
    /// again (a run start, an upload, a pack open: each a new connection, each sent once). Known limit L4 (spec api-gateway 7): .NET's
    /// own connection handler resends a request <b>without a body</b> whose connection closed before any answer byte; YARP adds no
    /// retry of its own.
    /// </summary>
    [Fact]
    public async Task NoRetry_OneUpstreamRequestPerRequest()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var broken = new BrokenService();
        await using var factory = new GatewayFactory(redis.ConnectionString,
            upstreams.Addresses(new Dictionary<string, string> { ["runs"] = broken.Address, ["economy"] = broken.Address }));
        using var http = factory.ClientFor("alice");

        using var start = await http.PostAsJsonAsync("/api/v1/runs", new { probe = 1 }, Ct);
        using var upload = await http.PostAsJsonAsync($"/api/v1/runs/{Guid.CreateVersion7()}/actions", new { probe = 2 }, Ct);
        using var open = await http.PostAsJsonAsync("/api/v1/packs/p/open", new { probe = 3 }, Ct);

        Assert.Equal((HttpStatusCode.BadGateway, HttpStatusCode.BadGateway, HttpStatusCode.BadGateway), (start.StatusCode, upload.StatusCode, open.StatusCode));
        Assert.Equal(3, broken.Connections);
    }

    private static async Task Problem(HttpContext context, int status, int? errorCode, string title)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new Dictionary<string, object?>
        {
            ["status"] = status, ["title"] = title, ["errorCode"] = errorCode,
        }, context.RequestAborted);
    }
}
