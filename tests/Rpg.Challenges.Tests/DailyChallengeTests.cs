using System.Net;
using System.Net.Http.Json;
using Rpg.Challenges.Tests.Infrastructure;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.Challenges.Tests.Infrastructure.RunFacts;

namespace Rpg.Challenges.Tests;

/// <summary>
/// Spec daily-challenges 4, 6 (slice 4l): the daily cycle against a real Postgres (and, for D3, a real broker): duplicates (D2), killed
/// after the commit (D3), the day boundary (D4), a run across midnight (D5), no stats (D7), only the day's set (D9), a day pinned
/// later (D10), a daily on a run criterion, the day pin endpoints, invalid dailies (D13) and the read's daily section.
/// </summary>
[Collection(StackCollection.Name)]
public class DailyChallengeTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name() => "p-" + Guid.NewGuid().ToString("N")[..12];

    private static ChallengeEntry Daily(string id, ChallengeCriterion criterion, long target) =>
        new(id, ChallengeTabs.Daily, ChallengeCycles.Daily, criterion, [target], DailyPool: true);

    private static readonly ChallengeEntry Keys = Daily("daily.keys_found", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys.Found"]), 3);

    private static readonly ChallengeEntry Shop = Daily("daily.shop", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Shop.Bought"]), 2);

    private static readonly ChallengeEntry Battles = Daily("daily.battles", new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Battles.Won"]), 5);

    private static readonly ChallengeEntry Win = Daily("daily.win", new ChallengeCriterion(CriterionTypes.Clears), 1);

    private static readonly ChallengeEntry Clears = new("clears", ChallengeTabs.Completions, ChallengeCycles.Once,
        new ChallengeCriterion(CriterionTypes.Clears), [1]);

    private static readonly ChallengeEntry[] Entries = [Keys, Shop, Battles, Win, Clears];

    private async Task<ChallengesFactory> ReadyAsync(IReadOnlyDictionary<string, string?>? settings = null, bool topics = false)
    {
        var factory = await ChallengesFactory.CreateAsync(stack, settings, topics: topics);
        await factory.ReadyAsync(Entries);
        return factory;
    }

    /// <summary>Pins <paramref name="day"/> to <paramref name="ids"/> as the admin PUT writes it.</summary>
    private static Task PinAsync(ChallengesFactory factory, string day, params string[] ids) =>
        factory.ExecuteAsync("INSERT INTO challenge_days (day_key, entry_ids, pinned_by, pinned_at) VALUES ($1, $2, 'test', now())", day, ids);

    private static readonly DateTimeOffset Noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    /// <summary>D2 (acceptance 1): the same ActionVerified with stats, twice, counts once; one completion, one fact.</summary>
    [Fact]
    public async Task Daily_DuplicateFact_CountsOnce()
    {
        await using var factory = await ReadyAsync();
        await PinAsync(factory, "2026-12-13", Keys.Id);
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var fact = Stats(player, run, 4, [("Stat.Keys.Found", 3)], Noon);
        factory.Clock.Now = Noon.AddMinutes(1);   // DR7: the day is open

        Assert.Equal([ChallengeResults.Counted, ChallengeResults.Duplicate], await factory.HandleAsync(fact, fact));
        Assert.Equal([ChallengeResults.Duplicate], await factory.HandleAsync(fact));
        Assert.Equal(3, await factory.ProgressAsync(player, Keys.Id, "2026-12-13"));
        var completed = Assert.Single(await factory.OutboxAsync());
        Assert.Equal((Keys.Id, 1, 1, "2026-12-13", 100, "standard"), (completed.Payload.ChallengeId, completed.Payload.Tier,
            completed.Payload.TierCount, completed.Payload.CycleKey, completed.Payload.Amount, completed.Payload.RewardRule));
        Assert.Equal(ChallengeFactsHandler.CompletionId(player, Keys.Id, 1, "2026-12-13"), completed.EventId);
    }

    /// <summary>
    /// D3 (acceptance 2): Challenges dies after its commit, before the offset commit: the batch comes again, every event is processed
    /// already, so one completion and one ChallengeCompleted.
    /// </summary>
    [Fact]
    public async Task Daily_KilledAfterCommit_CompletesOnce()
    {
        await using var factory = await ReadyAsync(new Dictionary<string, string?> { ["Challenges:ConsumerEnabled"] = "true" }, topics: true);
        var now = DateTimeOffset.UtcNow;
        await PinAsync(factory, ChallengeWeeks.DayKey(now), Keys.Id);
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var kills = 0;
        factory.Handler.AfterCommitHook = () => Interlocked.Increment(ref kills) == 1
            ? throw new InvalidOperationException("killed after the commit")
            : Task.CompletedTask;

        await ProduceAsync(factory.KafkaBootstrap, factory.Prefix,
            [Stats(player, run, 1, [("Stat.Keys.Found", 2)], now), Stats(player, run, 2, [("Stat.Keys.Found", 2)], now)]);

        await Eventually.TrueAsync(async () => Volatile.Read(ref kills) >= 2
                                               && await factory.CountAsync("SELECT count(*) FROM challenge_processed_events") == 2,
            "the batch read again");
        Assert.Equal(4, await factory.ProgressAsync(player, Keys.Id, ChallengeWeeks.DayKey(now)));
        Assert.Single(await factory.OutboxAsync());
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_parked_events"));
    }

    /// <summary>D4, DC4: an action received 23:59:59 UTC counts for that day, whenever it is verified; the next second is the next day.</summary>
    [Fact]
    public async Task DayBoundary_UsesReceiptTime()
    {
        await using var factory = await ReadyAsync();
        await PinAsync(factory, "2026-12-13", Keys.Id);
        await PinAsync(factory, "2026-12-14", Keys.Id);
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var last = new DateTimeOffset(2026, 12, 13, 23, 59, 59, TimeSpan.Zero);

        factory.Clock.Now = last;   // DR7: handled before the day closes
        await factory.HandleAsync(Stats(player, run, 1, [("Stat.Keys.Found", 3)], last));   // verified later: occurred-at is now
        factory.Clock.Now = last.AddSeconds(2);
        await factory.HandleAsync(Stats(player, run, 2, [("Stat.Keys.Found", 1)], last.AddSeconds(1)));

        Assert.Equal(3, await factory.ProgressAsync(player, Keys.Id, "2026-12-13"));
        Assert.Equal(1, await factory.ProgressAsync(player, Keys.Id, "2026-12-14"));
        var completed = Assert.Single(await factory.OutboxAsync());
        Assert.Equal(("2026-12-13", last), (completed.Payload.CycleKey, completed.Payload.CompletedAt));
    }

    /// <summary>D5: a run across midnight counts each action for its own day; the two days' progress are separate.</summary>
    [Fact]
    public async Task RunAcrossMidnight_SplitsByDay()
    {
        await using var factory = await ReadyAsync();
        await PinAsync(factory, "2026-12-13", Shop.Id, Keys.Id);
        await PinAsync(factory, "2026-12-14", Keys.Id);
        var (player, run) = (Guid.NewGuid(), Guid.NewGuid());
        var midnight = new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        factory.Clock.Now = midnight.AddMinutes(-5);   // DR7: each handled while its day is open
        await factory.HandleAsync(Stats(player, run, 1, [("Stat.Keys.Found", 2), ("Stat.Shop.Bought", 1)], midnight.AddMinutes(-10)));
        factory.Clock.Now = midnight.AddMinutes(15);
        await factory.HandleAsync(Stats(player, run, 2, [("Stat.Keys.Found", 2), ("Stat.Shop.Bought", 1)], midnight.AddMinutes(10)));

        Assert.Equal((2L, 2L), (await factory.ProgressAsync(player, Keys.Id, "2026-12-13"), await factory.ProgressAsync(player, Keys.Id, "2026-12-14")));
        Assert.Equal(1, await factory.ProgressAsync(player, Shop.Id, "2026-12-13"));
        Assert.Equal(0, await factory.ProgressAsync(player, Shop.Id, "2026-12-14"));   // not in the 14th's set
        Assert.Empty(await factory.OutboxAsync());
    }

    /// <summary>D7, DC10: an action without stats (a verifier from before the field) counts nothing for a daily, but is processed.</summary>
    [Fact]
    public async Task NoStats_CountsNothing()
    {
        await using var factory = await ReadyAsync();
        await PinAsync(factory, "2026-12-13", Keys.Id);
        var player = Guid.NewGuid();

        Assert.Equal([ChallengeResults.NoMatch, ChallengeResults.NoMatch],
            await factory.HandleAsync(Stats(player, Guid.NewGuid(), 1, null, Noon), Stats(player, Guid.NewGuid(), 1, [], Noon)));
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_progress"));
        Assert.Equal(2, await factory.CountAsync("SELECT count(*) FROM challenge_processed_events"));
    }

    /// <summary>D9: with no pin the day's set is the draw; a daily not in it counts nothing.</summary>
    [Fact]
    public async Task Daily_OnlyTheDaysSetCounts()
    {
        await using var factory = await ReadyAsync();
        var player = Guid.NewGuid();
        var drawn = ChallengeWeeks.DrawEntries("2026-12-13", Entries.Where(e => e.DailyPool).Select(e => e.Id), 3);
        var stats = new (string, int)[] { ("Stat.Keys.Found", 1), ("Stat.Shop.Bought", 1), ("Stat.Battles.Won", 1) };
        factory.Clock.Now = Noon.AddMinutes(1);   // DR7: the day is open

        await factory.HandleAsync(Stats(player, Guid.NewGuid(), 1, stats, Noon));

        foreach (var entry in new[] { Keys, Shop, Battles })
        {
            Assert.Equal(drawn.Contains(entry.Id) ? 1 : 0, await factory.ProgressAsync(player, entry.Id, "2026-12-13"));
        }
    }

    /// <summary>D10: a day pinned after facts of that day were counted: later facts count against the pin; counted progress stays.</summary>
    [Fact]
    public async Task DayPin_AppliesFromNow()
    {
        await using var factory = await ReadyAsync();
        await PinAsync(factory, "2026-12-13", Keys.Id);
        var player = Guid.NewGuid();
        factory.Clock.Now = Noon.AddMinutes(2);   // DR7: the day is open
        await factory.HandleAsync(Stats(player, Guid.NewGuid(), 1, [("Stat.Keys.Found", 1), ("Stat.Shop.Bought", 1)], Noon));

        await factory.ExecuteAsync("UPDATE challenge_days SET entry_ids = ARRAY['daily.shop'] WHERE day_key = '2026-12-13'");
        await factory.HandleAsync(Stats(player, Guid.NewGuid(), 1, [("Stat.Keys.Found", 1), ("Stat.Shop.Bought", 1)], Noon.AddMinutes(1)));

        Assert.Equal(1, await factory.ProgressAsync(player, Keys.Id, "2026-12-13"));
        Assert.Equal(1, await factory.ProgressAsync(player, Shop.Id, "2026-12-13"));
    }

    /// <summary>DC2, 2.2: a daily on a run criterion ("Win a run today") is keyed by the day of the run's EndedAt.</summary>
    [Fact]
    public async Task ADailyRunCriterion_IsKeyedByTheEndedAtDay()
    {
        await using var factory = await ReadyAsync();
        await PinAsync(factory, "2026-12-13", Win.Id);
        var player = Guid.NewGuid();
        var ended = new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.Zero);
        factory.Clock.Now = ended.AddSeconds(30);   // DR7: the day is open

        await factory.HandleAsync(Run(player, Guid.NewGuid(), RunStatus.Won, ["warrior"], 9, endedAt: ended));

        Assert.Equal(1, await factory.ProgressAsync(player, Win.Id, "2026-12-13"));
        Assert.Equal(1, await factory.ProgressAsync(player, Clears.Id));
        Assert.Equal(["2026-12-13", "once"], (await factory.OutboxAsync()).Select(f => f.Payload.CycleKey).Order(StringComparer.Ordinal));
    }

    // ---- the API -----------------------------------------------------------------------------------------------------------

    private static GameServerClient Admin(ChallengesFactory factory) => factory.Player("admin-" + Guid.NewGuid(), PlayerAuth.EconomyAdminRole).Client;

    /// <summary>3.7: the read carries the day, its end and the day's set with today's progress; the once list holds no daily.</summary>
    [Fact]
    public async Task TheRead_HasTheDaysSet()
    {
        await using var factory = await ReadyAsync();
        var (client, player) = factory.Player(Name());
        var now = DateTimeOffset.UtcNow;
        var day = ChallengeWeeks.DayKey(now);
        await factory.HandleAsync(Stats(player, Guid.NewGuid(), 1, [("Stat.Keys.Found", 2), ("Stat.Shop.Bought", 2), ("Stat.Battles.Won", 2)], now));

        var read = await client.GetChallengesAsync(Ct);

        Assert.Equal((day, ChallengeWeeks.DayEndsAt(now)), (read.DayKey, read.DayEndsAt));
        var drawn = ChallengeWeeks.DrawEntries(day, Entries.Where(e => e.DailyPool).Select(e => e.Id), 3);
        Assert.Equal(drawn, read.Daily!.Select(p => p.Entry.Id));
        Assert.All(read.Daily!.Where(p => p.Entry.Criterion.Type == CriterionTypes.Stat), p => Assert.Equal(2L, p.Value));
        Assert.Equal(["clears"], read.Challenges.Select(p => p.Entry.Id));
    }

    /// <summary>DC5: a pinned day replaces the draw; unpinned, the draw is back. The pin is economy-admin's.</summary>
    [Fact]
    public async Task APinnedDay_ReplacesTheDraw()
    {
        await using var factory = await ReadyAsync();
        var admin = Admin(factory);
        var (client, _) = factory.Player(Name());
        var day = ChallengeWeeks.DayKey(DateTimeOffset.UtcNow);
        var drawn = (await client.GetChallengesAsync(Ct)).Daily!.Select(p => p.Entry.Id).ToList();

        var pinned = await admin.PinChallengeDayAsync(day, new ChallengeDayRequest(["daily.win", "daily.keys_found"]), Ct);
        Assert.Equal(["daily.win", "daily.keys_found"], pinned.EntryIds);
        Assert.Equal(["daily.win", "daily.keys_found"], (await client.GetChallengesAsync(Ct)).Daily!.Select(p => p.Entry.Id));

        await admin.UnpinChallengeDayAsync(day, Ct);
        Assert.Equal(drawn, (await client.GetChallengesAsync(Ct)).Daily!.Select(p => p.Entry.Id));

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue(Name(), [PlayerAuth.OpsAdminRole]).AccessToken);
        using var put = await http.PutAsJsonAsync($"/api/v1/admin/challenges/days/{day}", new ChallengeDayRequest(["daily.win"]), RpgJson.Options, Ct);
        using var delete = await http.DeleteAsync($"/api/v1/admin/challenges/days/{day}", Ct);
        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (put.StatusCode, delete.StatusCode));
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_days"));
    }

    /// <summary>D13: an invalid daily entry or day pin is 400 1601 and writes nothing.</summary>
    [Fact]
    public async Task InvalidDaily_Is400_1601()
    {
        await using var factory = await ReadyAsync();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("admin-bad", [PlayerAuth.EconomyAdminRole]).AccessToken);
        ChallengeCatalogRequest Catalog(ChallengeEntry entry) => new([entry], ["warrior"]);

        HttpResponseMessage[] responses =
        [
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog", Catalog(Keys with { DailyPool = false }), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog", Catalog(Clears with { DailyPool = true }), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog", Catalog(Keys with { Always = true }), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog",
                Catalog(Keys with { Criterion = new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Keys.Found"]) }), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog",
                Catalog(Keys with { Criterion = new ChallengeCriterion(CriterionTypes.Stat, Subjects: ["Stat.Keys.Found"], Chapters: ["chapter.crypt"]) }),
                RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/catalog",
                Catalog(Win with { Criterion = new ChallengeCriterion(CriterionTypes.RunWon, WeeklyParty: true) }), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/days/2026-02-30", new ChallengeDayRequest(["daily.win"]), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/days/2026-W50", new ChallengeDayRequest(["daily.win"]), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/days/2026-12-13", new ChallengeDayRequest(["clears"]), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/days/2026-12-13", new ChallengeDayRequest(["daily.win", "daily.win"]), RpgJson.Options, Ct),
            await http.PutAsJsonAsync("/api/v1/admin/challenges/days/2026-12-13", new ChallengeDayRequest([]), RpgJson.Options, Ct),
            await http.DeleteAsync("/api/v1/admin/challenges/days/13-12-2026", Ct),
        ];

        foreach (var response in responses)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains($"\"errorCode\":{ApiErrors.ChallengeCatalogInvalid}", await response.Content.ReadAsStringAsync(Ct));
            }
        }

        Assert.Equal(1, await factory.CountAsync("SELECT count(*) FROM challenge_catalogs"));
        Assert.Equal(0, await factory.CountAsync("SELECT count(*) FROM challenge_days"));
    }
}
