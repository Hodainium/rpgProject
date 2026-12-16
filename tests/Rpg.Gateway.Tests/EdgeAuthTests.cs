using System.Net;
using System.Net.Http.Json;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Gateway.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Gateway.Tests;

/// <summary>Spec api-gateway GW3: authentication at the edge (T4; F10, F11).</summary>
[Collection(GatewayCollection.Name)]
public class EdgeAuthTests(RedisFixture redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>No token or a bad one on a routed path: 401 at the gateway, counted, nothing forwarded.</summary>
    [Fact]
    public async Task Anonymous_401()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.CreateClient();

        foreach (var path in new[] { "/api/v1/runs/current", "/api/v1/wallet", "/api/v1/inbox/summary", "/api/v1/challenges", "/api/v1/admin/steps/redrive" })
        {
            using var response = await http.GetAsync(path, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{path}: {response.StatusCode}");
        }

        using var forged = new HttpRequestMessage(HttpMethod.Get, "/api/v1/wallet");
        forged.Headers.Authorization = new("Bearer", TestTokens.Create(Guid.NewGuid().ToString(), "mallory", [],
            signing: new(TestTokens.OtherKey, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.RsaSha256)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(forged, Ct)).StatusCode);

        Assert.Empty(upstreams.AllRequests);
        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("reason=\"bad_signature\""));
        Assert.Equal("5", Scrape.Value(metrics, "rpg_auth_rejected_total", "reason=\"missing\""));
        Assert.Equal("1", Scrape.Value(metrics, "rpg_auth_rejected_total", "reason=\"bad_signature\""));
    }

    /// <summary>F10: a service account's token (any client but a player's) is 403 1304 at the gateway; nothing forwarded.</summary>
    [Fact]
    public async Task ServiceToken_403()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", factory.TokenFor("verifier", client: "rpg-verifier"));

        using var run = await http.GetAsync("/api/v1/runs/current", Ct);
        using var wallet = await http.GetAsync("/api/v1/wallet", Ct);

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (run.StatusCode, wallet.StatusCode));
        Assert.Contains($"\"errorCode\":{ApiErrors.ServiceAccountNotAPlayer}", await run.Content.ReadAsStringAsync(Ct));
        Assert.Empty(upstreams.AllRequests);

        // D3 (user, 2026-12-16): a service account at the edge is counted (a misconfigured service or a client secret used from
        // outside), as the role it lacked; a player's request counts nothing.
        using var player = await factory.ClientFor("alice").GetAsync("/api/v1/runs/current", Ct);
        Assert.Equal(HttpStatusCode.OK, player.StatusCode);
        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("rpg_auth_forbidden_total"));
        Assert.Equal("2", Scrape.Value(metrics, "rpg_auth_forbidden_total", "role=\"player\""));
        Assert.Single(Scrape.LabelValues(metrics, "rpg_auth_forbidden_total", "role"));
    }

    /// <summary>F11: an anonymous or expired-token upload is refused before any byte of its body is forwarded.</summary>
    [Fact]
    public async Task AnonymousUpload_BodyNeverSent()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());
        using var http = factory.CreateClient();
        var path = $"/api/v1/runs/{Guid.CreateVersion7()}/actions";

        using var anonymous = await http.PostAsync(path, new ByteArrayContent(new byte[64 * 1024]), Ct);
        using var expired = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(new byte[64 * 1024]) };
        expired.Headers.Authorization = new("Bearer", TestTokens.Create(factory.PlayerIdFor("alice").ToString(), "alice", [],
            expires: DateTime.UtcNow.AddMinutes(-5), notBefore: DateTime.UtcNow.AddMinutes(-35)));
        using var expiredAnswer = await http.SendAsync(expired, Ct);

        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), (anonymous.StatusCode, expiredAnswer.StatusCode));
        Assert.Empty(upstreams.AllRequests);
    }

    /// <summary>GW3: the gateway answers the game's sign-in configuration itself, anonymously (spec player-auth A10).</summary>
    [Fact]
    public async Task AuthConfig_Anonymous()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());

        var config = await new GameServerClient(factory.CreateClient()).GetAuthConfigAsync(Ct);

        Assert.Equal(TestTokens.Issuer, config.Issuer);
        Assert.Equal("rpg-game", config.ClientId);
        Assert.Equal(["openid", "offline_access"], config.Scopes);
        Assert.Empty(upstreams.AllRequests);
    }

    /// <summary>GW3: /api/v1/info stays anonymous and is Runs' answer, forwarded.</summary>
    [Fact]
    public async Task Info_Anonymous_ForwardedToRuns()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses());

        using var response = await factory.CreateClient().GetAsync("/api/v1/info", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("runs", (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>(Ct))!["service"]);
        Assert.Null(Assert.Single(upstreams.Runs.Requests).Authorization);
    }
}
