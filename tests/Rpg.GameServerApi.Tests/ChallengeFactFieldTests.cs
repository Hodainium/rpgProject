using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec challenges 3.1, 6 (slice 4j): the additive fields Runs' facts carry, written in the aggregator's transaction:
/// <c>ActionVerified.Milestones</c> (from the verified steps' stored verdicts, only a seq inside the step's own range) and
/// <c>RunStartedAt</c>; <c>RunVerified.Chapters</c> (the live <c>next_floor</c> actions' chapters, in order, once each),
/// <c>EndedAt</c> and <c>RunStructureId</c>.
/// </summary>
[Collection(StackCollection.Name)]
public class ChallengeFactFieldTests(StackFixture stack)
{
    private static readonly RunStartRequest Start = new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);

    private static readonly Dictionary<string, string?> Quiet = new()
    {
        ["Outbox:Enabled"] = "false", ["Monitors:Interval"] = "01:00:00", ["Verdicts:Enabled"] = "false",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RunActionRequest NextFloor(int seq, string chapter)
    {
        var request = RunLog.NextFloor(seq);
        return request with { Action = request.Action with { Chapter = chapter } };
    }

    private static async Task<IReadOnlyList<FactEnvelope<T>>> OutboxAsync<T>(ApiFactory factory, string type)
    {
        var facts = new List<FactEnvelope<T>>();
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            "SELECT payload::text FROM outbox WHERE type = $1 ORDER BY seq");
        command.Parameters.Add(new NpgsqlParameter { Value = type });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            var json = reader.GetString(0);
            // An actions row is an array of envelopes (G22); a run fact is one.
            facts.AddRange(json.TrimStart().StartsWith('[')
                ? JsonSerializer.Deserialize<List<FactEnvelope<T>>>(json, RpgJson.Options)!
                : [JsonSerializer.Deserialize<FactEnvelope<T>>(json, RpgJson.Options)!]);
        }

        return facts;
    }

    [Fact]
    public async Task TheVerifiedFacts_CarryMilestonesChaptersAndTimes()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), NextFloor(3, "chapter.crypt")), Ct);

        // Every step verified with the same reported milestones: each counts only the seqs inside its own range, and an id twice once.
        await ExecuteAsync(factory, $$"""
            UPDATE run_steps SET status = 'Verified', verdict = '{"milestones":[{"milestoneId":"milestone.b","seq":2},
              {"milestoneId":"milestone.a","seq":2},{"milestoneId":"milestone.a","seq":2},{"milestoneId":"milestone.c","seq":99},
              {"milestoneId":"","seq":2},{"milestoneId":7,"seq":2},{"seq":2},{"milestoneId":"milestone.d","seq":"2"},"junk"]}'::jsonb
            WHERE run_id = '{{run.RunId}}'
            """);
        var data = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var player = Guid.Parse((await ScalarTextAsync(factory, $"SELECT player_id::text FROM runs WHERE run_id = '{run.RunId}'"))!);
        await using (var connection = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await RunFacts.ActionsVerifiedAsync(connection, transaction, player, runId, 1, 3, DateTimeOffset.UtcNow, Ct);
            await transaction.CommitAsync(Ct);
        }

        DateTimeOffset started;
        await using (var command = data.CreateCommand($"SELECT started_at FROM runs WHERE run_id = '{run.RunId}'"))
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            await reader.ReadAsync(Ct);
            started = reader.GetFieldValue<DateTimeOffset>(0);
        }

        var actions = await OutboxAsync<ActionVerified>(factory, FactTypes.ActionVerified);
        Assert.Equal([1, 2, 3], actions.Select(a => a.Payload.Seq));
        Assert.All(actions, a => Assert.Equal(started, a.Payload.RunStartedAt));
        Assert.Equal(["milestone.a", "milestone.b"], actions.Single(a => a.Payload.Seq == 2).Payload.Milestones);
        Assert.All(actions.Where(a => a.Payload.Seq != 2), a => Assert.Null(a.Payload.Milestones));

        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Won', ended_at = now(), verified_seq = last_seq WHERE run_id = '{run.RunId}'");
        await using (var connection = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            Assert.True(await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, runId, DateTimeOffset.UtcNow, Ct));
            await transaction.CommitAsync(Ct);
        }

        var verified = Assert.Single(await OutboxAsync<RunVerified>(factory, FactTypes.RunVerified)).Payload;
        Assert.Equal(["chapter.crypt"], verified.Chapters);
        Assert.Equal("descent", verified.RunStructureId);
        Assert.NotNull(verified.EndedAt);
        Assert.Equal(started, verified.StartedAt);
    }

    /// <summary>
    /// A milestone counts once per run (user 2026-12-09): a later step that reports it again (its stateless replay sees it still
    /// holding) adds nothing; only its first seq over the run's live verified steps carries it, whichever row writes it.
    /// </summary>
    [Fact]
    public async Task AMilestoneReportedByLaterSteps_CountsOnce()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "carol");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        // Steps are cut at the snapshot-bearing actions (run-verify 2.1): genesis 0-1, the battle's 1-3, the stairs' 3-5.
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Battle(run.RunId, 3)), Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(4), RunLog.NextFloor(5)), Ct);
        Assert.Equal(3L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}'"));

        // Every step reports milestone.a at each of its seqs (only its own range counts), and milestone.b first at seq 5.
        await ExecuteAsync(factory, $$"""
            UPDATE run_steps SET status = 'Verified', verdict = '{"milestones":[{"milestoneId":"milestone.a","seq":2},
              {"milestoneId":"milestone.a","seq":3},{"milestoneId":"milestone.a","seq":4},{"milestoneId":"milestone.a","seq":5},
              {"milestoneId":"milestone.b","seq":5}]}'::jsonb
            WHERE run_id = '{{run.RunId}}'
            """);
        var data = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var player = Guid.Parse((await ScalarTextAsync(factory, $"SELECT player_id::text FROM runs WHERE run_id = '{run.RunId}'"))!);
        foreach (var (from, to) in new[] { (1, 3), (4, 5) })
        {
            await using var connection = await data.OpenConnectionAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await RunFacts.ActionsVerifiedAsync(connection, transaction, player, runId, from, to, DateTimeOffset.UtcNow, Ct);
            await transaction.CommitAsync(Ct);
        }

        var actions = await OutboxAsync<ActionVerified>(factory, FactTypes.ActionVerified);
        Assert.Equal([1, 2, 3, 4, 5], actions.Select(a => a.Payload.Seq));
        Assert.Equal(["milestone.a"], actions.Single(a => a.Payload.Seq == 2).Payload.Milestones);
        Assert.Equal(["milestone.b"], actions.Single(a => a.Payload.Seq == 5).Payload.Milestones);
        Assert.All(actions.Where(a => a.Payload.Seq is not (2 or 5)), a => Assert.Null(a.Payload.Milestones));
    }

    /// <summary>
    /// Spec 6: a verified battle's <c>ActionVerified.Facts</c> carry the kills its stored replay verdict reported (what Challenges
    /// counts), as the replay wrote them; an action that is not a battle has no facts.
    /// </summary>
    [Fact]
    public async Task AVerifiedBattle_CarriesItsReplayKills()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "dave");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Battle(run.RunId, 2)), Ct);
        await ExecuteAsync(factory, $$$"""
            UPDATE battle_sessions SET status = 'Verified', verdict = '{"outcome":"Victory","facts":{"encounterId":"fixture.encounter.duel",
              "bossIds":[],"partyCharacterIds":["fixture.character.duelist"],
              "kills":[{"enemyId":"fixture.enemy.grunt","count":2},{"enemyId":"fixture.enemy.mage","count":1}]}}'::jsonb
            WHERE run_id = '{{{run.RunId}}}' AND run_seq = 2
            """);
        var player = Guid.Parse((await ScalarTextAsync(factory, $"SELECT player_id::text FROM runs WHERE run_id = '{run.RunId}'"))!);
        await using (var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await RunFacts.ActionsVerifiedAsync(connection, transaction, player, Guid.Parse(run.RunId), 1, 2, DateTimeOffset.UtcNow, Ct);
            await transaction.CommitAsync(Ct);
        }

        var actions = await OutboxAsync<ActionVerified>(factory, FactTypes.ActionVerified);
        var battle = actions.Single(a => a.Payload.Seq == 2).Payload;
        Assert.Equal([new KillCount("fixture.enemy.grunt", 2), new KillCount("fixture.enemy.mage", 1)], battle.Facts!.Kills!);
        Assert.Equal("fixture.encounter.duel", battle.Facts.EncounterId);
        Assert.Null(actions.Single(a => a.Payload.Seq == 1).Payload.Facts);
    }

    /// <summary>
    /// Spec daily-challenges 2.1, D6: <c>ActionVerified.Stats</c> carries each seq's stat deltas from its live verified step's
    /// stored verdict, only seqs inside that step's own range (so a stat is never counted by two steps), sorted by stat as String;
    /// a step voided by a rollback contributes nothing; entries that do not read are skipped; an action with no stats has none.
    /// </summary>
    [Fact]
    public async Task TheVerifiedFacts_CarryEachSeqsStats_FromItsLiveStepOnly()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "erin");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        // Steps are cut at the snapshot-bearing actions (run-verify 2.1): genesis 0-1, the battle's 1-3, the stairs' 3-5.
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.Battle(run.RunId, 3)), Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Room(4), RunLog.NextFloor(5)), Ct);
        Assert.Equal(3L, await ScalarAsync(factory, $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}'"));

        // Every step reports the same list; each counts only its own seqs. Junk entries are skipped.
        await ExecuteAsync(factory, $$"""
            UPDATE run_steps SET status = 'Verified', verdict = '{"stats":[{"seq":1,"stat":"Stat.Keys.Found","count":1},
              {"seq":2,"stat":"Stat.Keys.Found","count":2},{"seq":3,"stat":"Stat.Battles.Won","count":1},
              {"seq":4,"stat":"Stat.Keys.Used","count":1},{"seq":4,"stat":"Stat.Chests.Opened","count":1},
              {"seq":5,"stat":"Stat.Floors.Descended","count":1},
              {"seq":4,"stat":"Stat.Bad","count":0},{"seq":4,"stat":"Stat.Bad","count":-1},{"seq":4,"stat":"","count":1},
              {"seq":4,"stat":7,"count":1},{"seq":"4","stat":"Stat.Bad","count":1},{"seq":4,"stat":"Stat.Bad","count":"1"},
              {"seq":4,"stat":"Stat.Bad","count":1.5},"junk"]}'::jsonb
            WHERE run_id = '{{run.RunId}}'
            """);
        // A rollback voided the battle's step (1-3): its stats never reach a fact.
        await ExecuteAsync(factory, $"UPDATE run_steps SET status = 'Voided' WHERE run_id = '{run.RunId}' AND from_seq = 1");
        var data = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var player = Guid.Parse((await ScalarTextAsync(factory, $"SELECT player_id::text FROM runs WHERE run_id = '{run.RunId}'"))!);
        await using (var connection = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await RunFacts.ActionsVerifiedAsync(connection, transaction, player, runId, 1, 5, DateTimeOffset.UtcNow, Ct);
            await transaction.CommitAsync(Ct);
        }

        var actions = (await OutboxAsync<ActionVerified>(factory, FactTypes.ActionVerified)).ToDictionary(a => a.Payload.Seq, a => a.Payload);
        Assert.Equal([new StatCount("Stat.Keys.Found", 1)], actions[1].Stats!);
        Assert.Null(actions[2].Stats);   // the voided step's
        Assert.Null(actions[3].Stats);
        Assert.Equal([new StatCount("Stat.Chests.Opened", 1), new StatCount("Stat.Keys.Used", 1)], actions[4].Stats!);
        Assert.Equal([new StatCount("Stat.Floors.Descended", 1)], actions[5].Stats!);
    }

    /// <summary>A run that picked no chapter says so (an empty list, not a missing field: Challenges reads "no route").</summary>
    [Fact]
    public async Task ARunWithoutChapters_HasAnEmptyList()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var client = await ClientAsync(factory, "bob");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $"UPDATE run_steps SET status = 'Verified', verdict = '{{}}'::jsonb WHERE run_id = '{run.RunId}' AND kind = 'genesis'");
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Abandoned', ended_at = now() WHERE run_id = '{run.RunId}'");
        await using (var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            Assert.True(await RunFacts.RunVerifiedIfCompleteAsync(connection, transaction, Guid.Parse(run.RunId), DateTimeOffset.UtcNow, Ct));
            await transaction.CommitAsync(Ct);
        }

        var verified = Assert.Single(await OutboxAsync<RunVerified>(factory, FactTypes.RunVerified)).Payload;
        Assert.Equal((0, "descent", RunStatus.Abandoned), (verified.Chapters!.Count, verified.RunStructureId, verified.Status));
    }

    private static async Task<string?> ScalarTextAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        return (string?)await command.ExecuteScalarAsync(Ct);
    }
}
