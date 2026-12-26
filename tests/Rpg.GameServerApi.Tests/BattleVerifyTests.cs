using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Battle;
using Rpg.GameServerApi.Outbox;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec battle-verify, the API half (sections 2.1, 2.2, 2.4, 3.2, 3.4, 5): a battle upload writes one outbox row that becomes one verify job, the
/// outbox relay publishes it, the endpoint serves the verdict (a rejection is a 200) as soon as it is
/// stored. The worker half is in Rpg.VerifierWorker.Tests.
/// </summary>
[Collection(StackCollection.Name)]
public class BattleVerifyTests(StackFixture stack)
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);   // the session is added per call (AccountTestExtensions.StartFencedRunAsync)

    private static readonly Dictionary<string, string?> QuietBackground = new()
    {
        ["Monitors:Interval"] = "01:00:00",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_VerdictColumnsExist_AndTheVerdictConstraintHolds()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: QuietBackground);
        var (client, run) = await StartedAsync(factory);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Battle(run.RunId, 2)), Ct);
        var id = $"{run.RunId}/f0/c5";

        var noVerdict = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync(factory, $"UPDATE battle_sessions SET status = 'Verified' WHERE battle_id = '{id}'"));
        var unknownStatus = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync(factory, $"UPDATE battle_sessions SET status = 'Pending' WHERE battle_id = '{id}'"));
        var submittedWithVerdict = await Assert.ThrowsAsync<PostgresException>(() =>
            ExecuteAsync(factory, $"UPDATE battle_sessions SET verdict = '{{}}' WHERE battle_id = '{id}'"));

        Assert.Equal("battle_sessions_verdict_set", noVerdict.ConstraintName);
        Assert.Equal("battle_sessions_status", unknownStatus.ConstraintName);
        Assert.Equal("battle_sessions_verdict_set", submittedWithVerdict.ConstraintName);
    }

    [Fact]
    public async Task GetBattle_SubmittedVerifiedRejected_ShowTheVerdict_AndARejectionIs200()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: QuietBackground);
        var (alice, run) = await StartedAsync(factory);
        var bob = await ClientAsync(factory, "bob");
        await alice.SendActionsAsync(run.RunId,
            RunLog.Batch(RunLog.Start(), RunLog.Battle(run.RunId, 2, cell: 1), RunLog.Battle(run.RunId, 3, cell: 2)), Ct);

        var submitted = await alice.GetBattleAsync(run.RunId, 2, Ct);
        await SetVerdictAsync(factory, $"{run.RunId}/f0/c1", Verdict(ReplayVerdict.Verified));
        await SetVerdictAsync(factory, $"{run.RunId}/f0/c2", Verdict(ReplayVerdict.Rejected, MismatchReason.FinalHashMismatch));
        var verified = await alice.GetBattleAsync(run.RunId, 2, Ct);
        var rejected = await alice.GetBattleAsync(run.RunId, 3, Ct);
        var other = await Assert.ThrowsAsync<GameServerApiException>(() => bob.GetBattleAsync(run.RunId, 3, Ct));

        Assert.Equal(BattleSessionStatus.Submitted, submitted.Status);
        Assert.Null(submitted.Verdict);
        Assert.Equal(BattleSessionStatus.Verified, verified.Status);
        Assert.Equal(ReplayVerdict.Verified, verified.Verdict!.Status);
        Assert.Null(verified.Verdict.ErrorCode);
        Assert.Equal(BattleSessionStatus.Rejected, rejected.Status);
        Assert.Equal(ReplayErrors.ReplayMismatchCode, rejected.Verdict!.ErrorCode);
        Assert.Equal(ReplayErrors.ReplayMismatchName, rejected.Verdict.Error);
        Assert.Equal(MismatchReason.FinalHashMismatch, rejected.Verdict.Mismatch!.Reason);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, other.StatusCode);  // a verdict is not another player's to read
    }

    [Fact]
    public async Task Monitor_ExportsTheBacklogOfUnverifiedBattles()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: QuietBackground);
        var (client, run) = await StartedAsync(factory);
        await client.SendActionsAsync(run.RunId,
            RunLog.Batch(RunLog.Start(), RunLog.Battle(run.RunId, 2, cell: 1), RunLog.Battle(run.RunId, 3, cell: 2)), Ct);
        await SetVerdictAsync(factory, $"{run.RunId}/f0/c2", Verdict(ReplayVerdict.Verified));

        await factory.Services.GetRequiredService<BattleVerifyMonitor>().CountOnceAsync(Ct);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_battles_unverified"));

        Assert.Equal("1", Sample(metrics, "rpg_battles_unverified"));
        Assert.Contains("rpg_battle_oldest_unverified_age_seconds", metrics);
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting for the post-response publish");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>
    /// A started run. (Before slice 4a a battle upload queued a per-battle job; it now rides in a step: RunVerifyTests.)
    /// </summary>
    private static async Task<(GameServerClient Client, RunStartResponse Run)> StartedAsync(ApiFactory factory)
    {
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        return (client, run);
    }

    private static BattleVerdict Verdict(ReplayVerdict status, MismatchReason? reason = null) =>
        new(status, status == ReplayVerdict.Rejected ? ReplayErrors.ReplayMismatchCode : null,
            status == ReplayVerdict.Rejected ? ReplayErrors.ReplayMismatchName : null,
            reason is null ? null : new ReplayMismatch(reason.Value, 3, "test"), BattleOutcome.Victory, 12,
            new string('b', 64), ApiFactory.TestRuleset, "test-engine", DateTimeOffset.UtcNow);

    /// <summary>What the worker's guarded update does.</summary>
    private static async Task SetVerdictAsync(ApiFactory factory, string battleId, BattleVerdict verdict)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "UPDATE battle_sessions SET status = $2, verdict = $3::jsonb, verified_at = now(), verifier_version = 'v' " +
            "WHERE battle_id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = battleId });
        command.Parameters.Add(new NpgsqlParameter { Value = verdict.Status.ToString() });
        command.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(verdict, RpgJson.Options) });
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task ExecuteAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>The value of the series <paramref name="name"/> carrying every one of <paramref name="labels"/>.</summary>
    private static string? Sample(string metrics, string name, params string[] labels) =>
        metrics.Split('\n')
            .Where(line => (line.StartsWith(name + "{", StringComparison.Ordinal)
                            || line.StartsWith(name + " ", StringComparison.Ordinal))
                           && labels.All(line.Contains))
            .Select(line => line[(Math.Max(line.LastIndexOf('}'), name.Length - 1) + 1)..].Trim().Split(' ')[0])
            .FirstOrDefault();
}
