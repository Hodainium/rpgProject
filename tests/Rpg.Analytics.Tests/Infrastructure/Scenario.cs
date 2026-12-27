using System.Text.Json;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;

namespace Rpg.Analytics.Tests.Infrastructure;

/// <summary>
/// The test stream of spec 6.3 until the dev-stack capture exists: one player's three runs. Run 1 is won after a rollback
/// that voids a battle and a buy; run 2 is lost, then fully verified; run 3 is abandoned unverified, with a choice on a floor
/// that is never verified. Expected aggregates are written out in <c>ProjectionTests</c>.
/// </summary>
public static class Scenario
{
    public static readonly Guid Player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");

    public static JsonElement Digest(int floor, string chapter, params (int Cell, string Kind, string? Encounter, string? Event)[] rooms) =>
        JsonSerializer.SerializeToElement(new
        {
            floor,
            chapter,
            floorHash = new string('a', 64),
            rooms = rooms.Select(r => new Dictionary<string, object?>
            {
                ["cell"] = r.Cell, ["role"] = "room", ["room"] = "room.x", ["kind"] = r.Kind,
                ["encounter"] = r.Encounter, ["event"] = r.Event,
            }.Where(kv => kv.Value is not null).ToDictionary()),
        });

    public sealed record Runs(FactStream Stream, RunModel Won, RunModel Lost, RunModel Abandoned);

    public static Runs Build(Guid? player = null, DateTimeOffset? start = null)
    {
        var who = player ?? Player;
        var stream = new FactStream(start);
        string[] warriorCleric = ["unit.warrior", "unit.cleric"];

        var won = stream.Start(who, ["warrior", "cleric"]);
        won.Act(RunActionTypes.StartRun, 0)
            .Act("enter_room", 0, cell: 5, offers: [new ItemOffer(0, "item.coin", 0, OfferSource.Treasure)])
            .Act("take", 0, item: "item.coin", character: "warrior", cell: 5)
            .Act(FactStream.Battle(0, 6, "enc.slime", warriorCleric,
                [FactStream.Move("P1", "Slash"), FactStream.Move("P2", "Heal"), FactStream.Move("P1", "Slash", extra: true)]))
            .Act("choose", 0, cell: 7, page: 0, choice: 1)
            .Verify(5)
            .FloorVerified(0, Digest(0, "chapter.crypt", (5, "treasure", null, null), (6, "fight", "enc.slime", null),
                (7, "event", null, "ev.altar")))
            .Act(RunActionTypes.NextFloor, 0)
            .Act(FactStream.Battle(1, 3, "enc.bat", warriorCleric,
                [FactStream.Move("P1", "Slash"), FactStream.Move("P2", "Ult", interrupt: true)]))
            .Act("buy", 1, item: "item.potion", character: "cleric", price: 5)
            .Reject()                                       // epoch 1: seqs 6-8 voided
            .Act(RunActionTypes.NextFloor, 0)
            .Act(FactStream.Battle(1, 3, "enc.bat", warriorCleric, [FactStream.Move("P1", "Slash")]))
            .Verify(7)
            .End(RunStatus.Won);                            // the end action (seq 8), Verifying
        won.Verify(8);                                      // RunEnded Won, RunVerified

        var lost = stream.Start(who, ["warrior", "rogue"]);
        lost.Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior", "unit.rogue"], [FactStream.Move("P1", "Slash")],
                BattleOutcome.Defeat))
            .End(RunStatus.Lost)                            // seq 3, verified 0
            .Verify(3);                                     // now verified: RunVerified

        var abandoned = stream.Start(who, ["cleric"]);
        abandoned.Act(RunActionTypes.StartRun, 0)
            .Act("enter_room", 0, cell: 9, offers: [new ItemOffer(1, "item.potion", 5, OfferSource.Shop)])
            .Act("choose", 0, cell: 9, page: 1, choice: 0)
            .End(RunStatus.Abandoned);

        return new Runs(stream, won, lost, abandoned);
    }
}

/// <summary>A canonical dump of the views, to compare two databases (rebuild, redelivery, any order).</summary>
public static class ViewSnapshot
{
    public static readonly string[] Derived = ["action_facts", "run_facts", "verified_runs", "floor_rooms"];

    /// <summary>The one view whose rows depend on the clock: the live tiles of the last 48 hours (<c>now()</c> in its SQL).</summary>
    public const string LiveView = "agg_live_hourly";

    /// <summary>
    /// Every materialized view of the run facts, the leaderboards included (refresh first) and the derived views, each as sorted JSON rows; the economy views
    /// with <paramref name="economy"/> (spec analytics-economy: the run streams have no economy facts). With
    /// <paramref name="liveNow"/> the live view is its own SQL (<c>pg_get_viewdef</c>) evaluated with that time for <c>now()</c>: a
    /// stored stream keeps the same live tiles whatever day the test runs (the refreshed view would lose them 48 hours after the
    /// capture).
    /// </summary>
    public static async Task<Dictionary<string, List<string>>> TakeAsync(NpgsqlDataSource data, bool materialized = true,
        DateTimeOffset? liveNow = null, bool economy = false)
    {
        var snapshot = new Dictionary<string, List<string>>();
        var views = materialized ? (economy ? ViewRefresher.Views : [.. ViewRefresher.RunViews, ViewRefresher.LeaderboardView]) : [];
        foreach (var view in views.Concat(Derived))
        {
            snapshot[view] = view == LiveView && liveNow is { } at
                ? await RowsAsync(data, $"SELECT row_to_json(v)::text FROM ({await LiveSqlAsync(data)}) v", at.ToUniversalTime())
                : await RowsAsync(data, $"SELECT row_to_json(v)::text FROM {view} v");
        }

        return snapshot;
    }

    /// <summary>The live view's definition with its one <c>now()</c> as the parameter <c>$1</c>.</summary>
    private static async Task<string> LiveSqlAsync(NpgsqlDataSource data)
    {
        var definition = (await RowsAsync(data, $"SELECT pg_get_viewdef('{LiveView}'::regclass, true)")).Single().Trim().TrimEnd(';');
        var parts = definition.Split("now()");
        Assert.True(parts.Length == 2, $"{LiveView} should read the clock once (now()); its definition changed: {definition}");
        return string.Join("$1::timestamptz", parts);
    }

    public static async Task<List<string>> RowsAsync(NpgsqlDataSource data, string sql, params object[] values)
    {
        await using var command = data.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add(reader.IsDBNull(0) ? "null" : reader.GetValue(0).ToString()!);
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    public static async Task<long> CountAsync(NpgsqlDataSource data, string sql, params object[] values)
    {
        await using var command = data.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    public static void Equal(Dictionary<string, List<string>> expected, Dictionary<string, List<string>> actual)
    {
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (view, rows) in expected)
        {
            Assert.True(rows.SequenceEqual(actual[view]), $"{view} differs:\nexpected {string.Join("\n", rows)}\nactual {string.Join("\n", actual[view])}");
        }
    }
}
