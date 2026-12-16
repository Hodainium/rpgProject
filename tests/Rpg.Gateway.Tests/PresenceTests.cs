using System.Net;
using System.Net.Http.Json;
using Rpg.Client;
using Rpg.Contracts.Presence;
using Rpg.Gateway.Presence;
using Rpg.Gateway.Tests.Infrastructure;
using StackExchange.Redis;

namespace Rpg.Gateway.Tests;

/// <summary>
/// Spec api-gateway GW6: presence at the edge (T11, moved from <c>RunAuthorityTests.Gauges_PresenceAndRuns</c>, its presence half).
/// The presence sets are global keys, so each test uses a Redis database of its own, flushed first.
/// </summary>
[Collection(GatewayCollection.Name)]
public class PresenceTests(RedisFixture redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(string Redis, IDatabase Db)> DatabaseAsync(int database)
    {
        var admin = await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString + ",allowAdmin=true");
        await admin.GetServers().Single().FlushDatabaseAsync(database);
        return (redis.ConnectionString + $",defaultDatabase={database}", admin.GetDatabase(database));
    }

    /// <summary>Every authenticated request routed counts as online, whichever service it is for.</summary>
    [Fact]
    public async Task Presence_TouchedForEveryCluster()
    {
        var (connection, db) = await DatabaseAsync(6);
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(connection, upstreams.Addresses());

        foreach (var (player, path) in new[]
                 {
                     ("runner", "/api/v1/runs/current"), ("trader", "/api/v1/wallet"), ("reader", "/api/v1/inbox/summary"), ("climber", "/api/v1/challenges"),
                 })
        {
            using var response = await factory.ClientFor(player).GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        foreach (var player in new[] { "runner", "trader", "reader", "climber" })
        {
            await WaitForAsync(async () => await db.SortedSetScoreAsync(PresenceTracker.OnlineKey, factory.PlayerIdFor(player).ToString("D")) is not null, player);
        }
    }

    /// <summary>An anonymous request, an unrouted path and a refused service token leave presence untouched.</summary>
    [Fact]
    public async Task Presence_NotForAnonymous()
    {
        var (connection, db) = await DatabaseAsync(7);
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(connection, upstreams.Addresses());

        using var info = await factory.CreateClient().GetAsync("/api/v1/info", Ct);
        using var unrouted = await factory.ClientFor("lost").GetAsync("/api/v1/nope", Ct);
        using var service = factory.CreateClient();
        service.DefaultRequestHeaders.Authorization = new("Bearer", factory.TokenFor("svc", client: "rpg-verifier"));
        using var refused = await service.GetAsync("/api/v1/wallet", Ct);
        using var player = await factory.ClientFor("seen").GetAsync("/api/v1/wallet", Ct);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Forbidden), (info.StatusCode, unrouted.StatusCode, refused.StatusCode));
        await WaitForAsync(async () => await db.SortedSetLengthAsync(PresenceTracker.OnlineKey) == 1, "the one player");
        Assert.NotNull(await db.SortedSetScoreAsync(PresenceTracker.OnlineKey, factory.PlayerIdFor("seen").ToString("D")));
    }

    /// <summary>The heartbeat is the gateway's: 204, 400 for an unknown activity, 401 anonymous; nothing forwarded.</summary>
    [Fact]
    public async Task Heartbeat_204_And_400()
    {
        var (connection, db) = await DatabaseAsync(8);
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(connection, upstreams.Addresses());
        using var http = factory.ClientFor("alice");

        using var ok = await http.PostAsJsonAsync("/api/v1/presence", new { activity = "Battle" }, Ct);
        using var bad = await http.PostAsJsonAsync("/api/v1/presence", new { activity = 42 }, Ct);
        using var anonymous = await factory.CreateClient().PostAsJsonAsync("/api/v1/presence", new { activity = "Map" }, Ct);

        Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized),
            (ok.StatusCode, bad.StatusCode, anonymous.StatusCode));
        Assert.NotNull(await db.SortedSetScoreAsync(PresenceTracker.BattleKey, factory.PlayerIdFor("alice").ToString("D")));
        Assert.Empty(upstreams.AllRequests);
    }

    /// <summary>
    /// Review fix: the heartbeat keeps the small body limit it had in Runs (64 KB, spec upload-compression U10), declared or streamed;
    /// the gateway's coarse 8 MB cap is for the routes it forwards.
    /// </summary>
    [Fact]
    public async Task Heartbeat_BodyOverTheSmallLimit_413()
    {
        var (connection, _) = await DatabaseAsync(10);
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(connection, upstreams.Addresses());
        using var http = factory.ClientFor("alice");
        var padded = $$"""{"activity":"Map","pad":"{{new string('x', 100 * 1024)}}"}""";

        using var declared = await http.PostAsync("/api/v1/presence",
            new StringContent(padded, System.Text.Encoding.UTF8, "application/json"), Ct);
        using var chunked = new HttpRequestMessage(HttpMethod.Post, "/api/v1/presence")
        {
            Content = new StringContent(padded, System.Text.Encoding.UTF8, "application/json"),
        };
        chunked.Headers.TransferEncodingChunked = true;   // no Content-Length: the limit is met while reading
        using var streamed = await http.SendAsync(chunked, Ct);
        using var small = await http.PostAsJsonAsync("/api/v1/presence", new { activity = "Map" }, Ct);

        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.NoContent),
            (declared.StatusCode, streamed.StatusCode, small.StatusCode));
    }

    /// <summary>F1: with Runs down the heartbeat still works (no upstream is involved).</summary>
    [Fact]
    public async Task Heartbeat_WorksWithRunsDown()
    {
        var (connection, _) = await DatabaseAsync(9);
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(connection,
            upstreams.Addresses(new Dictionary<string, string> { ["runs"] = GatewayFactory.Down() }));
        var client = new GameServerClient(factory.CreateClient(), factory.TokenFor("alice"));

        await client.HeartbeatAsync(new PresenceRequest(PresenceActivity.Menu), Ct);

        using var run = await factory.ClientFor("alice").GetAsync("/api/v1/runs/current", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, run.StatusCode);
    }

    /// <summary>The gauges: online within 5 minutes and in battle within 2, trimmed past their windows (moved from Runs).</summary>
    [Fact]
    public async Task Gauges_OnlineAndInBattle()
    {
        var (connection, db) = await DatabaseAsync(5);
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(connection, upstreams.Addresses());
        var alice = new GameServerClient(factory.CreateClient(), factory.TokenFor("alice"));
        var bob = new GameServerClient(factory.CreateClient(), factory.TokenFor("bob"));
        await alice.HeartbeatAsync(new PresenceRequest(PresenceActivity.Map), Ct);
        await bob.HeartbeatAsync(new PresenceRequest(PresenceActivity.Battle), Ct);
        // carol was last seen 6 minutes ago, dave left a battle 3 minutes ago.
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await db.SortedSetAddAsync(PresenceTracker.OnlineKey, "carol", now - 360);
        await db.SortedSetAddAsync(PresenceTracker.OnlineKey, "dave", now - 30);
        await db.SortedSetAddAsync(PresenceTracker.BattleKey, "dave", now - 180);

        var metrics = await Scrape.UntilAsync(factory, text => Scrape.Value(text, "rpg_players_online") == "3");

        Assert.Equal("3", Scrape.Value(metrics, "rpg_players_online"));  // alice, bob, dave
        Assert.Equal("1", Scrape.Value(metrics, "rpg_players_in_battle"));  // bob
        Assert.Null(await db.SortedSetScoreAsync(PresenceTracker.OnlineKey, "carol"));  // trimmed

        await bob.HeartbeatAsync(new PresenceRequest(PresenceActivity.Menu), Ct);
        metrics = await Scrape.UntilAsync(factory, text => Scrape.Value(text, "rpg_players_in_battle") == "0");
        Assert.Equal("0", Scrape.Value(metrics, "rpg_players_in_battle"));
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"presence: {what}");
            await Task.Delay(100, Ct);
        }
    }
}
