using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.GameServerApi.Tests.Infrastructure;
using StackExchange.Redis;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec run-completion 3.2 (decision D): the run summary cache's change counter. A fill that read Postgres before a write and
/// arrives after that write's delete is refused, so a stale summary is never cached for its TTL.
/// </summary>
[Collection(StackCollection.Name)]
public class RunSummaryCacheTests(StackFixture stack)
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);

    private static readonly Dictionary<string, string?> Quiet = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
        ["Verdicts:Enabled"] = "false",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Both delete paths (the endpoints' and the verdict path's) bump the counter, so a late fill is refused; a fill with the
    /// current counter goes through.
    /// </summary>
    [Fact]
    public async Task RunSummary_AFillThatReadBeforeAWrite_IsNeverCached()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        var cache = factory.Services.GetRequiredService<RunSummaryCache>();
        var store = factory.Services.GetRequiredService<RunStore>();
        await DropSummaryAsync(run.RunId);

        // The endpoints' delete: read (counter noted), the run changes and its key is deleted, then the late fill.
        var before = await cache.ReadSummaryAsync(runId);
        Assert.Null(before.Cached);
        var stale = (await store.GetAsync(runId, Ct))!;
        await cache.InvalidateAsync(RunSummaryCache.SummaryKey(runId));
        await cache.SetSummaryAsync(stale, before.Generation);
        Assert.False(await SummaryCachedAsync(run.RunId));

        // The verdict path's delete (its own connection) bumps the same counter.
        before = await cache.ReadSummaryAsync(runId);
        await factory.Services.GetRequiredService<VerdictCache>().InvalidateRunAsync(runId, Guid.Empty, floors: false);
        await cache.SetSummaryAsync(stale, before.Generation);
        Assert.False(await SummaryCachedAsync(run.RunId));

        // No write in between: the fill goes through, with the summary's TTL.
        before = await cache.ReadSummaryAsync(runId);
        await cache.SetSummaryAsync(stale, before.Generation);
        Assert.True(await SummaryCachedAsync(run.RunId));
        Assert.Equal(run.RunId, (await cache.ReadSummaryAsync(runId)).Cached!.Summary.RunId);
    }

    /// <summary>GET /runs/{id} fills the summary on a miss and serves it from the cache after that.</summary>
    [Fact]
    public async Task RunSummary_IsFilledOnAMiss_ThroughTheEndpoint()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await DropSummaryAsync(run.RunId);
        Assert.Equal(run.RunId, (await client.GetRunAsync(run.RunId, Ct)).RunId);
        Assert.True(await SummaryCachedAsync(run.RunId));
    }

    private async Task<bool> SummaryCachedAsync(string runId)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(stack.RedisConnectionString);
        return await redis.GetDatabase().KeyExistsAsync(RunSummaryCache.SummaryKey(Guid.Parse(runId)));
    }

    private async Task DropSummaryAsync(string runId)
    {
        await using var redis = await ConnectionMultiplexer.ConnectAsync(stack.RedisConnectionString);
        await redis.GetDatabase().KeyDeleteAsync(RunSummaryCache.SummaryKey(Guid.Parse(runId)));
    }
}
