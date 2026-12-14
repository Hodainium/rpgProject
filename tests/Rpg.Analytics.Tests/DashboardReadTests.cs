using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec live-dashboard 6.2 (slice 7): <c>GET /api/v1/analytics/now</c> and <c>/feed</c>, read from the projection tables (facts as
/// received), the players' display names from <c>PlayerSessionStarted</c> (L17) on the feed, the boards and the flags, and the
/// failure modes F1, F3, F4, F5, F7, F8, F10, F11, F16, F17. The projectors are driven directly (no Kafka).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class DashboardReadTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> NoConsumers = new()
    {
        ["Analytics:ConsumerEnabled"] = "false",
        ["Analytics:EconomyConsumerEnabled"] = "false",
        ["Analytics:ChallengesConsumerEnabled"] = "false",
    };

    private async Task<AnalyticsFactory> NewAsync(IReadOnlyDictionary<string, string?>? settings = null, string? database = null)
    {
        var all = new Dictionary<string, string?>(NoConsumers);
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            all[key] = value;
        }

        var factory = await AnalyticsFactory.CreateAsync(stack, settings: all, database: database, kafkaTopics: false);
        await factory.MigrateAsync();
        return factory;
    }

    /// <summary>Projects each fact through the projector of its topic, in order.</summary>
    private static async Task<List<string>> ProjectAsync(AnalyticsFactory factory, IEnumerable<StreamFact> facts)
    {
        var results = new List<string>();
        foreach (var fact in facts)
        {
            TableFactProjector? table = fact.Topic == EconomyFactTopics.EconomyFacts ? factory.EconomyProjector
                : fact.Topic == ChallengeFactTopics.ChallengeFacts ? factory.ChallengeProjector : null;
            results.AddRange(table is not null
                ? await table.ProjectBatchAsync([fact.Message()], Ct)
                : await factory.Projector.ProjectBatchAsync([fact.Message()], Ct));
        }

        return results;
    }

    private static async Task<NowResponse> NowAsync(AnalyticsFactory factory)
    {
        using var http = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        return (await http.GetFromJsonAsync<NowResponse>("/api/v1/analytics/now", RpgJson.Options, Ct))!;
    }

    private static async Task<FeedResponse> FeedAsync(AnalyticsFactory factory, string query = "")
    {
        using var http = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        return (await http.GetFromJsonAsync<FeedResponse>("/api/v1/analytics/feed" + query, RpgJson.Options, Ct))!;
    }

    private static NowResponse Counts(NowResponse now) => now with { AsOf = default };

    // ---- /now ---------------------------------------------------------------------------------------------------------------

    /// <summary>L7: a player with actions and a player with only a start are active; one whose facts are older is not.</summary>
    [Fact]
    public async Task Now_counts_active_players_from_actions_and_starts()
    {
        await using var factory = await NewAsync();
        var recent = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-2));
        recent.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")]));
        recent.Start(Guid.NewGuid(), ["cleric"]);   // only a start
        var old = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-30));
        old.Start(Guid.NewGuid(), ["rogue"]).Act(RunActionTypes.StartRun, 0);
        await ProjectAsync(factory, [.. old.Facts, .. recent.Facts]);

        var now = await NowAsync(factory);
        Assert.Equal((2L, 2L, 1L, 0L, 0L), (now.ActivePlayers, now.RunsInProgress, now.BattlesLast5Min, now.RollbacksLastHour,
            now.TerminalRollbacksLastHour));
    }

    /// <summary>F3: an Active run with nothing received for 15 minutes is not in progress; one with a recent action is.</summary>
    [Fact]
    public async Task Now_dormant_active_run_not_in_progress()
    {
        await using var factory = await NewAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-60));
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0, gap: TimeSpan.FromMinutes(40));   // last: -20 min
        var other = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-60));
        other.Start(Guid.NewGuid(), ["cleric"]).Act(RunActionTypes.StartRun, 0, gap: TimeSpan.FromMinutes(58));     // last: -2 min
        await ProjectAsync(factory, [.. stream.Facts, .. other.Facts]);

        var now = await NowAsync(factory);
        Assert.Equal(1, now.RunsInProgress);
        Assert.Equal(1, now.ActivePlayers);
    }

    /// <summary>F4: battles count what was uploaded, a rolled-back one too; rollbacks and the terminal ones have their own tiles.</summary>
    [Fact]
    public async Task Now_counts_rollbacks_and_terminal()
    {
        await using var factory = await NewAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-3));
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")]))
            .Reject();                                            // not terminal: the run goes on
        stream.Start(Guid.NewGuid(), ["cleric"]).Act(RunActionTypes.StartRun, 0).End(RunStatus.Lost).Reject();   // terminal
        await ProjectAsync(factory, stream.Facts);

        var now = await NowAsync(factory);
        Assert.Equal((1L, 2L, 1L), (now.BattlesLast5Min, now.RollbacksLastHour, now.TerminalRollbacksLastHour));
        Assert.Equal(1, now.RunsInProgress);   // the rejected run is no longer Active
    }

    /// <summary>F8: a redelivered fact changes no count (the stored rows are idempotent by event id).</summary>
    [Fact]
    public async Task Now_duplicate_fact_counts_once()
    {
        await using var factory = await NewAsync(new Dictionary<string, string?> { ["Analytics:NowSnapshotTtl"] = "00:00:00" });
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-2));
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")])).Reject();
        await ProjectAsync(factory, stream.Facts);
        var once = Counts(await NowAsync(factory));

        Assert.All(await ProjectAsync(factory, stream.Facts), result => Assert.Equal(FactResults.Duplicate, result));
        Assert.Equal(once, Counts(await NowAsync(factory)));
        Assert.Equal((1L, 1L, 1L, 1L), (once.ActivePlayers, once.RunsInProgress, once.BattlesLast5Min, once.RollbacksLastHour));
    }

    /// <summary>F1: the newest action's receipt time, so the page can say how fresh the data is; null before any action.</summary>
    [Fact]
    public async Task Now_reports_latest_fact_at()
    {
        await using var factory = await NewAsync(new Dictionary<string, string?> { ["Analytics:NowSnapshotTtl"] = "00:00:00" });
        Assert.Null((await NowAsync(factory)).LatestFactAt);

        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        var stream = new FactStream(start.AddTicks(-(start.UtcTicks % TimeSpan.TicksPerSecond)));   // whole seconds: Postgres keeps µs
        var run = stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0).Act(RunActionTypes.NextFloor, 0);
        var last = stream.Tick(TimeSpan.Zero);   // the last action's receipt
        run.End(RunStatus.Abandoned);            // a later fact that is not an action
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal(last, (await NowAsync(factory)).LatestFactAt);
    }

    /// <summary>F10: concurrent callers share one snapshot, and so does every caller within its TTL.</summary>
    [Fact]
    public async Task Now_concurrent_callers_share_one_snapshot()
    {
        await using var factory = await NewAsync(new Dictionary<string, string?> { ["Analytics:NowSnapshotTtl"] = "00:01:00" });
        var snapshots = factory.Services.GetRequiredService<NowSnapshots>();
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => NowAsync(factory)));
        Assert.Single(answers.Select(a => a.AsOf).Distinct());
        Assert.Equal(1, snapshots.Builds);

        await NowAsync(factory);
        Assert.Equal(1, snapshots.Builds);   // still within the TTL
    }

    /// <summary>F11, L14: two Analytics hosts on one database give the same counts.</summary>
    [Fact]
    public async Task Now_two_hosts_agree()
    {
        var database = await stack.NewDatabaseAsync();
        await using var one = await NewAsync(database: database);
        await using var two = await NewAsync(database: database);
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-2));
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")]));
        await ProjectAsync(one, stream.Facts);

        Assert.Equal(Counts(await NowAsync(one)), Counts(await NowAsync(two)));
        Assert.Equal((await FeedAsync(one)).Items.Select(i => i.Id), (await FeedAsync(two)).Items.Select(i => i.Id));
    }

    /// <summary>F7: no token 401; a player without analytics-reader or ops-admin 403 1302; ops-admin reads.</summary>
    [Theory]
    [InlineData("now")]
    [InlineData("feed")]
    public async Task Now_and_feed_without_role_are_403_1302(string route)
    {
        await using var factory = await NewAsync();
        using (var anonymous = factory.CreateClient())
        using (var response = await anonymous.GetAsync("/api/v1/analytics/" + route, Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using (var player = factory.ClientWith())
        using (var response = await player.GetAsync("/api/v1/analytics/" + route, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("1302", await response.Content.ReadAsStringAsync(Ct));
        }

        using var ops = factory.ClientWith(PlayerAuth.OpsAdminRole);
        using var allowed = await ops.GetAsync("/api/v1/analytics/" + route, Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    /// <summary>
    /// L5: a token the dashboard's own client issued (azp rpg-dashboard) is a person's here (Analytics lists the client); the
    /// verifier's stays refused 1304.
    /// </summary>
    [Fact]
    public async Task A_dashboard_client_token_reads()
    {
        await using var factory = await NewAsync();
        using var dashboard = factory.CreateClient();
        dashboard.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            TestTokens.Issue("staff", [PlayerAuth.AnalyticsReaderRole], client: "rpg-dashboard").AccessToken);
        foreach (var route in new[] { "now", "feed", "characters", "leaderboards/streak" })
        {
            using var response = await dashboard.GetAsync("/api/v1/analytics/" + route, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {response.StatusCode}");
        }

        using var verifier = factory.CreateClient();
        verifier.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            TestTokens.Issue("rpg-verifier", [PlayerAuth.AnalyticsReaderRole], client: "rpg-verifier").AccessToken);
        using var refused = await verifier.GetAsync("/api/v1/analytics/now", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("1304", await refused.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>F5 (acceptance scenario 4): /now and /feed read only Postgres, so they answer with Redis unreachable.</summary>
    [Fact]
    public async Task Now_and_feed_need_no_redis()
    {
        await using var factory = await NewAsync(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Redis"] = StackFixture.Unreachable.Redis,
        });
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-2));
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0);
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal(1, (await NowAsync(factory)).ActivePlayers);
        Assert.Single((await FeedAsync(factory)).Items);
    }

    /// <summary>3.3: every /now and /feed query reads through an index (with sequential scans priced out, none is left).</summary>
    [Fact]
    public async Task Now_and_feed_use_indexes()
    {
        await using var factory = await NewAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-2));
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")])).Reject();
        await ProjectAsync(factory, stream.Facts);

        await using var connection = await factory.Data.OpenConnectionAsync(Ct);
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await off.ExecuteNonQueryAsync(Ct);
        }

        var since = DateTime.UtcNow.AddMinutes(-5);
        var now = await PlanAsync(connection, NowSnapshots.Sql, since, since, since);
        Assert.DoesNotContain("Seq Scan", now);
        foreach (var kind in Enum.GetValues<FeedKind>())
        {
            var plan = await PlanAsync(connection, LiveFeed.Sql(new HashSet<FeedKind> { kind }), 50, Rpg.Contracts.Cards.CardRarities.Order);
            Assert.True(!plan.Contains("Seq Scan", StringComparison.Ordinal), $"{kind}: {plan}");
        }
    }

    private static async Task<string> PlanAsync(NpgsqlConnection connection, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand("EXPLAIN " + sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            lines.Add(reader.GetString(0));
        }

        return string.Join('\n', lines);
    }

    // ---- /feed --------------------------------------------------------------------------------------------------------------

    /// <summary>L9: one fact of each kind at known times comes back newest first, across kinds, with each kind's details.</summary>
    [Fact]
    public async Task Feed_returns_newest_first_across_kinds()
    {
        await using var factory = await NewAsync();
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        var player = Guid.NewGuid();
        var runs = new FactStream(start);
        var first = runs.Start(player, ["warrior", "cleric"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior", "unit.cleric"], [FactStream.Move("P1", "Slash")]))
            .Verify(2).End(RunStatus.Lost);
        var second = runs.Start(player, ["rogue"]).Act(RunActionTypes.StartRun, 0).Reject();
        var economy = new EconomyStream(start.AddMinutes(1));
        var opening = Guid.NewGuid();
        economy.Open(player, "descent-pack", [EconomyStream.Card("a"), EconomyStream.Card("b", "epic")], opening);
        var completed = economy.Completed(player, "slime_slayer", 2, 150, "2026-12-13");
        await ProjectAsync(factory, [.. runs.Facts, .. economy.Facts]);

        var items = (await FeedAsync(factory)).Items;
        Assert.Equal([FeedKind.ChallengeTier, FeedKind.PackOpened, FeedKind.Rollback, FeedKind.RunStarted, FeedKind.RunEnded,
            FeedKind.Battle, FeedKind.RunStarted], items.Select(i => i.Kind));
        Assert.Equal(items.Select(i => i.At).OrderDescending(), items.Select(i => i.At));
        Assert.All(items, i => Assert.Equal(player, i.PlayerId));

        Assert.Equal(("slime_slayer", 2, true, LiveFeed.ItemId(FeedKind.ChallengeTier, completed.EventId)),
            (items[0].ChallengeId, items[0].Tier!.Value, items[0].Daily!.Value, items[0].Id));
        Assert.Equal(("descent-pack", "epic", LiveFeed.ItemId(FeedKind.PackOpened, opening)), (items[1].PackId, items[1].Rarity, items[1].Id));
        Assert.Equal(("StateHashMismatch", false, LiveFeed.ItemId(FeedKind.Rollback, second.RunId, 1)),
            (items[2].Reason, items[2].Terminal!.Value, items[2].Id));
        Assert.Equal(["rogue"], items[3].CharacterIds!);
        Assert.Equal(("Lost", 0, LiveFeed.ItemId(FeedKind.RunEnded, first.RunId)), (items[4].Status, items[4].Floor!.Value, items[4].Id));
        Assert.Equal(("enc.slime", "Victory", 0, true, LiveFeed.ItemId(FeedKind.Battle, first.RunId, 0, 2)),
            (items[5].EncounterId, items[5].Outcome, items[5].Floor!.Value, items[5].Verified!.Value, items[5].Id));
        Assert.Equal(("run.the_descent", "warrior,cleric", LiveFeed.ItemId(FeedKind.RunStarted, first.RunId)),
            (items[6].RunStructureId, string.Join(',', items[6].CharacterIds!), items[6].Id));
        Assert.Null(items[6].Status);   // other kinds' fields stay null
    }

    [Fact]
    public async Task Feed_kinds_filter()
    {
        await using var factory = await NewAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-5));
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")])).Reject();
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal([FeedKind.Rollback, FeedKind.Battle],
            (await FeedAsync(factory, "?kinds=Battle,Rollback")).Items.Select(i => i.Kind));
        Assert.Equal([FeedKind.Rollback, FeedKind.Battle, FeedKind.RunStarted], (await FeedAsync(factory, "?kinds=")).Items.Select(i => i.Kind));

        using var http = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        foreach (var bad in new[] { "battle", "Battle,Nope", "1", ",", "Battle;Rollback" })
        {
            using var response = await http.GetAsync("/api/v1/analytics/feed?kinds=" + Uri.EscapeDataString(bad), Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"kinds={bad}: {response.StatusCode}");
        }
    }

    /// <summary>Review: every combination of kinds answers (the UNION's column types never depend on which branches come first).</summary>
    [Fact]
    public async Task Feed_every_kinds_combination_answers()
    {
        await using var factory = await NewAsync();
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var runs = new FactStream(start);
        runs.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")])).End(RunStatus.Lost).Reject();
        var economy = new EconomyStream(start);
        var player = Guid.NewGuid();
        economy.Open(player, "descent-pack", [EconomyStream.Card("a", "rare")]);
        economy.Completed(player, "slime_slayer", 1, 100);
        await ProjectAsync(factory, [.. runs.Facts, .. economy.Facts]);

        var kinds = Enum.GetValues<FeedKind>();
        for (var mask = 1; mask < 1 << kinds.Length; mask++)
        {
            var chosen = kinds.Where((_, i) => (mask & (1 << i)) != 0).ToList();
            var items = (await FeedAsync(factory, "?kinds=" + string.Join(',', chosen))).Items;
            Assert.Equal(chosen.Order(), items.Select(i => i.Kind).Distinct().Order());
        }
    }

    [Fact]
    public async Task Feed_limit_bounds()
    {
        await using var factory = await NewAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-5));
        for (var i = 0; i < 3; i++)
        {
            stream.Start(Guid.NewGuid(), ["warrior"]);
        }

        await ProjectAsync(factory, stream.Facts);
        Assert.Single((await FeedAsync(factory, "?limit=1")).Items);
        Assert.Equal(3, (await FeedAsync(factory, "?limit=200")).Items.Count);

        using var http = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        foreach (var bad in new[] { "0", "201", "-1", "x" })
        {
            using var response = await http.GetAsync("/api/v1/analytics/feed?limit=" + bad, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"limit={bad}: {response.StatusCode}");
        }
    }

    /// <summary>F8: a repeated poll returns the same ids; a late fact with an older time takes its own place, not the top.</summary>
    [Fact]
    public async Task Feed_ids_are_stable_across_polls()
    {
        await using var factory = await NewAsync();
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var stream = new FactStream(start);
        stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 2, "enc.slime", ["unit.warrior"], [FactStream.Move("P1", "Slash")]));
        await ProjectAsync(factory, stream.Facts);
        var before = (await FeedAsync(factory)).Items.Select(i => i.Id).ToList();
        Assert.Equal(before, (await FeedAsync(factory)).Items.Select(i => i.Id));

        var late = new FactStream(start.AddMinutes(-1));   // arrives now, happened before everything above
        var lateRun = late.Start(Guid.NewGuid(), ["cleric"]);
        await ProjectAsync(factory, late.Facts);
        var after = (await FeedAsync(factory)).Items.Select(i => i.Id).ToList();
        Assert.Equal([.. before, LiveFeed.ItemId(FeedKind.RunStarted, lateRun.RunId)], after);
    }

    /// <summary>G19: a run ended Lost and then Rejected is one RunEnded item, with the ranked status, under the same id.</summary>
    [Fact]
    public async Task Feed_rejected_run_shows_Rejected()
    {
        await using var factory = await NewAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-5));
        var run = stream.Start(Guid.NewGuid(), ["warrior"]).Act(RunActionTypes.StartRun, 0).End(RunStatus.Lost);
        await ProjectAsync(factory, stream.Facts);
        var lost = Assert.Single((await FeedAsync(factory, "?kinds=RunEnded")).Items);
        Assert.Equal("Lost", lost.Status);

        var before = stream.Facts.Count;
        run.Reject();
        await ProjectAsync(factory, stream.Facts.Skip(before));
        var items = (await FeedAsync(factory, "?kinds=RunEnded,Rollback")).Items;
        var rejected = Assert.Single(items, i => i.Kind == FeedKind.RunEnded);
        Assert.Equal(("Rejected", lost.Id), (rejected.Status, rejected.Id));
        Assert.True(Assert.Single(items, i => i.Kind == FeedKind.Rollback).Terminal);
    }

    /// <summary>L9: an opening shows its best card by rarity (any case); a rarity nobody knows ranks below every known one.</summary>
    [Fact]
    public async Task Feed_pack_rarity_is_the_best_of_the_opening()
    {
        await using var factory = await NewAsync();
        var economy = new EconomyStream(DateTimeOffset.UtcNow.AddMinutes(-5));
        var player = Guid.NewGuid();
        economy.Open(player, "descent-pack", [EconomyStream.Card("a", "common"), EconomyStream.Card("b", "epic"), EconomyStream.Card("c", "rare")]);
        economy.Open(player, "descent-pack", [EconomyStream.Card("d", "Legendary"), EconomyStream.Card("e", "Mythic"), EconomyStream.Card("f", "shiny")]);
        economy.Open(player, "descent-pack", [EconomyStream.Card("g", "shiny"), EconomyStream.Card("h", "common")]);
        await ProjectAsync(factory, economy.Facts);

        Assert.Equal(["common", "Mythic", "epic"], (await FeedAsync(factory)).Items.Select(i => i.Rarity));
    }

    /// <summary>F16: a player with no session since L17 has no name; one with a session has it, on every item.</summary>
    [Fact]
    public async Task Feed_player_without_session_has_null_name()
    {
        await using var factory = await NewAsync();
        var named = Guid.NewGuid();
        var nameless = Guid.NewGuid();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddMinutes(-5));
        stream.Start(named, ["warrior"]);
        stream.Start(nameless, ["cleric"]);
        var economy = new EconomyStream(DateTimeOffset.UtcNow.AddMinutes(-6));
        economy.Session(named, name: "vlad");
        economy.Session(nameless);   // a fact from before the change: no name
        await ProjectAsync(factory, [.. stream.Facts, .. economy.Facts]);

        var items = (await FeedAsync(factory)).Items;
        Assert.Equal("vlad", Assert.Single(items, i => i.PlayerId == named).DisplayName);
        Assert.Null(Assert.Single(items, i => i.PlayerId == nameless).DisplayName);
    }

    // ---- names (L17) --------------------------------------------------------------------------------------------------------

    /// <summary>F17: the newest name by occurrence wins, whatever order the facts arrive in.</summary>
    [Fact]
    public async Task Players_keeps_newest_name()
    {
        await using var factory = await NewAsync();
        var player = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var economy = new EconomyStream();
        economy.Session(player, 2, at.AddMinutes(2), "bravo");
        economy.Session(player, 1, at.AddMinutes(1), "alpha");     // older, arrives later
        await ProjectAsync(factory, economy.Facts);
        Assert.Equal(["bravo"], await ViewSnapshot.RowsAsync(factory.Data, "SELECT display_name FROM players"));

        var newer = new EconomyStream();
        newer.Session(player, 3, at.AddMinutes(3), "charlie");
        newer.Session(player, 4, at.AddMinutes(4));                // no name: keeps charlie
        await ProjectAsync(factory, newer.Facts);
        Assert.Equal(["charlie"], await ViewSnapshot.RowsAsync(factory.Data, "SELECT display_name FROM players"));
    }

    /// <summary>F17: a redelivered session fact is a duplicate, and a fact no newer than the stored name changes nothing.</summary>
    [Fact]
    public async Task Players_redelivery_is_a_no_op()
    {
        await using var factory = await NewAsync();
        var player = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var economy = new EconomyStream();
        var fact = economy.Session(player, 1, at, "alpha");
        Assert.Equal([FactResults.Processed], await ProjectAsync(factory, [fact]));
        Assert.Equal([FactResults.Duplicate], await ProjectAsync(factory, [fact]));

        var same = new EconomyStream();
        same.Session(player, 2, at, "zed");   // another fact, the same time: not newer
        await ProjectAsync(factory, same.Facts);
        Assert.Equal([$"alpha|{at.UtcDateTime:yyyy-MM-dd HH:mm:ss}"], await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', display_name, to_char(name_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS')) FROM players"));
    }

    /// <summary>L10: the boards and the flags carry each player's name.</summary>
    [Fact]
    public async Task Leaderboard_and_flags_carry_display_name()
    {
        await using var factory = await NewAsync();
        var player = Guid.NewGuid();
        var runs = Scenario.Build(player, DateTimeOffset.UtcNow.AddHours(-2));   // a verified win and an abandoned run
        var economy = new EconomyStream(DateTimeOffset.UtcNow.AddHours(-3));
        economy.Session(player, name: "vlad");
        await ProjectAsync(factory, [.. runs.Stream.Facts, .. economy.Facts]);

        using var ops = factory.ClientWith(PlayerAuth.OpsAdminRole);
        var board = (await ops.GetFromJsonAsync<LeaderboardResponse>("/api/v1/analytics/leaderboards/fewest-moves", RpgJson.Options, Ct))!;
        Assert.Equal((player, "vlad"), (Assert.Single(board.Entries).PlayerId, board.Entries[0].DisplayName));
        var flags = (await ops.GetFromJsonAsync<AnalyticsPage<ReviewFlagRow>>("/api/v1/analytics/flags", RpgJson.Options, Ct))!;
        Assert.Equal((player, "vlad"), (Assert.Single(flags.Rows).PlayerId, flags.Rows[0].DisplayName));
    }
}
