using System.Net.Sockets;
using System.Text;
using Npgsql;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec game-analytics 6.3, the projection itself (no Kafka in the path): the aggregates of the test stream in both splits,
/// the verified derivation against the verified stream (F21), order insensitivity (F8), the G19 precedence, idempotence (F1),
/// the review flags (G16), the live tiles (G9) and the poison rule's classes (G8).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class ProjectionTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> NoConsumer = new() { ["Analytics:ConsumerEnabled"] = "false" };

    private async Task<AnalyticsFactory> FactoryAsync()
    {
        var factory = await AnalyticsFactory.CreateAsync(stack, settings: NoConsumer, kafkaTopics: false);
        await factory.MigrateAsync();
        return factory;
    }

    private static async Task ProjectAsync(AnalyticsFactory factory, IEnumerable<StreamFact> facts) =>
        await factory.Projector.ProjectBatchAsync(facts.Select((f, i) => f.Message(i)).ToList(), Ct);

    private static Task<List<string>> Rows(AnalyticsFactory factory, string sql, params object[] values) =>
        ViewSnapshot.RowsAsync(factory.Data, sql, values);

    [Fact]
    public async Task TheTestStream_GivesTheExpectedAggregates_InBothSplits()
    {
        await using var factory = await FactoryAsync();
        var scenario = Scenario.Build();
        await ProjectAsync(factory, scenario.Stream.Facts);
        Assert.True(await factory.RefreshAsync());

        // Characters: run 1 (Won) and run 2 (Lost, verified later) are verified; run 3 (Abandoned) is not.
        Assert.Equal(["cleric|1|1|1|1", "rogue|1|0|1|0", "warrior|2|1|2|1"],
            await Rows(factory, "SELECT concat_ws('|', character_id, runs, wins, ended_runs, floors_reached_sum) FROM agg_characters WHERE verified"));
        Assert.Equal(["cleric|1|0|1|0"],
            await Rows(factory, "SELECT concat_ws('|', character_id, runs, wins, ended_runs, floors_reached_sum) FROM agg_characters WHERE NOT verified"));
        Assert.Equal(["cleric,warrior|1|1|1", "rogue,warrior|1|0|0"],
            await Rows(factory, "SELECT concat_ws('|', party_key, runs, wins, floors_reached_sum) FROM agg_parties WHERE verified"));

        // Moves of live battles only: the voided battle (warrior Slash, cleric Ult interrupt) counts nowhere.
        Assert.Equal(["unit.cleric|Heal|1|0|0", "unit.warrior|Slash|4|1|0"],
            await Rows(factory, "SELECT concat_ws('|', unit_id, ability, uses, extra, interrupts) FROM agg_moves WHERE verified"));
        Assert.Empty(await Rows(factory, "SELECT 1 FROM agg_moves WHERE NOT verified OR interrupts > 0"));

        // Items: the take counts under its offer's source; the voided buy nowhere; run 3's shop offer unverified.
        Assert.Equal(["item.coin|Item|Treasure|warrior|0|1|0|0", "item.coin|Item|Treasure||1|0|0|0"],   // ordinal: 'w' < '|'
            await Rows(factory, "SELECT concat_ws('|', item_id, kind, source, character_id, offered, taken, bought, coins_spent) FROM agg_items WHERE verified"));
        Assert.Equal(["item.potion|Item|Shop||1|0|0|0"],
            await Rows(factory, "SELECT concat_ws('|', item_id, kind, source, character_id, offered, taken, bought, coins_spent) FROM agg_items WHERE NOT verified"));

        // Events: from the verified digest; a choice on a floor never verified is 'unknown'.
        Assert.Equal(["ev.altar|0|1|1"], await Rows(factory, "SELECT concat_ws('|', event_id, page, choice, chosen) FROM agg_events WHERE verified"));
        Assert.Equal(["unknown|1|0|1"], await Rows(factory, "SELECT concat_ws('|', event_id, page, choice, chosen) FROM agg_events WHERE NOT verified"));

        Assert.Equal(["run.the_descent|Lost|0|1", "run.the_descent|Won|1|1"],
            await Rows(factory, "SELECT concat_ws('|', run_structure_id, status, floor_reached, runs) FROM agg_runs WHERE verified"));
        Assert.Equal(["run.the_descent|Abandoned|0|1"],
            await Rows(factory, "SELECT concat_ws('|', run_structure_id, status, floor_reached, runs) FROM agg_runs WHERE NOT verified"));
        Assert.Equal(["enc.bat|Victory|1", "enc.slime|Defeat|1", "enc.slime|Victory|1"],
            await Rows(factory, "SELECT concat_ws('|', encounter_id, outcome, battles) FROM agg_encounters WHERE verified"));

        // Live tiles (the stream is two hours old): 3 runs started, 1 won, 3 live battles, 1 item taken.
        Assert.Equal(["3|1|3|1"], await Rows(factory,
            "SELECT concat_ws('|', sum(runs_started), sum(runs_won), sum(battles), sum(items_taken)) FROM agg_live_hourly"));

        // G22: RunVerified as received, party moves over live battles only (3 + 1 in run 1).
        Assert.Equal(new[] { $"{scenario.Lost.RunId}|Lost|1", $"{scenario.Won.RunId}|Won|4" }.Order(StringComparer.Ordinal),
            await Rows(factory, "SELECT concat_ws('|', run_id, status, party_moves) FROM verified_runs"));
    }

    /// <summary>F21: what the derivation calls verified equals exactly what the verified stream carries.</summary>
    /// <summary>G15 (2026-12-14): a choice at the rest stop (cell -1, outside every room) is event 'rest-stop' in both splits.</summary>
    [Fact]
    public async Task ARestStopChoice_CountsAsRestStop_NotUnknown()
    {
        await using var factory = await FactoryAsync();
        var stream = new FactStream();
        stream.Start(Guid.CreateVersion7(), ["warrior"])
            .Act(RunActionTypes.StartRun, 0)
            .Act(RunActionTypes.NextFloor, 0)
            .Act("choose", 0, cell: -1, page: 0, choice: 1)   // seq 3: the rest stop after floor 0
            .Verify(3)
            .Act(RunActionTypes.NextFloor, 1)
            .Act("choose", 1, cell: -1, page: 2, choice: 0);  // seq 5: after floor 1, not verified
        await ProjectAsync(factory, stream.Facts);
        Assert.True(await factory.RefreshAsync());

        Assert.Equal(["rest-stop|0|1|1"], await Rows(factory, "SELECT concat_ws('|', event_id, page, choice, chosen) FROM agg_events WHERE verified"));
        Assert.Equal(["rest-stop|2|0|1"], await Rows(factory, "SELECT concat_ws('|', event_id, page, choice, chosen) FROM agg_events WHERE NOT verified"));
    }

    [Fact]
    public async Task DerivedVerified_EqualsTheVerifiedStream()
    {
        await using var factory = await FactoryAsync();
        var scenario = Scenario.Build();
        await ProjectAsync(factory, scenario.Stream.Facts);

        var streamActions = scenario.Stream.Facts.Where(f => f.Type == FactTypes.ActionVerified)
            .Select(f => f.Envelope).Cast<FactEnvelope<ActionVerified>>()
            .Select(e => $"{e.RunId}|{e.Payload.Seq}").Order(StringComparer.Ordinal).ToList();
        var streamRuns = scenario.Stream.Facts.Where(f => f.Type == FactTypes.RunVerified)
            .Select(f => f.RunId.ToString()).Order(StringComparer.Ordinal).ToList();

        Assert.NotEmpty(streamActions);
        Assert.Equal(streamActions, await Rows(factory, "SELECT concat_ws('|', run_id, seq) FROM action_facts WHERE verified"));
        Assert.Equal(streamRuns, await Rows(factory, "SELECT run_id::text FROM run_facts WHERE verified"));
    }

    /// <summary>F8: random orders of the whole stream give the same views as the order it was written in.</summary>
    [Fact]
    public async Task Projection_IsOrderInsensitive_OverShufflesOfTheStream()
    {
        var scenario = Scenario.Build();
        await using var inOrder = await FactoryAsync();
        await ProjectAsync(inOrder, scenario.Stream.Facts);
        await inOrder.RefreshAsync();
        var expected = await ViewSnapshot.TakeAsync(inOrder.Data);

        for (var seed = 1; seed <= 5; seed++)
        {
            var shuffled = scenario.Stream.Facts.ToArray();
            new Random(seed).Shuffle(shuffled);
            await using var factory = await FactoryAsync();
            // One by one, as separate deliveries (different batches) would.
            foreach (var fact in shuffled)
            {
                await ProjectAsync(factory, [fact]);
            }

            await factory.RefreshAsync();
            ViewSnapshot.Equal(expected, await ViewSnapshot.TakeAsync(factory.Data));
        }
    }

    /// <summary>F8, exhaustive: every permutation of a short run's facts (a rollback among them) ends in the same state.</summary>
    [Fact]
    public async Task Projection_IsOrderInsensitive_OverEveryPermutationOfAShortRun()
    {
        await using var factory = await FactoryAsync();
        static List<StreamFact> ShortRun(FactStream stream)
        {
            var run = stream.Start(Guid.NewGuid(), ["warrior"]);
            run.Act(RunActionTypes.StartRun, 0).Act("take", 0, item: "item.coin", character: "warrior").Verify(1).Reject()
                .Act("take", 0, item: "item.gem", character: "warrior");
            return stream.Facts.Where(f => f.Type != FactTypes.ActionVerified).ToList();   // unused by analytics
        }

        var template = ShortRun(new FactStream());
        Assert.Equal(6, template.Count);
        string? expected = null;
        var permutations = 0;
        foreach (var order in Permutations(Enumerable.Range(0, template.Count).ToArray()))
        {
            var facts = ShortRun(new FactStream(DateTimeOffset.Parse("2026-12-01T10:00:00Z")));
            var runId = facts[0].RunId;
            foreach (var index in order)
            {
                await ProjectAsync(factory, [facts[index]]);
            }

            var state = string.Join("\n", await Rows(factory,
                "SELECT concat_ws('|', epoch, seq, type, item_id, verified) FROM action_facts WHERE run_id = $1", runId))
                + "\n" + string.Join("\n", await Rows(factory,
                    "SELECT concat_ws('|', status, epoch, verified_seq, verified) FROM run_facts WHERE run_id = $1", runId));
            expected ??= state;
            Assert.Equal(expected, state);
            permutations++;
        }

        Assert.Equal(720, permutations);
        Assert.Contains("0|1|start_run|t", expected);   // concat_ws skips the null item
        Assert.Contains("1|2|take|item.gem|f", expected);
        Assert.DoesNotContain("item.coin", expected);   // voided by the rollback, in every order
    }

    private static IEnumerable<int[]> Permutations(int[] items)
    {
        var c = new int[items.Length];
        yield return (int[])items.Clone();
        var i = 0;
        while (i < items.Length)
        {
            if (c[i] < i)
            {
                var j = i % 2 == 0 ? 0 : c[i];
                (items[j], items[i]) = (items[i], items[j]);
                yield return (int[])items.Clone();
                c[i]++;
                i = 0;
            }
            else
            {
                c[i] = 0;
                i++;
            }
        }
    }

    /// <summary>G19, F19: a Lost run whose tail is rejected later ends Rejected with the Rejected fact's columns, in both orders.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALostRunRejectedLater_EndsRejected_WithItsColumns_InEitherOrder(bool rejectedFirst)
    {
        await using var factory = await FactoryAsync();
        var stream = new FactStream();
        var run = stream.Start(Guid.NewGuid(), ["warrior"]);
        run.Act(RunActionTypes.StartRun, 0).Act("take", 1, item: "item.coin", character: "warrior").Verify(1)
            .End(RunStatus.Lost)    // last 3, verified 1
            .Reject();              // terminal: last cut back to 1
        var ended = stream.Facts.Where(f => f.Type == FactTypes.RunEnded).ToList();
        Assert.Equal(2, ended.Count);
        var rest = stream.Facts.Except(ended).ToList();
        await ProjectAsync(factory, rest);
        await ProjectAsync(factory, rejectedFirst ? [ended[1]] : [ended[0]]);
        await ProjectAsync(factory, rejectedFirst ? [ended[0]] : [ended[1]]);

        var rejected = (FactEnvelope<RunEnded>)ended[1].Envelope;
        Assert.Equal([$"Rejected|1|{rejected.Payload.FloorReached}|{rejected.Payload.EndedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ss.ffffff}|f"],
            await Rows(factory,
                "SELECT concat_ws('|', status, last_seq, floor_reached, to_char(ended_at AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.US'), verified) FROM run_facts WHERE run_id = $1",
                run.RunId));
    }

    /// <summary>F1: the same event twice, in one batch or in two, is projected once.</summary>
    [Fact]
    public async Task TheSameEvent_InOneBatchOrTwo_IsProjectedOnce()
    {
        await using var factory = await FactoryAsync();
        var stream = new FactStream();
        stream.Start(Guid.NewGuid(), ["warrior"]).Act("take", 0, item: "item.coin", character: "warrior");
        var take = stream.Facts[1];

        var results = await factory.Projector.ProjectBatchAsync([take.Message(1), take.Message(2)], Ct);
        Assert.Equal([FactResults.Processed, FactResults.Duplicate], results);
        Assert.Equal([FactResults.Duplicate], await factory.Projector.ProjectBatchAsync([take.Message(3)], Ct));
        Assert.Equal(1, await ViewSnapshot.CountAsync(factory.Data, "SELECT count(*) FROM actions"));
        Assert.Equal(1, await ViewSnapshot.CountAsync(factory.Data, "SELECT count(*) FROM processed_events"));
    }

    /// <summary>G9: the live tiles are a view, so a duplicate delivery or a rebuild never changes them.</summary>
    [Fact]
    public async Task LiveTiles_AreTheSame_AfterADuplicateDeliveryAndARebuild()
    {
        var scenario = Scenario.Build();
        await using var first = await FactoryAsync();
        await ProjectAsync(first, scenario.Stream.Facts);
        await first.RefreshAsync();
        var tiles = await Rows(first, "SELECT row_to_json(v)::text FROM agg_live_hourly v");
        Assert.NotEmpty(tiles);

        await ProjectAsync(first, scenario.Stream.Facts);   // every fact again: all duplicates
        await first.RefreshAsync();
        Assert.Equal(tiles, await Rows(first, "SELECT row_to_json(v)::text FROM agg_live_hourly v"));

        await using var rebuilt = await FactoryAsync();
        await ProjectAsync(rebuilt, scenario.Stream.Facts.AsEnumerable().Reverse());
        await rebuilt.RefreshAsync();
        Assert.Equal(tiles, await Rows(rebuilt, "SELECT row_to_json(v)::text FROM agg_live_hourly v"));
    }

    /// <summary>G16: abandons, rollbacks and fast gaps flag a player; a clean player, voided actions and old runs do not.</summary>
    [Fact]
    public async Task ReviewFlags_ListOnlyFlaggedPlayers_InTheStatedOrder()
    {
        await using var factory = await FactoryAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        Guid abandoner = Guid.NewGuid(), rejected = Guid.NewGuid(), fast = Guid.NewGuid(), clean = Guid.NewGuid();
        for (var i = 0; i < 3; i++)
        {
            stream.Start(abandoner, ["warrior"]).Act(RunActionTypes.StartRun, 0).End(RunStatus.Abandoned);
        }

        stream.Start(rejected, ["warrior"]).Act(RunActionTypes.StartRun, 0).Verify(1)
            .Act("take", 0, item: "item.coin", character: "warrior", gap: TimeSpan.FromMilliseconds(20))   // voided below: not fast
            .Reject();
        var quick = stream.Start(fast, ["warrior"]).Act(RunActionTypes.StartRun, 0);
        for (var i = 0; i < 4; i++)
        {
            quick.Act("enter_room", 0, cell: i, gap: TimeSpan.FromMilliseconds(50));
        }

        stream.Start(clean, ["warrior"]).Act(RunActionTypes.StartRun, 0).Act("enter_room", 0, cell: 1);
        var old = new FactStream(DateTimeOffset.UtcNow.AddDays(-9));
        old.Start(clean, ["warrior"]).Act(RunActionTypes.StartRun, 0).End(RunStatus.Abandoned);   // older than 7 days

        await ProjectAsync(factory, stream.Facts.Concat(old.Facts));
        Assert.Equal([$"{fast}|1|0|0|4", $"{rejected}|1|0|1|0", $"{abandoner}|3|3|0|0"], await OrderedFlags(factory));
    }

    private static async Task<List<string>> OrderedFlags(AnalyticsFactory factory)
    {
        await using var command = factory.Data.CreateCommand(
            "SELECT concat_ws('|', player_id, runs, abandoned, rollbacks, fast_gap_actions) FROM review_flags(150)");
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;   // the function's own order
    }

    /// <summary>F13: an unknown type is ignored, never parked; ActionVerified and RunRejected (spec economy-split E19) are acknowledged unused (G8).</summary>
    [Fact]
    public async Task UnknownTypes_AreIgnored_AndActionVerified_IsUnused()
    {
        await using var factory = await FactoryAsync();
        var stream = new FactStream();
        var run = stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0).Verify(1);
        stream.Add(run, FactTypes.RunRejected, Rpg.Verification.FactIds.RunRejected(run.RunId),
            new RunRejected(RunRejectedReasons.Operator, 1, run.StartedAt, DateTimeOffset.UtcNow));
        var verified = stream.Facts.Single(f => f.Type == FactTypes.ActionVerified).Message();
        var rejected = stream.Facts.Single(f => f.Type == FactTypes.RunRejected).Message(1);
        var unknown = verified with
        {
            Headers = [.. verified.Headers.Where(h => h.Key != FactTopics.TypeHeader),
                new(FactTopics.TypeHeader, "SomethingNew"u8.ToArray())],
        };

        Assert.Equal([FactResults.Unused, FactResults.Ignored, FactResults.Unused],
            await factory.Projector.ProjectBatchAsync([verified, unknown, rejected], Ct));
        Assert.Equal(0, await ViewSnapshot.CountAsync(factory.Data, "SELECT count(*) FROM processed_events"));
    }

    /// <summary>G15: the digest is read leniently: a missing digest or a room whose cell is not a number is skipped, not parked.</summary>
    [Fact]
    public async Task AnOddDigest_IsSkippedWhereUnreadable_NotParked()
    {
        await using var factory = await FactoryAsync();
        var stream = new FactStream();
        var run = stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0);
        run.FloorVerified(0, System.Text.Json.JsonDocument.Parse("null").RootElement);   // no digest
        run.FloorVerified(1, System.Text.Json.JsonDocument.Parse(
            """{"chapter":"chapter.crypt","rooms":[{"cell":"12","kind":"fight"},{"cell":3,"kind":"treasure"}]}""").RootElement);

        await factory.Projector.ProjectBatchAsync(stream.Facts.Select((f, i) => f.Message(i)).ToList(), Ct);
        Assert.Equal(["0|", "1|chapter.crypt"], await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', floor, coalesce(chapter, '')) FROM floors"));
        Assert.Equal(["1|3|treasure"], await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', floor, cell, kind) FROM floor_rooms"));
    }

    /// <summary>G8, poison at once: unreadable JSON, a missing header, a version this consumer does not read.</summary>
    [Fact]
    public async Task UnreadableFacts_ArePoisonAtOnce()
    {
        await using var factory = await FactoryAsync();
        var stream = new FactStream();
        stream.Start(Guid.NewGuid(), ["warrior"]);
        var good = stream.Facts[0].Message();
        FactMessage[] poison =
        [
            good with { Value = "{not json"u8.ToArray() },
            good with { Headers = [.. good.Headers.Where(h => h.Key != FactTopics.MessageIdHeader)] },
            good with { Value = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(good.Value).Replace("\"schemaVersion\":1", "\"schemaVersion\":2")) },
        ];

        foreach (var message in poison)
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => factory.Projector.ProjectBatchAsync([message], Ct));
            Assert.Equal(FailureClass.PoisonNow, FactFailure.Classify(failure, Ct));
        }
    }

    [Fact]
    public void TheClassification_FollowsG8()
    {
        Assert.Equal(FailureClass.PoisonNow, FactFailure.Classify(new System.Text.Json.JsonException("x"), Ct));
        Assert.Equal(FailureClass.PoisonNow, FactFailure.Classify(new NotSupportedException("v2"), Ct));
        Assert.Equal(FailureClass.PoisonAfterAttempts, FactFailure.Classify(new PostgresException("x", "ERROR", "ERROR", "23505"), Ct));
        Assert.Equal(FailureClass.PoisonAfterAttempts, FactFailure.Classify(new PostgresException("x", "ERROR", "ERROR", "22003"), Ct));
        Assert.Equal(FailureClass.PoisonAfterAttempts, FactFailure.Classify(new InvalidOperationException("anything else"), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new PostgresException("x", "FATAL", "FATAL", "08006"), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new PostgresException("x", "ERROR", "ERROR", "40001"), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new PostgresException("x", "ERROR", "ERROR", "40P01"), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new PostgresException("x", "FATAL", "FATAL", "53300"), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new PostgresException("x", "FATAL", "FATAL", "57P01"), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new PostgresException("x", "FATAL", "FATAL", "28P01"), Ct));   // password
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new PostgresException("x", "FATAL", "FATAL", "3D000"), Ct));   // no database
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new NpgsqlException("down", new SocketException()), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new TimeoutException(), Ct));
        Assert.Equal(FailureClass.Down, FactFailure.Classify(new OperationCanceledException(), Ct));
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        Assert.NotEqual(FailureClass.Down, FactFailure.Classify(new OperationCanceledException(), stopping.Token));
    }
}
