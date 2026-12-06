using System.Net;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Client;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;
using StackExchange.Redis;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec game-analytics G17, 3.7, F4, 6.3 "Leaderboards" and "Streaks": only verified runs enter; the boards are written on
/// consume and rebuilt from Postgres on every refresh and on a miss; streaks follow the island rules in any order of facts.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class LeaderboardTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A factory with the consumer off and no topics of its own (the projector is driven directly): the shared broker caps
    /// partitions by memory, and these tests create many factories.
    /// </summary>
    private async Task<AnalyticsFactory> FactoryAsync(string? redis = null)
    {
        var settings = new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" };
        var factory = new AnalyticsFactory(await stack.NewDatabaseAsync(), stack.KafkaBootstrap, $"a{Guid.NewGuid():N}.", settings,
            redis ?? stack.RedisConnectionString);
        await factory.MigrateAsync();
        return factory;
    }

    private static Task ProjectAsync(AnalyticsFactory factory, IEnumerable<StreamFact> facts) =>
        factory.Projector.ProjectBatchAsync(facts.Select((f, i) => f.Message(i)).ToList(), Ct);

    /// <summary>Each fact in a transaction of its own, as a consumer that receives them one at a time.</summary>
    private static async Task ProjectOneByOneAsync(AnalyticsFactory factory, IEnumerable<StreamFact> facts)
    {
        var offset = 0;
        foreach (var fact in facts)
        {
            await factory.Projector.ProjectBatchAsync([fact.Message(offset++)], Ct);
        }
    }

    private static AnalyticsClient Player(AnalyticsFactory factory) =>
        new(factory.CreateClient(), TestTokens.Issue("player-" + Guid.NewGuid().ToString("N")).AccessToken);

    private async Task<IDatabase> RedisAsync()
    {
        var multiplexer = await ConnectionMultiplexer.ConnectAsync(stack.RedisConnectionString);
        return multiplexer.GetDatabase();
    }

    private static string Entries(LeaderboardResponse board) =>
        string.Join(" ", board.Entries.Select(e => $"{e.Rank}:{e.RunId.ToString()[..4]}={e.Value}"));

    // ---- the four boards -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task OnlyVerifiedRunsEnter_AndEachBoardHoldsWhatTheReplayVerified()
    {
        await using var factory = await FactoryAsync();
        var runs = Scenario.Build(player: Guid.NewGuid());
        await ProjectAsync(factory, runs.Stream.Facts);
        var client = Player(factory);

        // fewest-moves: the won run's live battles only (3 + 1 moves; the voided battle's 2 are not counted).
        var moves = await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, ct: Ct);
        var won = Assert.Single(moves.Entries);
        Assert.Equal((runs.Won.RunId, runs.Won.Player, 4L, 1), (won.RunId, won.PlayerId, won.Value, won.Rank));
        Assert.Equal(runs.Won.PartyMoves, won.Value);

        // A run counts under each character of its party; the lost run never enters fewest-moves.
        Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, "cleric", ct: Ct)).Entries);
        Assert.Empty((await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, "rogue", ct: Ct)).Entries);

        // deepest-floor: verified ended runs (the won and the lost run); the abandoned run is not verified.
        var deepest = await client.GetLeaderboardAsync(LeaderboardBoards.DeepestFloor, ct: Ct);
        Assert.Equal([runs.Won.RunId, runs.Lost.RunId], deepest.Entries.Select(e => e.RunId));
        Assert.Equal([1L, 0L], deepest.Entries.Select(e => e.Value));
        Assert.Equal([runs.Lost.RunId], (await client.GetLeaderboardAsync(LeaderboardBoards.DeepestFloor, "rogue", ct: Ct))
            .Entries.Select(e => e.RunId));

        // clears: one per player, its latest verified win.
        var clears = Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.Clears, ct: Ct)).Entries);
        Assert.Equal((runs.Won.Player, runs.Won.RunId, 1L), (clears.PlayerId, clears.RunId, clears.Value));

        // streak: W, L, A in start order: best 1, ending with the won run.
        var streak = Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.Streak, ct: Ct)).Entries);
        Assert.Equal((runs.Won.RunId, 1L), (streak.RunId, streak.Value));

        // A redelivered win counts once (the duplicate is dropped by its id, nothing is touched).
        await factory.Projector.ProjectBatchAsync(
            [runs.Stream.Facts.Single(f => f.RunId == runs.Won.RunId && f.Type == "RunVerified").Message(999)], Ct);
        Assert.Equal(1, Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.Clears, ct: Ct)).Entries).Value);
    }

    /// <summary>
    /// A board that exists is written on consume, before any refresh. A board that does not (never built, flushed, evicted)
    /// is not created by a write, which would hold the batch's entries only: the next read rebuilds it whole (review fix).
    /// </summary>
    [Fact]
    public async Task TheBoardsAreWrittenOnConsume_ABoardThatIsMissingIsRebuiltOnRead()
    {
        await using var factory = await FactoryAsync();
        var runs = Scenario.Build(player: Guid.NewGuid());
        bool LastVerify(StreamFact f) => f.RunId == runs.Won.RunId && f.Type == "RunVerified";
        await ProjectAsync(factory, runs.Stream.Facts.Where(f => !LastVerify(f)));
        Assert.True(await factory.RefreshAsync());
        var redis = await RedisAsync();
        var key = factory.RedisKeyPrefix + "lb:";
        Assert.Equal(1, await redis.SortedSetLengthAsync(key + "deepest-floor:all"));
        Assert.False(await redis.KeyExistsAsync(key + "fewest-moves:all"));   // no verified win yet: empty

        await ProjectAsync(factory, runs.Stream.Facts.Where(LastVerify));

        Assert.Equal(2, await redis.SortedSetLengthAsync(key + "deepest-floor:all"));   // written on consume
        Assert.False(await redis.KeyExistsAsync(key + "fewest-moves:all"));   // not created by the write
        Assert.False(await redis.KeyExistsAsync(key + "fewest-moves:all:empty"));   // nor still marked empty
        var client = Player(factory);
        Assert.Equal(4, Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, ct: Ct)).Entries).Value);
        Assert.Equal(4, Leaderboards.Value(LeaderboardBoards.FewestMoves, (await redis.SortedSetScoreAsync(key + "fewest-moves:all",
            $"{runs.Won.Player:D}:{runs.Won.RunId:D}"))!.Value));   // rebuilt by that read
    }

    [Fact]
    public async Task ARunVerifiedBeforeItsActions_StillGivesTheRightEntries()
    {
        await using var factory = await FactoryAsync();
        var runs = Scenario.Build(player: Guid.NewGuid());
        await ProjectAsync(factory, runs.Stream.Facts.Where(f => f.RunId == runs.Won.RunId && f.Type == "RunVerified"));
        var client = Player(factory);

        Assert.Equal(4, Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, ct: Ct)).Entries).Value);
        Assert.Equal(1, Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.DeepestFloor, ct: Ct)).Entries).Value);
    }

    /// <summary>
    /// Every board, the LT ones (fewest-moves) and the GT ones (deepest-floor, clears, streak): a tie goes to the entry achieved
    /// earlier, from Redis and from Postgres alike.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ties_GoToTheEarlierVerifiedRun(bool redisUp)
    {
        await using var factory = await FactoryAsync(redisUp ? null : StackFixture.Unreachable.Redis);
        // Player ids chosen so that the member order alone would put the later run first.
        var early = Guid.Parse("ffffffff-0000-4000-8000-000000000001");
        var late = Guid.Parse("00000000-0000-4000-8000-000000000002");
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        var first = Won(stream, early, "warrior");
        stream.Tick(TimeSpan.FromMinutes(5));
        var second = Won(stream, late, "warrior");
        await ProjectAsync(factory, stream.Facts);
        var client = Player(factory);

        foreach (var board in LeaderboardBoards.All)
        {
            var entries = (await client.GetLeaderboardAsync(board, ct: Ct)).Entries;
            Assert.Equal([early, late], entries.Select(e => e.PlayerId));
            Assert.Equal([1, 2], entries.Select(e => e.Rank));
            Assert.True(entries[0].AchievedAt < entries[1].AchievedAt, board);
        }

        Assert.Equal([first.RunId, second.RunId],
            (await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, limit: 2, ct: Ct)).Entries.Select(e => e.RunId));
        Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, limit: 1, ct: Ct)).Entries);
    }

    /// <summary>
    /// Entries of the same value achieved in the same second share a Redis score: Redis orders them by member and Postgres by
    /// the same keys, so the lower player id ranks first on both paths, whatever the microseconds say.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATieInTheSameSecond_GoesToTheLowerPlayerId_WhetherRedisIsUpOrDown(bool redisUp)
    {
        await using var factory = await FactoryAsync(redisUp ? null : StackFixture.Unreachable.Redis);
        var low = Guid.Parse("00000000-0000-4000-8000-00000000000a");
        var high = Guid.Parse("ffffffff-0000-4000-8000-00000000000b");
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        Won(stream, high, "warrior");
        Won(stream, low, "warrior");
        await ProjectAsync(factory, stream.Facts);
        // Same second; the higher player id 0.8 s earlier inside it.
        var second = new DateTimeOffset(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds() * TimeSpan.TicksPerSecond
                                        + DateTimeOffset.UnixEpoch.Ticks, TimeSpan.Zero);
        await using (var command = factory.Data.CreateCommand(
                         "UPDATE verified_runs SET verified_at = CASE WHEN player_id = $1 THEN $2 ELSE $3 END"))
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = high });
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = second.AddMilliseconds(100) });
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = second.AddMilliseconds(900) });
            await command.ExecuteNonQueryAsync(Ct);
        }

        Assert.True(await factory.RefreshAsync());   // rebuilds the boards from Postgres
        var client = Player(factory);
        foreach (var board in LeaderboardBoards.All)
        {
            Assert.Equal([low, high], (await client.GetLeaderboardAsync(board, ct: Ct)).Entries.Select(e => e.PlayerId));
        }
    }

    [Fact]
    public async Task FewerMoves_RankFirst_MoreClears_RankFirst()
    {
        await using var factory = await FactoryAsync();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        Won(stream, a, "warrior", moves: 5);
        Won(stream, b, "warrior", moves: 2);
        Won(stream, a, "warrior", moves: 7);
        await ProjectAsync(factory, stream.Facts);
        var client = Player(factory);

        Assert.Equal([2L, 5L, 7L], (await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, ct: Ct)).Entries.Select(e => e.Value));
        var clears = (await client.GetLeaderboardAsync(LeaderboardBoards.Clears, ct: Ct)).Entries;
        Assert.Equal([(a, 2L), (b, 1L)], clears.Select(e => (e.PlayerId, e.Value)));
    }

    // ---- F4: rebuilt from Postgres ---------------------------------------------------------------------------------------

    [Fact]
    public async Task RedisFlushed_TheBoardsRebuildIdentical_AndAWrongEntryIsCorrectedByTheNextRefresh()
    {
        await using var factory = await FactoryAsync();
        var runs = Scenario.Build(player: Guid.NewGuid());
        await ProjectAsync(factory, runs.Stream.Facts);
        Assert.True(await factory.RefreshAsync());
        var client = Player(factory);
        var scopes = new[] { "all", "warrior", "cleric", "rogue" };

        async Task<string> AllBoardsAsync()
        {
            var parts = new List<string>();
            foreach (var board in LeaderboardBoards.All)
            {
                foreach (var scope in scopes)
                {
                    var response = await client.GetLeaderboardAsync(board, scope, ct: Ct);
                    parts.Add($"{board}/{scope}: " + string.Join(" ", response.Entries));
                }
            }

            return string.Join("\n", parts);
        }

        var before = await AllBoardsAsync();
        var redis = await RedisAsync();
        var server = redis.Multiplexer.GetServers().Single();
        var keys = server.Keys(pattern: factory.RedisKeyPrefix + "lb:*").ToArray();
        Assert.NotEmpty(keys);
        await redis.KeyDeleteAsync(keys);

        Assert.Equal(before, await AllBoardsAsync());   // each read misses, rebuilds from Postgres and serves

        // A wrong entry (a stranger on top) and a missing one: both corrected by the next refresh.
        var key = factory.RedisKeyPrefix + "lb:deepest-floor:all";
        await redis.SortedSetAddAsync(key, $"{Guid.NewGuid():D}:{Guid.NewGuid():D}", 99);
        await redis.SortedSetRemoveAsync(key, $"{runs.Lost.Player:D}:{runs.Lost.RunId:D}");
        Assert.True(await factory.RefreshAsync());
        Assert.Equal(before, await AllBoardsAsync());
    }

    [Fact]
    public async Task RedisDown_TheBoardsAreServedFromPostgres_AndProjectionGoesOn()
    {
        await using var factory = await FactoryAsync(redis: StackFixture.Unreachable.Redis);
        var runs = Scenario.Build(player: Guid.NewGuid());
        await ProjectAsync(factory, runs.Stream.Facts);   // the board writes are skipped and counted, never a failure
        Assert.True(await factory.RefreshAsync());

        var client = Player(factory);
        Assert.Equal(4, Assert.Single((await client.GetLeaderboardAsync(LeaderboardBoards.FewestMoves, ct: Ct)).Entries).Value);
        Assert.Equal(2, (await client.GetLeaderboardAsync(LeaderboardBoards.DeepestFloor, ct: Ct)).Entries.Count);
    }

    // ---- streaks (G17) ---------------------------------------------------------------------------------------------------

    /// <summary>One run of a streak sequence: W won, L lost, A abandoned, R rejected (lost, then its tail rejected).</summary>
    private static RunModel Play(FactStream stream, Guid player, char outcome, params string[] party)
    {
        party = party.Length == 0 ? ["warrior"] : party;
        return outcome switch
        {
            'W' => Won(stream, player, party),
            'L' => stream.Start(player, party).Act(RunActionTypes.StartRun, 0).End(RunStatus.Lost),
            'A' => stream.Start(player, party).Act(RunActionTypes.StartRun, 0).End(RunStatus.Abandoned),
            'R' => stream.Start(player, party).Act(RunActionTypes.StartRun, 0).End(RunStatus.Lost).Reject(),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
        };
    }

    private static RunModel Won(FactStream stream, Guid player, string character, int moves = 1) =>
        Won(stream, player, [character], moves);

    private static RunModel Won(FactStream stream, Guid player, string[] party, int moves = 1)
    {
        var run = stream.Start(player, party).Act(RunActionTypes.StartRun, 0)
            .Act(FactStream.Battle(0, 3, "enc.slime", party.Select(c => "unit." + c).ToList(),
                Enumerable.Range(0, moves).Select(_ => FactStream.Move("P1", "Slash")).ToList()))
            .End(RunStatus.Won);
        return run.Verify(run.LastSeq);
    }

    private async Task<long?> StreakAsync(AnalyticsFactory factory, Guid player, string scope = "all") =>
        (await Player(factory).GetLeaderboardAsync(LeaderboardBoards.Streak, scope, ct: Ct)).Entries
        .SingleOrDefault(e => e.PlayerId == player)?.Value;

    [Theory]
    [InlineData("WWLWWW", 3)]
    [InlineData("WWAWW", 2)]    // abandoning breaks
    [InlineData("WWRW", 2)]     // a rejected run breaks
    [InlineData("LLL", null)]   // no win: no entry
    public async Task AStreak_IsTheBestRunOfVerifiedWins(string runs, int? best)
    {
        await using var factory = await FactoryAsync();
        var player = Guid.NewGuid();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        foreach (var outcome in runs)
        {
            Play(stream, player, outcome);
        }

        await ProjectAsync(factory, stream.Facts);
        Assert.Equal(best, await StreakAsync(factory, player));
    }

    /// <summary>
    /// A streak's wins are the runs with a RunVerified Won, as the other boards read: a RunEnded Won whose RunVerified has not
    /// arrived yet breaks the streak until it does. The aggregates' verified split does not wait for it (PR 2's rule: a Won
    /// run is verified; Runs ends a run Won only once the replay checked all of it).
    /// </summary>
    [Fact]
    public async Task AWonRunWithoutRunVerified_IsNoStreakWinYet_ButIsInTheVerifiedSplit()
    {
        await using var factory = await FactoryAsync();
        var player = Guid.NewGuid();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        Play(stream, player, 'W');
        var pending = stream.Start(player, ["warrior"]).Act(RunActionTypes.StartRun, 0);
        stream.Add(pending, Rpg.Contracts.Facts.FactTypes.RunEnded, Rpg.Verification.FactIds.Ended(pending.RunId, "Won"),
            new Rpg.Contracts.Facts.RunEnded(RunStatus.Won, 0, 1, 1, 0, stream.Tick()));
        Play(stream, player, 'W');
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal(1, await StreakAsync(factory, player));
        // Every Won run is in the verified split at once, without waiting for its RunVerified.
        await using var command = factory.Data.CreateCommand(
            "SELECT count(*) FILTER (WHERE verified), count(*) FILTER (WHERE NOT verified) FROM run_facts WHERE status = 'Won'");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal((3L, 0L), (reader.GetInt64(0), reader.GetInt64(1)));
    }

    [Theory]
    [InlineData(true, 4)]    // the pending run resolves to Won: the stretches join
    [InlineData(false, 2)]   // it resolves to Lost: they stay apart
    public async Task APendingRun_SplitsTheStreakUntilItResolves(bool resolvesToWin, int after)
    {
        await using var factory = await FactoryAsync();
        var player = Guid.NewGuid();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        Play(stream, player, 'W');
        Play(stream, player, 'W');
        var pending = stream.Start(player, ["warrior"]).Act(RunActionTypes.StartRun, 0);
        if (resolvesToWin)
        {
            pending.End(RunStatus.Won);   // a claimed win, still verifying: Active in analytics
        }

        Play(stream, player, 'W');   // W W [pending] W (spec 6.3)
        await ProjectOneByOneAsync(factory, stream.Facts);
        Assert.Equal(2, await StreakAsync(factory, player));

        var resolved = stream.Facts.Count;
        if (resolvesToWin)
        {
            pending.Verify(pending.LastSeq);
        }
        else
        {
            pending.End(RunStatus.Lost);
        }

        await ProjectOneByOneAsync(factory, stream.Facts.Skip(resolved));
        Assert.Equal(after, await StreakAsync(factory, player));   // on consume: the board follows without a refresh
    }

    [Fact]
    public async Task ACharacterScope_SkipsRunsWithoutTheCharacter()
    {
        await using var factory = await FactoryAsync();
        var player = Guid.NewGuid();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        Play(stream, player, 'W', "warrior");
        Play(stream, player, 'W', "warrior", "cleric");
        Play(stream, player, 'L', "rogue");   // without the warrior: skipped in its scope, a break in all
        Play(stream, player, 'W', "warrior");
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal(3, await StreakAsync(factory, player, "warrior"));
        Assert.Equal(2, await StreakAsync(factory, player));
        Assert.Equal(1, await StreakAsync(factory, player, "cleric"));
        Assert.Null(await StreakAsync(factory, player, "rogue"));
    }

    [Fact]
    public async Task ALateLoss_SplitsJoinedStretchesAgain_AndTheBoardFollows()
    {
        await using var factory = await FactoryAsync();
        var player = Guid.NewGuid();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        Play(stream, player, 'W');
        Play(stream, player, 'W');
        var lostFrom = stream.Facts.Count;
        var lost = Play(stream, player, 'L');
        var lostTo = stream.Facts.Count;
        Play(stream, player, 'W');
        Play(stream, player, 'W');

        var late = stream.Facts.Skip(lostFrom).Take(lostTo - lostFrom).ToList();
        await ProjectOneByOneAsync(factory, stream.Facts.Except(late));
        Assert.Equal(4, await StreakAsync(factory, player));   // the loss has not arrived: one stretch of four

        await ProjectOneByOneAsync(factory, late);
        Assert.Equal(2, await StreakAsync(factory, player));   // it really was W W L W W
        Assert.Equal(RunStatus.Lost, lost.Status);
    }

    [Fact]
    public async Task InAnyOrder_TheStreakEqualsTheInOrderResult()
    {
        var player = Guid.NewGuid();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-3));
        foreach (var outcome in "WWLWWWAWW")
        {
            Play(stream, player, outcome, outcome == 'L' ? "rogue" : "warrior");   // the loss is outside the warrior's scope
        }

        var pending = stream.Start(player, ["warrior"]).Act(RunActionTypes.StartRun, 0).End(RunStatus.Won);
        Play(stream, player, 'W');
        pending.Verify(pending.LastSeq);   // resolves late: the last stretch is W W (pending) W
        var random = new Random(4242);
        for (var shuffle = 0; shuffle < 4; shuffle++)
        {
            await using var factory = await FactoryAsync();
            var order = shuffle == 0 ? stream.Facts.ToList() : stream.Facts.OrderBy(_ => random.Next()).ToList();
            await ProjectOneByOneAsync(factory, order);
            Assert.Equal(4, await StreakAsync(factory, player));              // WW | WWW | WW (pending, won) W
            Assert.Equal(5, await StreakAsync(factory, player, "warrior"));   // the loss skipped: WWWWW | WW (pending) W
        }
    }

    // ---- the read API (3.6, G13) -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("leaderboards/fastest", HttpStatusCode.NotFound)]
    [InlineData("leaderboards/streak?scope=a%20b", HttpStatusCode.BadRequest)]
    [InlineData("leaderboards/clears?limit=0", HttpStatusCode.BadRequest)]
    [InlineData("leaderboards/clears?limit=101", HttpStatusCode.BadRequest)]   // above Analytics:LeaderboardSize
    [InlineData("leaderboards/clears?limit=100", HttpStatusCode.OK)]
    [InlineData("leaderboards/clears?scope=warrior&limit=10", HttpStatusCode.OK)]
    [InlineData("leaderboards/clears?scope=bard", HttpStatusCode.BadRequest)]   // a character nobody played
    [InlineData("leaderboards/deepest-floor?scope=all", HttpStatusCode.OK)]
    public async Task TheBoards_AreForAnySignedInPlayer_AndCheckTheirParameters(string query, HttpStatusCode expected)
    {
        await using var factory = await FactoryAsync();
        await ProjectAsync(factory, Scenario.Build(player: Guid.NewGuid()).Stream.Facts);   // warrior, cleric and rogue played
        using var anonymous = factory.CreateClient();
        using (var response = await anonymous.GetAsync("/api/v1/analytics/leaderboards/streak", Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var player = factory.ClientWith();
        using (var response = await player.GetAsync("/api/v1/analytics/" + query, Ct))
        {
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Fact]
    public void Scores_EncodeTheValue_AndBreakTiesByTime()
    {
        var early = new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
        var late = early.AddSeconds(1);
        foreach (var value in new long[] { 0, 1, 25, 99_999 })
        {
            foreach (var board in LeaderboardBoards.All)
            {
                Assert.Equal(value, Leaderboards.Value(board, Leaderboards.Score(board, value, early)));
                Assert.Equal(value, Leaderboards.Value(board, Leaderboards.Score(board, value, late)));
                // Lower is better on every board: the earlier entry of a tie scores lower.
                Assert.True(Leaderboards.Score(board, value, early) < Leaderboards.Score(board, value, late));
            }
        }

        Assert.True(Leaderboards.Score(LeaderboardBoards.Clears, 2, late) < Leaderboards.Score(LeaderboardBoards.Clears, 1, early));
        Assert.True(Leaderboards.Score(LeaderboardBoards.FewestMoves, 1, late) < Leaderboards.Score(LeaderboardBoards.FewestMoves, 2, early));
    }
}
