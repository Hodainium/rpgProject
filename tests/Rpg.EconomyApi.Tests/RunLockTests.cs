using System.Net;
using System.Net.Http.Json;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Serialization;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.EconomyApi.Tests.Infrastructure.EconomyFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split E7, E8, E10 (PR 4a; one lock per run since 4b): the run-start and fence calls Runs makes, and the run locks
/// with their on-demand orphan check. F12-F15, the run start idempotent by run id, and the internal role.
/// </summary>
[Collection(StackCollection.Name)]
public class RunLockTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private static async Task<EconomyFactory> SeededAsync(StackFixture stack)
    {
        var factory = await EconomyFactory.CreateAsync(stack);
        await SeedAsync(factory);
        return factory;
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient service, Guid player, Guid runId, long session,
        params string[] party) =>
        await service.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/run-start",
            new RunStartCheckRequest(runId, session, party.Length == 0 ? ["hero.a"] : party, "Ann"), RpgJson.Options, Ct);

    private static async Task<RunStartCheckResponse> StartedAsync(HttpClient service, Guid player, Guid runId, long session,
        params string[] party)
    {
        using var response = await StartAsync(service, player, runId, session, party);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RunStartCheckResponse>(RpgJson.Options, Ct))!;
    }

    private static async Task<DustResponse> DustAsync(GameServerClient client, long session, string card) =>
        await client.DustCardAsync(card, new AccountActionRequest(Guid.NewGuid(), session,
            (await client.GetCollectionAsync(Ct)).AccountVersion), Ct);

    private static async Task<int?> ProblemCodeAsync(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, Ct);
        return problem?.ErrorCode;
    }

    // ---- the run start ---------------------------------------------------------------------------------------------

    /// <summary>E7: the pool is the core set plus what the player owns; a retry of the same run id answers the same, even after a new session.</summary>
    [Fact]
    public async Task RunStart_LocksThePool_AndIsIdempotentByRunId()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var runId = RunIds.Next();

        var first = await StartedAsync(service, player, runId, session, "hero.a");

        Assert.Equal(new[] { "item.core1", "item.core2", "item.k1" }, first.CardPool!.Order(StringComparer.Ordinal));
        Assert.Contains("hero.a", first.UnlockedCharacterIds!);
        Assert.DoesNotContain("hero.m1", first.UnlockedCharacterIds!);

        await client.StartAccountSessionAsync(Ct);   // the session moved on: the first call was fenced when it was made
        await OwnAsync(factory, player, "item.k2");
        var retry = await StartedAsync(service, player, runId, session, "hero.a");

        Assert.Equal(first.CardPool, retry.CardPool);
        Assert.Equal(first.LockedAt, retry.LockedAt);
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1", player));

        // The run id fixes the request: another party under it is refused, never answered with the first pool (review, 4a).
        using var reused = await StartAsync(service, player, runId, session, "hero.b");
        Assert.Equal(System.Net.HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal(ApiErrors.RequestKeyReused, await ProblemCodeAsync(reused));
    }

    [Fact]
    public async Task RunStart_AReplacedSession_Is1412_AndLocksNothing()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var old = (await client.StartAccountSessionAsync(Ct)).Session;
        var current = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();

        using var response = await StartAsync(service, player, RunIds.Next(), old);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, Ct);
        Assert.Equal((ApiErrors.AccountSessionReplaced, current), (problem!.ErrorCode, problem.CurrentSession));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1", player));
    }

    [Fact]
    public async Task RunStart_ACharacterNotOwned_Is1409_AndLocksNothing()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();

        using var response = await StartAsync(service, player, RunIds.Next(), session, "hero.a", "hero.m1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ApiErrors.CharacterLocked, await ProblemCodeAsync(response));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1", player));
    }

    /// <summary>E11, F24 (the role half): a player's token, or a service without economy-internal, is 403 1306; no token is 401.</summary>
    [Fact]
    public async Task Internal_RequiresTheEconomyInternalRole()
    {
        await using var factory = await SeededAsync(stack);
        var (_, player) = factory.Player(Name());
        var token = TestTokens.Issue(Name());
        using var asPlayer = factory.CreateClient();
        asPlayer.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        using var otherService = factory.Service("rpg-verifier", PlayerAuth.RunsInternalRole);
        using var anonymous = factory.CreateClient();

        foreach (var caller in new[] { asPlayer, otherService })
        {
            using var start = await StartAsync(caller, player, Guid.NewGuid(), 1);
            Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
            Assert.Equal(ApiErrors.EconomyInternalRequired, await ProblemCodeAsync(start));
            using var fence = await caller.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/fence", new SessionFenceRequest(1),
                RpgJson.Options, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, fence.StatusCode);
            Assert.Equal(ApiErrors.EconomyInternalRequired, await ProblemCodeAsync(fence));
        }

        using var none = await StartAsync(anonymous, player, Guid.NewGuid(), 1);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks"));
    }

    /// <summary>A service token is no player's on the public paths (spec player-auth A6, as the API's).</summary>
    [Fact]
    public async Task AServiceToken_IsNoPlayer_OnThePublicPaths()
    {
        await using var factory = await SeededAsync(stack);
        using var service = factory.Service();

        using var wallet = await service.GetAsync("/api/v1/wallet", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, wallet.StatusCode);
        Assert.Equal(ApiErrors.ServiceAccountNotAPlayer, await ProblemCodeAsync(wallet));
    }

    /// <summary>E10: the abandon's fence, session only: 204 while current, 409 1412 with the current session after a new login.</summary>
    [Fact]
    public async Task Fence_HoldsForTheCurrentSession_Only()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var first = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();

        using (var ok = await service.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/fence", new SessionFenceRequest(first),
                   RpgJson.Options, Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }

        var second = (await client.StartAccountSessionAsync(Ct)).Session;
        using var stale = await service.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/fence", new SessionFenceRequest(first),
            RpgJson.Options, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var problem = await stale.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, Ct);
        Assert.Equal((ApiErrors.AccountSessionReplaced, second), (problem!.ErrorCode, problem.CurrentSession));
    }

    // ---- the lock --------------------------------------------------------------------------------------------------

    /// <summary>
    /// Spec card-collection 2.3 over Economy's run_locks (user 2026-12-07): a card held at the start is locked (1403, reported
    /// Active), a card acquired after it is not; the collection reports the run as Active.
    /// </summary>
    [Fact]
    public async Task Dust_OfACardHeldAtTheStart_Is1403_ReportedActive()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var runId = RunIds.Next();
        await StartedAsync(service, player, runId, session);
        await OwnAsync(factory, player, "item.k2", DateTimeOffset.UtcNow.AddMinutes(1));

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));
        var free = await DustAsync(client, session, "item.k2");
        var collection = await client.GetCollectionAsync(Ct);

        Assert.Equal((ApiErrors.CardLockedByRun, runId.ToString("D"), "Active"),
            (refused.ErrorCode, refused.Problem!.RunId, refused.Problem.RunStatus));
        Assert.True(free.DustGained > 0);
        Assert.Equal((runId.ToString("D"), "Active"), (collection.ActiveRunId, collection.ActiveRunStatus));
        Assert.Equal(1, factory.Runs.Calls);   // the refused dust asked whether the run had just ended (review 4b): it had not
    }

    /// <summary>F12: Economy answered, Runs' transaction failed: an old unconfirmed lock is dropped on a dust once Runs says 404.</summary>
    [Fact]
    public async Task Lock_Orphan_DroppedOnDust()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var orphan = RunIds.Next();
        await StartedAsync(service, player, orphan, session);
        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 hour' WHERE player_id = $1", player);
        factory.Runs.Answer = id => id == orphan ? RunLookup.NotFound : RunLookup.Exists;

        var dust = await DustAsync(client, session, "item.k1");

        Assert.True(dust.DustGained > 0);
        Assert.Equal(1, factory.Runs.Calls);
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NOT NULL FROM run_locks WHERE player_id = $1", player));
        Assert.Null((await client.GetCollectionAsync(Ct)).ActiveRunId);
    }

    /// <summary>
    /// The orphan check finds the run (its RunStarted is only late): the lock holds and is confirmed, so a later dust asks only
    /// whether the run has ended (review 4b), never the orphan question again.
    /// </summary>
    [Fact]
    public async Task Lock_OrphanCheck_RunExists_KeepsTheLock_AndConfirmsIt()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        await StartedAsync(service, player, RunIds.Next(), session);
        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 hour' WHERE player_id = $1", player);

        for (var i = 0; i < 2; i++)
        {
            var refused = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));
            Assert.Equal(ApiErrors.CardLockedByRun, refused.ErrorCode);
        }

        Assert.Equal(2, factory.Runs.Calls);   // the orphan question, then the ended question
        Assert.True(await factory.ScalarAsync<bool>("SELECT started_seen_at IS NOT NULL FROM run_locks WHERE player_id = $1", player));
    }

    /// <summary>
    /// E8 (user 2026-12-07): a refused start's lock (Runs never wrote its run: 404) holds the card while it is within the grace
    /// (Runs:OrphanAfter, 2 minutes: its run might still be committing), and is dropped past it, so the dust goes through.
    /// </summary>
    [Fact]
    public async Task Lock_ARefusedStartsLock_HoldsWithinTheGrace_AndIsDroppedPastIt()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var refusedRun = RunIds.Next();
        await StartedAsync(service, player, refusedRun, session);
        factory.Runs.Answer = _ => RunLookup.NotFound;

        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 minute' WHERE run_id = $1", refusedRun);
        var within = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));
        Assert.Equal(ApiErrors.CardLockedByRun, within.ErrorCode);
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NULL FROM run_locks WHERE run_id = $1", refusedRun));

        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '2 minutes' WHERE run_id = $1", refusedRun);
        Assert.True((await DustAsync(client, session, "item.k1")).DustGained > 0);
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NOT NULL FROM run_locks WHERE run_id = $1", refusedRun));
    }

    /// <summary>E8: a run Runs commits during the grace (404 at first, then found) keeps its lock throughout, and is confirmed.</summary>
    [Fact]
    public async Task Lock_ARunCommittedDuringTheGrace_KeepsItsLock()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var run = RunIds.Next();
        await StartedAsync(service, player, run, session);

        factory.Runs.Answer = _ => RunLookup.NotFound;   // still committing
        var early = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));
        Assert.Equal(ApiErrors.CardLockedByRun, early.ErrorCode);

        factory.Runs.Answer = _ => RunLookup.Exists;     // committed
        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '3 minutes' WHERE run_id = $1", run);
        var later = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));

        Assert.Equal((ApiErrors.CardLockedByRun, run.ToString("D")), (later.ErrorCode, later.Problem!.RunId));
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NULL AND started_seen_at IS NOT NULL FROM run_locks WHERE run_id = $1", run));
    }

    /// <summary>The orphan check finds the run ended (its RunEnded is late): the lock is released and the dust goes through.</summary>
    [Fact]
    public async Task Lock_OrphanCheck_RunEnded_ReleasesTheLock()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        await StartedAsync(service, player, RunIds.Next(), session);
        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 hour' WHERE player_id = $1", player);
        factory.Runs.Answer = _ => RunLookup.Ended;

        Assert.True((await DustAsync(client, session, "item.k1")).DustGained > 0);
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NOT NULL FROM run_locks WHERE player_id = $1", player));
    }

    /// <summary>F13: Runs cannot be asked: the dust is refused (503 1501, Retry-After), the lock stays.</summary>
    [Fact]
    public async Task Lock_OrphanCheck_RunsDown_Refuses()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        await StartedAsync(service, player, RunIds.Next(), session);
        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 hour' WHERE player_id = $1", player);
        factory.Runs.Answer = _ => RunLookup.Unavailable;

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
        Assert.NotNull(refused.RetryAfter);
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NULL AND started_seen_at IS NULL FROM run_locks WHERE player_id = $1", player));
        Assert.Contains("item.k1", (await client.GetCollectionAsync(Ct)).Owned.Select(c => c.CardId));
    }

    /// <summary>
    /// Review (4a): a dust from a replaced session never asks Runs: even with Runs down it is the fence's 409 1412, not 503.
    /// </summary>
    [Fact]
    public async Task Lock_OrphanCheck_AStaleSession_NeverAsksRuns()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        var old = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        await StartedAsync(service, player, RunIds.Next(), old);
        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 hour' WHERE player_id = $1", player);
        await client.StartAccountSessionAsync(Ct);   // another device logs in: `old` is replaced
        factory.Runs.Answer = _ => RunLookup.Unavailable;

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, old, "item.k1"));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.AccountSessionReplaced), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(0, factory.Runs.Calls);
    }

    /// <summary>
    /// E8, one lock per run (user 2026-12-07): Economy answered a start Runs never wrote (B): run A's lock still holds, so a dust
    /// of A's card is 1403 throughout; once B's lock is old, the dust's check drops it (Runs 404) and A's lock is what refuses.
    /// </summary>
    [Fact]
    public async Task Lock_AStartRunsNeverWrote_LeavesThePreviousRunsLockHolding()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var a = RunIds.Next();
        var b = RunIds.Next();
        await StartedAsync(service, player, a, session);
        await factory.LockHandler.HandleBatchAsync([KafkaFacts.Started(player, a)], Ct);

        await StartedAsync(service, player, b, session);   // Runs' transaction fails after this: B never exists

        var whileYoung = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));
        Assert.Equal((ApiErrors.CardLockedByRun, a.ToString("D")), (whileYoung.ErrorCode, whileYoung.Problem!.RunId));   // never the ghost B
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1 AND ended_at IS NULL", player));

        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 hour' WHERE run_id = $1", b);
        factory.Runs.Answer = id => id == b ? RunLookup.NotFound : RunLookup.Exists;
        var asked = factory.Runs.Calls;
        var afterTheCheck = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));

        Assert.Equal((ApiErrors.CardLockedByRun, a.ToString("D")), (afterTheCheck.ErrorCode, afterTheCheck.Problem!.RunId));
        Assert.Equal(asked + 2, factory.Runs.Calls);   // B as an orphan (404: dropped), A whether it ended (no: it holds)
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NOT NULL FROM run_locks WHERE run_id = $1", b));
        Assert.Equal(a.ToString("D"), (await client.GetCollectionAsync(Ct)).ActiveRunId);   // the ghost B is gone from the collection
    }

    /// <summary>
    /// E8, review 4b (user 2026-12-07): Cancel run, then the same dust at once, before the run's RunEnded has come through
    /// Kafka: Economy asks Runs, which reports the run ended, so the lock is released and the dust goes through; the late
    /// RunEnded changes nothing.
    /// </summary>
    [Fact]
    public async Task Dust_RightAfterTheRunEnded_GoesThrough_BeforeItsRunEnded()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var run = RunIds.Next();
        await StartedAsync(service, player, run, session);
        await factory.LockHandler.HandleBatchAsync([KafkaFacts.Started(player, run)], Ct);
        factory.Runs.Answer = id => id == run ? RunLookup.Ended : RunLookup.Exists;   // abandoned in Runs; RunEnded not here yet

        var dust = await DustAsync(client, session, "item.k1");

        Assert.True(dust.DustGained > 0);
        var released = await factory.ScalarAsync<DateTime>("SELECT ended_at FROM run_locks WHERE run_id = $1", run);
        var late = await factory.LockHandler.HandleBatchAsync([KafkaFacts.Ended(player, run, Rpg.Contracts.Runs.RunStatus.Abandoned)], Ct);
        Assert.Equal([FactResults.Processed], late);
        Assert.Equal(released, await factory.ScalarAsync<DateTime>("SELECT ended_at FROM run_locks WHERE run_id = $1", run));
        Assert.Null((await client.GetCollectionAsync(Ct)).ActiveRunId);
    }

    /// <summary>Review 4b: a run still in play keeps its lock (1403), and so does Runs unreachable: the usual 1403, never 503.</summary>
    [Fact]
    public async Task Dust_ALockWhoseRunIsInPlay_OrRunsDown_Is1403()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var run = RunIds.Next();
        await StartedAsync(service, player, run, session);
        await factory.LockHandler.HandleBatchAsync([KafkaFacts.Started(player, run)], Ct);

        foreach (var answer in new[] { RunLookup.Exists, RunLookup.Unavailable })
        {
            factory.Runs.Answer = _ => answer;
            var refused = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));
            Assert.Equal((HttpStatusCode.Conflict, ApiErrors.CardLockedByRun, run.ToString("D")),
                (refused.StatusCode, refused.ErrorCode, refused.Problem!.RunId));
        }

        Assert.Equal(2, factory.Runs.Calls);
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NULL FROM run_locks WHERE run_id = $1", run));
    }

    /// <summary>
    /// E7, E8 (user 2026-12-07): run A's call reaching Economy after run B's start (Runs timed out on A, the player started again)
    /// adds A's lock beside B's and never replaces it; B's cards stay locked, and A's orphan is dropped by the dust's check.
    /// </summary>
    [Fact]
    public async Task Lock_ALateStartOfAnOlderRun_AddsAnOrphan_AndBsLockHolds()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddHours(-2));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var a = RunIds.Next();
        var b = RunIds.Next();
        var started = await StartedAsync(service, player, b, session);

        await StartedAsync(service, player, a, session);   // late: Runs refuses A itself (1414), its Economy lock is an orphan
        var retried = await StartedAsync(service, player, b, session);

        Assert.Equal(started.LockedAt, retried.LockedAt);   // B's lock is untouched
        Assert.Equal(started.CardPool, retried.CardPool);
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1 AND ended_at IS NULL", player));

        await factory.ExecuteAsync("UPDATE run_locks SET locked_at = locked_at - interval '1 hour' WHERE run_id = $1", a);
        factory.Runs.Answer = id => id == a ? RunLookup.NotFound : RunLookup.Exists;
        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));

        Assert.Equal((ApiErrors.CardLockedByRun, b.ToString("D")), (refused.ErrorCode, refused.Problem!.RunId));
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NOT NULL FROM run_locks WHERE run_id = $1", a));
        Assert.True(await factory.ScalarAsync<bool>("SELECT ended_at IS NULL FROM run_locks WHERE run_id = $1", b));
    }

    /// <summary>E8: a normal start adds the new run's lock; the previous run's lock goes with its own RunEnded.</summary>
    [Fact]
    public async Task Lock_ANormalStart_ReleasesThePreviousLock_ByItsRunEnded()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var a = RunIds.Next();
        var b = RunIds.Next();
        await StartedAsync(service, player, a, session);
        await factory.LockHandler.HandleBatchAsync([KafkaFacts.Started(player, a)], Ct);

        await StartedAsync(service, player, b, session);
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1 AND ended_at IS NULL", player));
        // Until B's RunStarted the confirmed A is the run named (an unconfirmed lock may be an orphan, review 4b).
        Assert.Equal(a.ToString("D"), (await client.GetCollectionAsync(Ct)).ActiveRunId);

        // Runs abandons A in B's start transaction: RunEnded(A), then RunStarted(B).
        await factory.LockHandler.HandleBatchAsync(
            [KafkaFacts.Ended(player, a, Rpg.Contracts.Runs.RunStatus.Abandoned), KafkaFacts.Started(player, b)], Ct);

        Assert.Equal(b, await factory.ScalarAsync<Guid>("SELECT run_id FROM run_locks WHERE player_id = $1 AND ended_at IS NULL", player));
        Assert.True(await factory.ScalarAsync<bool>("SELECT started_seen_at IS NOT NULL FROM run_locks WHERE run_id = $1", b));
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM run_locks WHERE player_id = $1", player));   // kept (7b)
        Assert.Equal(b.ToString("D"), (await client.GetCollectionAsync(Ct)).ActiveRunId);
    }

    /// <summary>
    /// The premise of Runs' superseded check (a start older than a stored run is 1414): Postgres orders the ids Runs makes
    /// (Guid.CreateVersion7) by the time they were made. Economy no longer orders starts (one lock per run, 4b).
    /// </summary>
    [Fact]
    public async Task RunIds_CompareInCreationOrder_InPostgres()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var start = DateTimeOffset.UtcNow;
        Guid[] made = [.. Enumerable.Range(0, 50).Select(i => Guid.CreateVersion7(start.AddMilliseconds(i)))];
        Guid[] shuffled = [.. made.OrderBy(_ => Random.Shared.Next())];

        var ordered = await factory.ScalarAsync<Guid[]>("SELECT array_agg(id ORDER BY id) FROM unnest($1::uuid[]) AS t(id)", shuffled);

        Assert.Equal(made, ordered);
    }

    /// <summary>
    /// F14: the lock lasts until the run's RunEnded (a dust in between is 1403); a late RunEnded of an older run never opens a
    /// newer run's lock; RunStarted confirms the lock.
    /// </summary>
    [Fact]
    public async Task Lock_ReleasedByRunEnded_OfThatRunOnly()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
        await GrantAsync(factory, player);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var older = RunIds.Next();
        var run = RunIds.Next();
        await StartedAsync(service, player, run, session);

        var results = await factory.LockHandler.HandleBatchAsync(
            [KafkaFacts.Started(player, run), KafkaFacts.Ended(player, older, Rpg.Contracts.Runs.RunStatus.Abandoned)], Ct);
        Assert.Equal([FactResults.Processed, FactResults.Processed], results);
        Assert.True(await factory.ScalarAsync<bool>("SELECT started_seen_at IS NOT NULL AND ended_at IS NULL FROM run_locks WHERE player_id = $1", player));
        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => DustAsync(client, session, "item.k1"));
        Assert.Equal(ApiErrors.CardLockedByRun, refused.ErrorCode);

        await factory.LockHandler.HandleBatchAsync([KafkaFacts.Ended(player, run)], Ct);

        Assert.True((await DustAsync(client, session, "item.k1")).DustGained > 0);
        Assert.Null((await client.GetCollectionAsync(Ct)).ActiveRunStatus);
    }

    /// <summary>F15: a dust racing a run start: the account lock orders them, so the card is either out of the pool or locked.</summary>
    [Fact]
    public async Task Dust_RacingRunStart()
    {
        await using var factory = await SeededAsync(stack);
        using var service = factory.Service();
        for (var i = 0; i < 8; i++)
        {
            var (client, player) = factory.Player(Name() + i);
            await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
            await GrantAsync(factory, player);
            var session = (await client.StartAccountSessionAsync(Ct)).Session;
            var version = (await client.GetCollectionAsync(Ct)).AccountVersion;

            var dust = Task.Run(async () =>
            {
                try
                {
                    await client.DustCardAsync("item.k1", new AccountActionRequest(Guid.NewGuid(), session, version), Ct);
                    return (int?)null;
                }
                catch (GameServerApiException ex)
                {
                    return ex.ErrorCode;
                }
            }, Ct);
            var start = Task.Run(() => StartedAsync(service, player, RunIds.Next(), session), Ct);
            var (dustCode, pool) = (await dust, (await start).CardPool!);

            if (dustCode is null)
            {
                Assert.DoesNotContain("item.k1", pool);   // dusted first: never in the pool
            }
            else
            {
                Assert.Equal(ApiErrors.CardLockedByRun, dustCode);   // locked first: in the pool, kept
                Assert.Contains("item.k1", pool);
            }
        }
    }

    /// <summary>The run start waits for the card seeder's first pass (503 1501) rather than lock a run with no pool.</summary>
    [Fact]
    public async Task RunStart_BeforeTheCatalogIsSeeded_Is503()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        factory.TestServices = services =>   // the seeder still on its first pass: it never runs here
        {
            var seeder = services.Single(d => d.ImplementationType == typeof(CardSeeder));
            services.Remove(seeder);
        };
        await factory.MigrateAsync();
        using var service = factory.Service();

        using var response = await StartAsync(service, Guid.NewGuid(), RunIds.Next(), 1);
        using var ready = await factory.CreateClient().GetAsync("/health/ready", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ApiErrors.ServiceUnavailable, await ProblemCodeAsync(response));
        Assert.True(response.Headers.RetryAfter is not null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);   // not ready while the catalog is not seeded
    }
}
