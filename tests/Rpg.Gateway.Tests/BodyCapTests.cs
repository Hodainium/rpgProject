using System.Net;
using System.Security.Cryptography;
using Rpg.Gateway.Tests.Infrastructure;

namespace Rpg.Gateway.Tests;

/// <summary>Spec api-gateway GW5: bodies pass through untouched under one coarse cap (T7; F12).</summary>
[Collection(GatewayCollection.Name)]
public class BodyCapTests(RedisFixture redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> SmallCap = new() { ["Gateway:MaxRequestBodyBytes"] = "4096" };

    /// <summary>A declared Content-Length over the cap is 413 before anything is read or forwarded, token or not.</summary>
    [Fact]
    public async Task BodyCap_DeclaredLength_413()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), SmallCap);
        using var http = factory.ClientFor("alice");

        using var player = await http.PostAsync($"/api/v1/runs/{Guid.CreateVersion7()}/actions", new ByteArrayContent(new byte[8192]), Ct);
        using var anonymous = await factory.CreateClient().PostAsync("/api/v1/packs/p/open", new ByteArrayContent(new byte[8192]), Ct);
        using var under = await http.PostAsync($"/api/v1/runs/{Guid.CreateVersion7()}/actions", new ByteArrayContent(new byte[4096]), Ct);

        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.OK),
            (player.StatusCode, anonymous.StatusCode, under.StatusCode));
        Assert.Single(upstreams.AllRequests);
    }

    /// <summary>A body without a length that streams past the cap is 413 too (the server's limit, read as YARP sends it on).</summary>
    [Fact]
    public async Task BodyCap_Streamed_413()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), SmallCap);
        using var http = factory.ClientFor("alice");
        using var content = new StreamContent(new MemoryStream(new byte[64 * 1024]));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/runs/{Guid.CreateVersion7()}/actions") { Content = content };
        request.Headers.TransferEncodingChunked = true;

        using var response = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("rpg_proxy_requests_total{"));
        Assert.Empty(Scrape.NonZero(metrics, "rpg_proxy_unavailable_total"));   // the client's body, no service's failure
    }

    /// <summary>A compressed upload reaches the service with the same bytes and the same Content-Encoding: the gateway never inflates.</summary>
    [Fact]
    public async Task CompressedBody_PassesThroughUntouched()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.ClientFor("alice");
        var bytes = RandomNumberGenerator.GetBytes(256 * 1024);   // what Brotli bytes are to the gateway: opaque
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentEncoding.Add("br");
        content.Headers.ContentType = new("application/json");

        using var response = await http.PostAsync($"/api/v1/runs/{Guid.CreateVersion7()}/actions", content, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var received = Assert.Single(upstreams.Runs.Requests);
        Assert.Equal("br", received.ContentEncoding);
        Assert.Equal(bytes, received.Body);
    }
}
