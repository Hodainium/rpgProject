using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Facts;
using Rpg.Verification;
using StackExchange.Redis;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec run-completion (5k) 3.1, 3.2, 5: the run summary's <c>Final</c> (from <c>runs.final_fact</c>), never stale in the Redis
/// summary cache after a path that writes it (F5), read from Postgres when Redis is flushed (F4, scenario 4), and the final delay
/// histogram once per run on the live path only.
/// </summary>
[Collection(StackCollection.Name)]
public class RunCompletionTests(StackFixture stack)
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);

    private static readonly Dictionary<string, string?> Quiet = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
        ["Verdicts:Enabled"] = "false",
        ["Test:Admins:0"] = "operator",
    };

    private const string Empty = "{}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>R3: None while the run can still change (Active, Verifying, Lost with its tail pending), Verified once complete.</summary>
    [Fact]
    public async Task RunSummary_Final_FollowsFinalFact()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        Assert.Equal(RunFinal.None, (await client.GetRunAsync(run.RunId, Ct)).Final);

        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);
        await client.EndRunAsync(run.RunId, RunLog.End(3, RunEndStatus.Lost), Ct);
        var lost = await client.GetRunAsync(run.RunId, Ct);
        Assert.Equal((RunStatus.Lost, RunFinal.None), (lost.Status, lost.Final));   // the tail is not verified yet

        await ExecuteAsync(factory,
            $"""
             UPDATE run_steps SET status = 'Verified', verdict = '{Empty}'::jsonb WHERE run_id = '{run.RunId}' AND kind = 'genesis';
             UPDATE runs SET verified_seq = last_seq WHERE run_id = '{run.RunId}';
             """);
        await ClaimVerifiedAsync(factory, run.RunId);
        await DropSummaryAsync(run.RunId);   // the SQL above stands in for a verdict; the cache is the next tests' subject

        var verified = await client.GetRunAsync(run.RunId, Ct);
        Assert.Equal((RunStatus.Lost, RunFinal.Verified), (verified.Status, verified.Final));
    }

    /// <summary>R3: a won run is Verifying (None) after its end request; Won with its final fact is Verified.</summary>
    [Fact]
    public async Task RunSummary_Final_IsNoneWhileVerifying()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Battle(run.RunId, 3)), Ct);
        await client.EndRunAsync(run.RunId, RunLog.End(4, RunEndStatus.Won), Ct);

        var verifying = await client.GetRunAsync(run.RunId, Ct);
        var current = await client.GetCurrentRunAsync(Ct);

        Assert.Equal((RunStatus.Verifying, RunFinal.None), (verifying.Status, verifying.Final));
        Assert.Equal(RunFinal.None, current!.Final);
    }

    /// <summary>
    /// F9 and F5 (the aggregator): a run lost before any upload is final once its genesis step is verified, and the summary
    /// cached before the verdict is not served after it (the verdict's post-commit delete).
    /// </summary>
    [Fact]
    public async Task RunSummary_Final_LostBeforeAnyUpload_NotStale_AfterAggregatorFinalizes()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = '{run.RunId}'");
        await DropSummaryAsync(run.RunId);
        var waiting = await client.GetRunAsync(run.RunId, Ct);
        Assert.Equal((RunStatus.Lost, RunFinal.None), (waiting.Status, waiting.Final));
        Assert.True(await SummaryCachedAsync(run.RunId));   // cached: the verdict's delete must clear it

        var applier = factory.Services.GetRequiredService<VerdictApplier>();
        await applier.ApplyAsync(GenesisVerdict(run.RunId), Ct);

        Assert.Equal(RunFinal.Verified, (await client.GetRunAsync(run.RunId, Ct)).Final);
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{run.RunId}' AND final_fact = 'verified'"));
    }

    /// <summary>F5 (the operator reject): the summary cached before the reject reads Rejected after it.</summary>
    [Fact]
    public async Task RunSummary_Final_NotStale_AfterOperatorReject()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Battle(run.RunId, 3)), Ct);
        await ExecuteAsync(factory, $"UPDATE run_steps SET dead_lettered_at = now(), dead_letter_reason = 'attempts' WHERE run_id = '{run.RunId}'");
        Assert.Equal(RunFinal.None, (await client.GetRunAsync(run.RunId, Ct)).Final);
        Assert.True(await SummaryCachedAsync(run.RunId));

        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, "operator"));
        using (var rejected = await http.PostAsJsonAsync($"/api/v1/admin/runs/{run.RunId}/reject",
                   new Rpg.GameServerApi.Ops.RunRejectRequest("stuck"), Ct))
        {
            Assert.True(rejected.IsSuccessStatusCode);
        }

        var after = await client.GetRunAsync(run.RunId, Ct);
        Assert.Equal((RunStatus.Rejected, RunFinal.Rejected), (after.Status, after.Final));
    }

    /// <summary>F4 (scenario 4): with the cache flushed, <c>Final</c> is read from Postgres.</summary>
    [Fact]
    public async Task RunSummary_Final_FromPostgres_WhenRedisFlushed()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        Assert.Equal(RunFinal.None, (await client.GetRunAsync(run.RunId, Ct)).Final);
        await ExecuteAsync(factory,
            $"""
             UPDATE run_steps SET status = 'Verified', verdict = '{Empty}'::jsonb WHERE run_id = '{run.RunId}' AND kind = 'genesis';
             UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = '{run.RunId}';
             """);
        await ClaimVerifiedAsync(factory, run.RunId);

        await DropSummaryAsync(run.RunId);   // flushed (this run's keys: the stack's Redis is shared by the tests)

        var read = await client.GetRunAsync(run.RunId, Ct);
        Assert.Equal((RunStatus.Abandoned, RunFinal.Verified), (read.Status, read.Final));
        Assert.True(await SummaryCachedAsync(run.RunId));   // and filled again from Postgres
    }

    /// <summary>Spec 5: <c>rpg.run_final_delay</c> is recorded once per run, on the claim that set the final fact, never by a backfill.</summary>
    [Fact]
    public async Task FinalDelay_IsRecordedOncePerRun_OnTheLivePathOnly()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var live = await client.StartFencedRunAsync(Start, Ct);
        var backfilled = await (await ClientAsync(factory, "bob")).StartFencedRunAsync(Start, Ct);
        foreach (var id in new[] { live.RunId, backfilled.RunId })
        {
            await ExecuteAsync(factory,
                $"""
                 UPDATE run_steps SET status = 'Verified', verdict = '{Empty}'::jsonb WHERE run_id = '{id}' AND kind = 'genesis';
                 UPDATE runs SET status = 'Abandoned', ended_at = now() - interval '7 seconds' WHERE run_id = '{id}';
                 """);
        }

        var recorded = new List<(double Seconds, string? Final, string? Status)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == FactMetrics.MeterName && instrument.Name == "rpg.run_final_delay")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            string? final = null, status = null;
            foreach (var tag in tags)
            {
                final = tag.Key == "final" ? tag.Value as string : final;
                status = tag.Key == "status" ? tag.Value as string : status;
            }

            lock (recorded)
            {
                recorded.Add((value, final, status));
            }
        });
        listener.Start();

        await ClaimVerifiedAsync(factory, live.RunId);
        await ClaimVerifiedAsync(factory, live.RunId);   // again: no second record
        await ClaimVerifiedAsync(factory, backfilled.RunId, verifiedAt: DateTimeOffset.UtcNow.AddMinutes(-1));   // a backfill: none

        List<(double Seconds, string? Final, string? Status)> mine;
        lock (recorded)
        {
            // Other tests' runs may record on the shared static meter at the same time: only abandoned runs ended 7 s ago count here.
            mine = recorded.Where(r => r.Status == "abandoned" && r.Seconds is >= 6 and < 60).ToList();
        }

        var only = Assert.Single(mine);
        Assert.Equal(RunFacts.FinalVerified, only.Final);
    }

    private static async Task ClaimVerifiedAsync(ApiFactory factory, string runId, DateTimeOffset? verifiedAt = null)
    {
        await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);
        using var tally = FactTally.Begin();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, Guid.Parse(runId), DateTimeOffset.UtcNow, Ct, verifiedAt);
        await transaction.CommitAsync(Ct);
        tally.Commit();
    }

    private static VerifyStepResult GenesisVerdict(string runId)
    {
        var verdict = new StepVerdict(ReplayVerdict.Verified, null, null, null, "", "genesis-hash",
            JsonDocument.Parse("""{"schemaVersion":1,"genesis":true}""").RootElement, [], null, ApiFactory.TestRuleset, "test",
            DateTimeOffset.UtcNow);
        return new VerifyStepResult(Guid.Parse(runId), 0, 0, 1, StepResultKind.Verdict, verdict, null, "worker-test", DateTimeOffset.UtcNow);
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
