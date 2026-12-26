using System.Net;
using System.Net.Http.Json;
using Rpg.Contracts.Api.V1;
using Rpg.Gateway.Tests.Infrastructure;
using StackExchange.Redis;

namespace Rpg.Gateway.Tests;

/// <summary>Spec api-gateway GW4: the per-player rate limits, moved from Runs unchanged (T5; F5, F6).</summary>
[Collection(GatewayCollection.Name)]
public class RateLimitTests(RedisFixture redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every bucket at one token, refilled once in 1000 s.</summary>
    private static readonly Dictionary<string, string?> OneToken = new()
    {
        ["RateLimit:Buckets:actions:Capacity"] = "1", ["RateLimit:Buckets:actions:RefillPerSecond"] = "0.001",
        ["RateLimit:Buckets:runs:Capacity"] = "1", ["RateLimit:Buckets:runs:RefillPerSecond"] = "0.001",
        ["RateLimit:Buckets:floors:Capacity"] = "1", ["RateLimit:Buckets:floors:RefillPerSecond"] = "0.001",
        ["RateLimit:Buckets:reads:Capacity"] = "1", ["RateLimit:Buckets:reads:RefillPerSecond"] = "0.001",
    };

    private static readonly (string Path, string Cluster, string Bucket)[] Limited =
    [
        ("/api/v1/runs", "runs", "runs"),
        ("/api/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11/floors/1", "runs", "floors"),
        ("/api/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11/actions", "runs", "actions"),
        ("/api/v1/account/session", "economy", "actions"),
        ("/api/v1/packs/refunds", "economy", "actions"),
        ("/api/v1/packs/p/buy", "economy", "actions"),
        ("/api/v1/packs/p/open", "economy", "actions"),
        ("/api/v1/cards/c/dust", "economy", "actions"),
        ("/api/v1/cards/c/craft", "economy", "actions"),
        ("/api/v1/economy/gifts/claim", "economy", "actions"),
        ("/api/v1/inbox/prompts/ack", "inbox", "actions"),
        ("/api/v1/inbox/mail/read", "inbox", "actions"),
        ("/api/v1/inbox/mail/delete", "inbox", "actions"),
    ];

    /// <summary>
    /// GW4: each limited route draws from its bucket: the second call is 429 1201 with a Retry-After of at least a second, never
    /// forwarded, counted by bucket, under the key format Runs used (<c>ratelimit:{playerId}:{bucket}</c>).
    /// </summary>
    [Fact]
    public async Task RateLimit_PerRouteBucket()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), OneToken);
        var db = (await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString)).GetDatabase();

        foreach (var (path, cluster, bucket) in Limited)
        {
            var player = $"p-{Guid.NewGuid():N}";
            using var http = factory.ClientFor(player);
            using var first = await http.PostAsJsonAsync(path, new { probe = 1 }, Ct);
            using var second = await http.PostAsJsonAsync(path, new { probe = 2 }, Ct);

            Assert.True(first.StatusCode == HttpStatusCode.OK, $"{path}: {first.StatusCode}");
            Assert.True(second.StatusCode == HttpStatusCode.TooManyRequests, $"{path}: {second.StatusCode}");
            Assert.Contains($"\"errorCode\":{ApiErrors.RateLimited}", await second.Content.ReadAsStringAsync(Ct));
            Assert.InRange(second.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1000));
            Assert.Single(upstreams.Services[cluster].RequestsTo(path));
            Assert.True(await db.KeyExistsAsync($"ratelimit:{factory.PlayerIdFor(player):D}:{bucket}"), path);
            upstreams.Services[cluster].Requests.Clear();
        }

        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("bucket=\"floors\""));
        Assert.Equal("11", Scrape.Value(metrics, "rpg_rate_limited_total", "bucket=\"actions\""));
        Assert.Equal("1", Scrape.Value(metrics, "rpg_rate_limited_total", "bucket=\"runs\""));
        Assert.Equal("1", Scrape.Value(metrics, "rpg_rate_limited_total", "bucket=\"floors\""));
    }

    /// <summary>
    /// Spec read-optimization RS10: a run's summary and the current run share the <c>reads</c> bucket; nothing else under a run
    /// draws from it.
    /// </summary>
    [Fact]
    public async Task RateLimit_RunReads_ShareTheirBucket()
    {
        const string run = "/api/v1/runs/0193b3c1-7a3e-7cc1-9a51-1f6e0c9d2a11";
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), OneToken);
        using var http = factory.ClientFor($"p-{Guid.NewGuid():N}");

        using var first = await http.GetAsync(run, Ct);
        using var second = await http.GetAsync(run, Ct);
        using var current = await http.GetAsync("/api/v1/runs/current", Ct);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests),
            (first.StatusCode, second.StatusCode, current.StatusCode));
        foreach (var path in new[] { $"{run}/resume", $"{run}/battles/2", $"{run}/floors/0", $"{run}/steps" })
        {
            using var other = await http.GetAsync(path, Ct);
            Assert.True(other.StatusCode == HttpStatusCode.OK, $"{path}: {other.StatusCode}");
        }

        var limits = new Rpg.Gateway.RateLimiting.RateLimitOptions().For(Rpg.Gateway.RateLimiting.RateLimitOptions.Reads);
        Assert.Equal((30.0, 2.0), (limits.Capacity, limits.RefillPerSecond));
    }

    /// <summary>GW4: the other reads and every admin path have no bucket, however many calls.</summary>
    [Fact]
    public async Task RateLimit_ReadsAndAdminUnlimited()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), OneToken);
        using var http = factory.ClientFor($"p-{Guid.NewGuid():N}");

        for (var i = 0; i < 4; i++)
        {
            foreach (var path in new[]
                     {
                         "/api/v1/wallet", "/api/v1/cards/collection", "/api/v1/inbox/summary", "/api/v1/challenges",
                         "/api/v1/admin/steps/redrive", "/api/v1/admin/gems/grant", "/api/v1/admin/inbox/mail", "/api/v1/admin/challenges/redrive",
                     })
            {
                using var response = path.Contains("/admin/", StringComparison.Ordinal)
                    ? await http.PostAsJsonAsync(path, new { }, Ct)
                    : await http.GetAsync(path, Ct);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode}");
            }
        }

        Assert.Equal(32, upstreams.AllRequests.Count());
    }

    /// <summary>F5: Redis down → the limits fail open (every call passes) and the skipped checks are counted.</summary>
    [Fact]
    public async Task RateLimit_RedisDown_FailsOpen()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(GatewayFactory.RedisDown(), upstreams.Addresses(), OneToken);
        using var http = factory.ClientFor("alice");

        for (var i = 0; i < 3; i++)
        {
            using var response = await http.PostAsJsonAsync("/api/v1/runs", new { }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var metrics = await Scrape.UntilAsync(factory, text => text.Contains("operation=\"ratelimit\""));
        Assert.Contains("operation=\"ratelimit\"", metrics);
        Assert.DoesNotContain("rpg_rate_limited_total{", metrics);
        Assert.Equal(3, upstreams.Runs.Requests.Count);
    }

    /// <summary>F6: a flushed bucket starts full again (Redis holds no correctness).</summary>
    [Fact]
    public async Task RateLimit_FlushedBucket_StartsFull()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), OneToken);
        var player = $"p-{Guid.NewGuid():N}";
        using var http = factory.ClientFor(player);
        var db = (await ConnectionMultiplexer.ConnectAsync(redis.ConnectionString)).GetDatabase();

        using var first = await http.PostAsJsonAsync("/api/v1/runs", new { }, Ct);
        using var refused = await http.PostAsJsonAsync("/api/v1/runs", new { }, Ct);
        await db.KeyDeleteAsync($"ratelimit:{factory.PlayerIdFor(player):D}:runs");
        using var again = await http.PostAsJsonAsync("/api/v1/runs", new { }, Ct);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.OK), (first.StatusCode, refused.StatusCode, again.StatusCode));
    }

    /// <summary>GW4: one player's actions bucket is shared across services, as it was inside Runs: an economy write, an upload and an inbox write.</summary>
    [Fact]
    public async Task RateLimit_BucketsShared_AcrossServices()
    {
        await using var upstreams = await Upstreams.StartAsync();
        await using var factory = new GatewayFactory(redis.ConnectionString, upstreams.Addresses(), new Dictionary<string, string?>
        {
            ["RateLimit:Buckets:actions:Capacity"] = "2", ["RateLimit:Buckets:actions:RefillPerSecond"] = "0.001",
        });
        using var http = factory.ClientFor($"p-{Guid.NewGuid():N}");

        using var session = await http.PostAsJsonAsync("/api/v1/account/session", new { }, Ct);
        using var upload = await http.PostAsJsonAsync($"/api/v1/runs/{Guid.CreateVersion7()}/actions", new { }, Ct);
        using var ack = await http.PostAsJsonAsync("/api/v1/inbox/prompts/ack", new { }, Ct);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests), (session.StatusCode, upload.StatusCode, ack.StatusCode));
        Assert.Empty(upstreams.Inbox.Requests);
    }
}
