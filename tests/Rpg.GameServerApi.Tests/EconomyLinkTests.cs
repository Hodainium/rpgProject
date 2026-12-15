using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec economy-split PR 4b, Runs' side of the Economy service (the service itself is tested in its own suite): the run-start
/// call before the run exists (E7) with its refusals and its outage (F10, E9) behind the circuit breaker, the abandon's session
/// fence (E10, F16), and the proxy (E2) that forwards the economy paths and never <c>/internal/**</c> (F24). Economy is
/// <see cref="FakeEconomy"/>.
/// </summary>
[Collection(StackCollection.Name)]
public class EconomyLinkTests(StackFixture stack)
{
    private static readonly RunStartRequest Start = new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric"], Session: null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<GameServerApiException> RefusedAsync(Func<Task> call) =>
        await Assert.ThrowsAsync<GameServerApiException>(call);

    /// <summary>The gauge's series line (not its HELP text, which starts "1 while"), with whatever labels the exporter adds.</summary>
    private static System.Text.RegularExpressions.Regex BreakerSeries(int value) =>
        new($@"^rpg_economy_breaker_open(\{{[^}}]*\}})? {value}(\s|$)", System.Text.RegularExpressions.RegexOptions.Multiline);

    private static Task<long> RunsAsync(ApiFactory factory, Guid player) =>
        ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE player_id = '{player}'");

    /// <summary>E7: the call carries the new run's id (UUIDv7, the run then created with it), the session, the party and the name.</summary>
    [Fact]
    public async Task RunStart_AsksEconomyFirst_WithTheRunIdThenCreated()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");

        var run = await client.StartFencedRunAsync(Start, Ct);

        var call = Assert.Single(factory.Economy.RequestsTo("/internal/v1/accounts/"));
        Assert.EndsWith("/run-start", call.PathAndQuery);
        Assert.Equal($"Bearer {FakeEconomy.ServiceToken}", call.Authorization);   // rpg-runs' client-credentials token
        var sent = JsonSerializer.Deserialize<RunStartCheckRequest>(call.Body!, RpgJson.Options)!;
        Assert.Equal(Guid.Parse(run.RunId), sent.RunId);
        Assert.Equal(7, sent.RunId.Version);
        Assert.Equal(factory.Economy.SessionOf(factory.PlayerIdFor("alice")), sent.Session);
        Assert.Equal(["warrior", "cleric"], sent.CharacterIds);
        Assert.Equal("alice", sent.DisplayName);
    }

    /// <summary>E7, card-collection 2.5: the pool Economy answered is the run's (response and row), as the verifier replays it.</summary>
    [Fact]
    public async Task RunStart_StoresEconomysPool()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        factory.Economy.Pool = (_, request) => new RunStartCheckResponse(request.RunId, ["cleric", "warrior"], ["item.a", "item.b"],
            DateTimeOffset.UtcNow);
        var client = await ClientAsync(factory, "alice");

        var run = await client.StartFencedRunAsync(Start, Ct);

        Assert.Equal(["cleric", "warrior"], run.UnlockedCharacterIds);
        Assert.Equal(["item.a", "item.b"], run.CardPool);
        Assert.Equal(1, await ScalarAsync(factory,
            $"""SELECT count(*) FROM runs WHERE run_id = '{run.RunId}' AND card_pool = '["item.a","item.b"]' AND unlocked_characters = '["cleric","warrior"]'"""));
    }

    /// <summary>E7: Economy's refusals reach the client as before the split, and no run is written.</summary>
    [Fact]
    public async Task RunStart_EconomysRefusals_1412_1409_WriteNothing()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var player = factory.PlayerIdFor("alice");
        var client = await ClientAsync(factory, "alice");
        var session = await client.SessionAsync(Ct);
        factory.Economy.NewSession(player);   // a login elsewhere

        var replaced = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.AccountSessionReplaced), (replaced.StatusCode, replaced.ErrorCode));
        Assert.Equal(session + 1, replaced.Problem!.CurrentSession);

        factory.Economy.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/run-start", StringComparison.Ordinal)
            ? FakeEconomy.Problem(HttpStatusCode.BadRequest, ApiErrors.CharacterLocked, "hero.x is not unlocked")
            : null;
        var locked = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session + 1 }, Ct));
        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.CharacterLocked), (locked.StatusCode, locked.ErrorCode));
        Assert.Equal("hero.x is not unlocked", locked.Problem!.Detail);

        Assert.Equal(0, await RunsAsync(factory, player));
    }

    /// <summary>F10, E9: Economy down refuses the start 503 1501 with a Retry-After; nothing is written in Runs.</summary>
    [Fact]
    public async Task RunStart_EconomyDown_503()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var session = await client.SessionAsync(Ct);
        factory.Economy.Down = true;

        var refused = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(TimeSpan.FromSeconds(5), refused.RetryAfter);
        Assert.Equal(0, await RunsAsync(factory, factory.PlayerIdFor("alice")));
    }

    /// <summary>
    /// F10, 3.10: after the configured consecutive failures the breaker opens: the next start is refused without asking Economy;
    /// once the wait is over one trial goes through, and its success closes the breaker. Unexpected answers count as failures.
    /// </summary>
    [Fact]
    public async Task RunStart_BreakerOpen_FailsFast()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>
        {
            ["Economy:BreakerFailures"] = "2", ["Economy:BreakerOpenFor"] = "00:00:01",
        });
        var client = await ClientAsync(factory, "alice");
        var session = await client.SessionAsync(Ct);
        factory.Economy.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/run-start", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : null;
        int Calls() => factory.Economy.RequestsTo("/internal/").Count;

        for (var i = 0; i < 2; i++)
        {
            await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));
        }

        Assert.Equal(2, Calls());
        var fast = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (fast.StatusCode, fast.ErrorCode));
        Assert.Equal(2, Calls());   // the breaker answered; Economy was not asked
        var open = await PollMetricsAsync(factory, text => BreakerSeries(1).IsMatch(text));
        Assert.Matches(BreakerSeries(1), open);
        Assert.Contains("outcome=\"breaker_open\"", open);

        factory.Economy.Answer = null;   // Economy is back
        await Task.Delay(TimeSpan.FromSeconds(1.2), Ct);
        await client.StartRunAsync(Start with { Session = session }, Ct);   // the half-open trial
        await client.StartRunAsync(Start with { Session = session }, Ct);   // closed again
        Assert.Equal(4, Calls());
        var closed = await PollMetricsAsync(factory, text => BreakerSeries(0).IsMatch(text));
        Assert.Matches(BreakerSeries(0), closed);
    }

    /// <summary>4a's open item: a previous run still Verifying refuses the start before Economy is asked (its lock stays).</summary>
    [Fact]
    public async Task RunStart_PreviousVerifying_NeverReachesEconomy()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var first = await client.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Verifying' WHERE run_id = '{first.RunId}'");
        int Starts() => factory.Economy.Requests.Count(r => r.PathAndQuery.EndsWith("/run-start", StringComparison.Ordinal));
        var starts = Starts();
        var session = factory.Economy.SessionOf(factory.PlayerIdFor("alice"));

        var refused = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));
        factory.Economy.NewSession(factory.PlayerIdFor("alice"));   // a login elsewhere: the stale device hears 1412 first (review)
        var replaced = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RunNotActive), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.AccountSessionReplaced), (replaced.StatusCode, replaced.ErrorCode));
        Assert.Equal(starts, Starts());   // the lock was never asked for, so the verifying run's stays
    }

    /// <summary>
    /// Review: two starts of one player racing. Economy orders them by run id (the newer one holds its lock); a start whose Runs
    /// transaction comes after a newer run was stored is 409 1414 and never abandons that newer run.
    /// </summary>
    [Fact]
    public async Task RunStart_OlderThanAStoredRun_IsSuperseded_AndAbandonsNothing()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var player = factory.PlayerIdFor("alice");
        var client = await ClientAsync(factory, "alice");
        var session = await client.SessionAsync(Ct);
        var newer = Guid.CreateVersion7(DateTimeOffset.UtcNow.AddMinutes(5));   // what a start a moment later would have made
        await ExecuteAsync(factory, $"INSERT INTO players VALUES ('{player}', 'alice', now()) ON CONFLICT DO NOTHING");
        await ExecuteAsync(factory,
            "INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, status, started_at) " +
            $"VALUES ('{newer}', '{player}', '{ApiFactory.TestRuleset}', 'descent', '{{warrior}}', 'Active', now())");

        var refused = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RunStartSuperseded), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(1, await RunsAsync(factory, player));
        Assert.Equal(1, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE run_id = '{newer}' AND status = 'Active'"));

        // Review 4b: once that run has ended, a greater id (a host clock that stepped back) never blocks a start.
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = '{newer}'");
        await client.StartRunAsync(Start with { Session = session }, Ct);
        Assert.Equal(2, await RunsAsync(factory, player));
    }

    /// <summary>
    /// Spec economy-split E8 (user 2026-12-07): once Economy has locked the run, Runs' start transaction is bounded by
    /// Economy:RunWriteTimeout. Held up past it (here the player's row lock is held by another transaction), it is cancelled:
    /// 503 1501 with a Retry-After and no run written, so Economy may later treat the lock as an orphan (its grace is far longer).
    /// </summary>
    [Fact]
    public async Task RunStart_AWriteHeldUpPastTheLimit_Is503_AndWritesNothing()
    {
        await using var factory = await ApiFactory.RunsAsync(stack,
            settings: new Dictionary<string, string?> { ["Economy:RunWriteTimeout"] = "00:00:01" });
        var player = factory.PlayerIdFor("alice");
        var client = await ClientAsync(factory, "alice");
        var session = await client.SessionAsync(Ct);
        await ExecuteAsync(factory, $"INSERT INTO players VALUES ('{player}', 'alice', now()) ON CONFLICT DO NOTHING");
        var data = factory.Services.GetRequiredService<NpgsqlDataSource>();
        await using (var holder = await data.OpenConnectionAsync(Ct))
        await using (var hold = await holder.BeginTransactionAsync(Ct))
        {
            await using (var lockRow = new NpgsqlCommand($"SELECT 1 FROM players WHERE player_id = '{player}' FOR UPDATE", holder, hold))
            {
                await lockRow.ExecuteNonQueryAsync(Ct);
            }

            var refused = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));

            Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
            Assert.NotNull(refused.RetryAfter);
            Assert.Single(factory.Economy.RequestsTo("/internal/v1/accounts/"));   // Economy had locked it
            await hold.RollbackAsync(Ct);
        }

        Assert.Equal(0, await RunsAsync(factory, player));
        Assert.Contains("result=\"write_timeout\"",
            await PollMetricsAsync(factory, text => text.Contains("result=\"write_timeout\"", StringComparison.Ordinal)));
    }

    /// <summary>Review: Economy's own quick 503 (its catalog loading) is no breaker failure; abandons stay possible meanwhile.</summary>
    [Fact]
    public async Task RunStart_EconomysOwn503_DoesNotOpenTheBreaker()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?> { ["Economy:BreakerFailures"] = "2" });
        var client = await ClientAsync(factory, "alice");
        var session = await client.SessionAsync(Ct);
        factory.Economy.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/run-start", StringComparison.Ordinal)
            ? FakeEconomy.Problem(HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable, "The card catalog is loading.")
            : null;

        for (var i = 0; i < 4; i++)
        {
            await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));
        }

        Assert.Equal(4, factory.Economy.RequestsTo("/internal/").Count);   // every one reached Economy
        Assert.Matches(BreakerSeries(0), await PollMetricsAsync(factory, text => BreakerSeries(0).IsMatch(text)));
    }

    /// <summary>Review: a half-open trial whose caller went away is released (else the breaker stayed open until a restart).</summary>
    [Fact]
    public void Breaker_ATrialEndedWithoutAnOutcome_IsReleased_AndTheGaugeClosesPastTheWindow()
    {
        var clock = new ManualClock();
        var breaker = new Rpg.GameServerApi.Economy.EconomyBreaker(Microsoft.Extensions.Options.Options.Create(
            new Rpg.GameServerApi.Economy.EconomyOptions { BreakerFailures = 1, BreakerOpenFor = TimeSpan.FromSeconds(10) }), clock);

        breaker.Failed(trial: false);
        Assert.True(breaker.IsOpen);
        Assert.False(breaker.TryEnter(out _));
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.False(breaker.IsOpen);   // past the window, no trial out: not refusing
        Assert.True(breaker.TryEnter(out var trial));
        Assert.True(trial);
        Assert.True(breaker.IsOpen);    // the trial is out: others are refused
        Assert.False(breaker.TryEnter(out _));
        breaker.Failed(trial: false);   // a call in flight from before it opened fails late: no second trial (review round 3)
        Assert.False(breaker.TryEnter(out _));
        breaker.Released();             // its caller cancelled
        Assert.True(breaker.TryEnter(out var next));
        Assert.True(next);
        breaker.Succeeded();
        Assert.True(breaker.TryEnter(out var closed));
        Assert.False(closed);
        Assert.False(breaker.IsOpen);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>
    /// F16, E10: the abandon asks Economy's fence first: a replaced session is 409 1412 and the run stays Active; Economy down is
    /// 503 1501 and the run stays Active; a missing run and a retried cancel never reach Economy.
    /// </summary>
    [Fact]
    public async Task Abandon_FenceCall()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var player = factory.PlayerIdFor("alice");
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var session = factory.Economy.SessionOf(player);
        int Fences() => factory.Economy.RequestsTo($"/internal/v1/accounts/{player:D}/fence").Count;

        factory.Economy.NewSession(player);
        var replaced = await RefusedAsync(() => client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session), Ct));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.AccountSessionReplaced), (replaced.StatusCode, replaced.ErrorCode));
        Assert.Equal(session + 1, replaced.Problem!.CurrentSession);

        factory.Economy.Down = true;
        var down = await RefusedAsync(() => client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session + 1), Ct));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (down.StatusCode, down.ErrorCode));
        Assert.Equal(RunStatus.Active, (await client.GetRunAsync(run.RunId, Ct)).Status);

        factory.Economy.Down = false;
        await client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session + 1), Ct);
        Assert.Equal(RunStatus.Abandoned, (await client.GetRunAsync(run.RunId, Ct)).Status);
        var fences = Fences();
        Assert.Equal(3, fences);

        await client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session), Ct);   // a retried cancel: 204, whatever the session
        var missing = await RefusedAsync(() => client.AbandonRunAsync(Guid.NewGuid().ToString("D"), new RunAbandonRequest(session + 1), Ct));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(fences, Fences());
    }

    /// <summary>Moved from the API's card tests: Runs' own answers to an abandon (ownership, run state), Economy never asked.</summary>
    [Fact]
    public async Task Abandon_AnotherPlayersRun_IsNotFound_AndAnEndedRunIsNotActive()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var other = await ClientAsync(factory, "bob");
        var run = await client.StartFencedRunAsync(Start, Ct);

        var stranger = await RefusedAsync(() => other.AbandonRunAsync(run.RunId, Ct));
        await ExecuteAsync(factory, $"UPDATE runs SET status = 'Lost', ended_at = now() WHERE run_id = '{run.RunId}'");
        var session = factory.Economy.SessionOf(factory.PlayerIdFor("alice"));
        var fences = factory.Economy.RequestsTo("/internal/").Count(r => r.PathAndQuery.EndsWith("/fence", StringComparison.Ordinal));
        factory.Economy.Down = true;   // review: Runs' own answer comes first, never a 503 asking for a retry
        var ended = await RefusedAsync(() => client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session), Ct));

        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RunNotActive), (ended.StatusCode, ended.ErrorCode));
        Assert.Equal(fences, factory.Economy.RequestsTo("/internal/").Count(r => r.PathAndQuery.EndsWith("/fence", StringComparison.Ordinal)));
    }

    /// <summary>Moved from the API's card and session tests: a cancel whose 204 was lost stays a success, also after a newer login.</summary>
    [Fact]
    public async Task Abandon_ARetriedCancel_IsASuccess_AlsoAfterANewerLogin()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var session = factory.Economy.SessionOf(factory.PlayerIdFor("alice"));

        await client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session), Ct);   // its 204 is lost
        await client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session), Ct);
        await client.SessionAsync(Ct);                                                // a login on another device
        await client.AbandonRunAsync(run.RunId, new RunAbandonRequest(session), Ct);   // the old device retries

        Assert.Equal(RunStatus.Abandoned, (await client.GetRunAsync(run.RunId, Ct)).Status);
    }

    /// <summary>
    /// Moved from the API's card tests (the review fix "no run before the catalog"): Economy answers 503 1501 while its catalog
    /// loads; Runs passes the refusal on with a Retry-After and writes nothing, so no run starts without its card checks.
    /// </summary>
    [Fact]
    public async Task RunStart_WhileEconomysCatalogLoads_Is503_WithRetryAfter()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var session = await client.SessionAsync(Ct);
        factory.Economy.Answer = request => request.RequestUri!.AbsolutePath.EndsWith("/run-start", StringComparison.Ordinal)
            ? FakeEconomy.Problem(HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable, "The card catalog is loading.")
            : null;

        var refused = await RefusedAsync(() => client.StartRunAsync(Start with { Session = session }, Ct));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
        Assert.NotNull(refused.RetryAfter);
        Assert.Equal(0, await RunsAsync(factory, factory.PlayerIdFor("alice")));
    }

    /// <summary>E2: an economy path is forwarded as it is (method, path, query, body, the player's token) and Economy's answer passed back.</summary>
    [Fact]
    public async Task Proxy_ForwardsTheEconomyPaths_WithTheTokenAndBody()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var token = factory.TokenFor("alice").AccessToken;
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);

        using (var wallet = await http.GetAsync("/api/v1/wallet?probe=1", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, wallet.StatusCode);
        }

        using (var dust = await http.PostAsJsonAsync("/api/v1/cards/item.k1/dust", new { requestKey = Guid.Empty, session = 3 }, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, dust.StatusCode);
        }

        factory.Economy.Answer = _ => FakeEconomy.Problem(HttpStatusCode.Conflict, ApiErrors.CardLockedByRun, "locked");
        using (var refused = await http.PostAsJsonAsync("/api/v1/packs/descent-pack/open", new { }, Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);   // Economy's own answer, passed through
            Assert.Contains($"\"errorCode\":{ApiErrors.CardLockedByRun}", await refused.Content.ReadAsStringAsync(Ct));
        }

        var forwarded = factory.Economy.Requests.ToList();
        Assert.Contains(forwarded, r => r.Method == HttpMethod.Get && r.PathAndQuery == "/api/v1/wallet?probe=1" && r.Authorization == $"Bearer {token}");
        Assert.Contains(forwarded, r => r.Method == HttpMethod.Post && r.PathAndQuery == "/api/v1/cards/item.k1/dust"
                                        && r.Body!.Contains("\"session\":3", StringComparison.Ordinal));
        Assert.Contains("route=\"economy\"", await PollMetricsAsync(factory, text => text.Contains("rpg_proxy_requests_total")));
    }

    /// <summary>E2: Economy unreachable answers 503 1501 with a Retry-After on its paths; Runs' own paths are untouched.</summary>
    [Fact]
    public async Task Proxy_EconomyDown_503_1501()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        factory.Economy.Down = true;

        var refused = await RefusedAsync(() => client.GetWalletAsync(Ct));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(TimeSpan.FromSeconds(5), refused.RetryAfter);
        await client.GetCurrentRunAsync(Ct);   // Runs still serves its own
    }

    /// <summary>F24: <c>/internal/**</c> is never routed by the API, whatever the token; an anonymous economy path is refused here.</summary>
    [Fact]
    public async Task Proxy_DoesNotRouteInternal()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var player = factory.PlayerIdFor("alice");
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", factory.TokenFor("alice").AccessToken);

        using var start = await http.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/run-start",
            new RunStartCheckRequest(Guid.CreateVersion7(), 1, ["warrior"]), RpgJson.Options, Ct);
        using var fence = await http.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/fence", new SessionFenceRequest(1),
            RpgJson.Options, Ct);
        using var anonymous = await factory.CreateClient().GetAsync("/api/v1/wallet", Ct);

        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, fence.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Empty(factory.Economy.Requests);
    }

    /// <summary>
    /// Spec player-inbox I11 (4e): the inbox paths reach the Inbox unchanged (token, query, body), the gift paths reach Economy, and
    /// the route labels name the service.
    /// </summary>
    [Fact]
    public async Task InboxProxy_ForwardsTheInboxPaths()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var token = factory.TokenFor("alice").AccessToken;
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);

        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/v1/inbox/summary"), (HttpMethod.Get, "/api/v1/inbox/mail?limit=5"),
                     (HttpMethod.Post, "/api/v1/inbox/prompts/ack"), (HttpMethod.Post, "/api/v1/inbox/mail/read"),
                     (HttpMethod.Post, "/api/v1/inbox/mail/delete"), (HttpMethod.Post, "/api/v1/admin/inbox/mail"),
                     (HttpMethod.Post, "/api/v1/admin/inbox/redrive"),
                 })
        {
            using var request = new HttpRequestMessage(method, path);
            if (method == HttpMethod.Post)
            {
                request.Content = JsonContent.Create(new { ids = new[] { 7 } });
            }

            using var response = await http.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var claim = await http.PostAsJsonAsync("/api/v1/economy/gifts/claim", new { giftIds = new[] { Guid.NewGuid() } }, Ct))
        using (var send = await http.PostAsJsonAsync("/api/v1/admin/economy/gifts", new { gems = 5 }, Ct))
        {
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (claim.StatusCode, send.StatusCode));
        }

        var forwarded = factory.Inbox.Requests.ToList();
        Assert.Equal(7, forwarded.Count);
        Assert.All(forwarded, r => Assert.Equal($"Bearer {token}", r.Authorization));
        Assert.Contains(forwarded, r => r.PathAndQuery == "/api/v1/inbox/mail?limit=5");
        Assert.Contains(forwarded, r => r.PathAndQuery == "/api/v1/inbox/prompts/ack" && r.Body!.Contains("\"ids\":[7]", StringComparison.Ordinal));
        Assert.Single(factory.Economy.RequestsTo("/api/v1/economy/gifts/claim"));
        Assert.Single(factory.Economy.RequestsTo("/api/v1/admin/economy/gifts"));
        var metrics = await PollMetricsAsync(factory, text => text.Contains("route=\"inbox-admin\""));
        Assert.Contains("route=\"inbox\"", metrics);
    }

    /// <summary>
    /// Review: the Economy and Inbox addresses have no default, so a deployment that forgets one refuses to start instead of
    /// forwarding to localhost and answering every call 503.
    /// </summary>
    [Theory]
    [InlineData("Economy:BaseUrl")]
    [InlineData("Inbox:BaseUrl")]
    [InlineData("Challenges:BaseUrl")]
    public async Task AMissingServiceAddress_RefusesToStart(string key)
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?> { [key] = "" });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(key.Split(':')[0] + ": BaseUrl required", error.ToString()
            + (error is Microsoft.Extensions.Options.OptionsValidationException o ? string.Join("\n", o.Failures) : ""));
    }

    /// <summary>F9: the Inbox unreachable answers 503 1501 with a Retry-After on its paths only; runs and the economy are untouched.</summary>
    [Fact]
    public async Task ProxyAnswers503_WhenInboxDown()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        factory.Inbox.Down = true;

        var refused = await RefusedAsync(() => client.GetInboxSummaryAsync(Ct));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(TimeSpan.FromSeconds(5), refused.RetryAfter);
        await client.GetCurrentRunAsync(Ct);
        await client.GetWalletAsync(Ct);
    }

    /// <summary>F10: Economy down when Claim is pressed: 503 1501 and nothing reaches it; the Inbox is not involved.</summary>
    [Fact]
    public async Task ClaimWhileEconomyDown_ChangesNothing()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        factory.Economy.Down = true;

        var refused = await RefusedAsync(() => client.ClaimGiftsAsync(new(Guid.NewGuid(), [Guid.NewGuid()], 1), Ct));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
        Assert.Empty(factory.Inbox.Requests);
    }

    /// <summary>I11: the Inbox's paths need a token at the API, and the inbox writes are in the actions bucket (reads are not).</summary>
    [Fact]
    public async Task InboxProxy_AnonymousAndRateLimits()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>
        {
            ["RateLimit:Buckets:actions:Capacity"] = "1", ["RateLimit:Buckets:actions:RefillPerSecond"] = "0.001",
        });
        using var anonymous = await factory.CreateClient().GetAsync("/api/v1/inbox/summary", Ct);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", factory.TokenFor($"rl-{Guid.NewGuid():N}").AccessToken);

        using var first = await http.PostAsJsonAsync("/api/v1/inbox/mail/read", new { ids = new[] { 1 } }, Ct);
        using var second = await http.PostAsJsonAsync("/api/v1/inbox/mail/read", new { ids = new[] { 1 } }, Ct);
        for (var i = 0; i < 3; i++)
        {
            using var read = await http.GetAsync("/api/v1/inbox/summary", Ct);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.TooManyRequests), (first.StatusCode, second.StatusCode));
        Assert.Single(factory.Inbox.RequestsTo("/api/v1/inbox/mail/read"));
    }

    /// <summary>
    /// Spec challenges J13 (4j): the listed challenge paths reach Challenges unchanged (token, query, body), under the route labels
    /// challenges and challenges-admin; a path not listed, and /internal/**, is never forwarded.
    /// </summary>
    [Fact]
    public async Task ChallengesProxy_ForwardsTheListedPathsOnly()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var token = factory.TokenFor("alice").AccessToken;
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);

        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/v1/challenges"), (HttpMethod.Get, "/api/v1/admin/challenges/catalog"),
                     (HttpMethod.Put, "/api/v1/admin/challenges/catalog"), (HttpMethod.Put, "/api/v1/admin/challenges/rewards/standard"),
                     (HttpMethod.Put, "/api/v1/admin/challenges/weeks/2026-W50"), (HttpMethod.Delete, "/api/v1/admin/challenges/weeks/2026-W50"),
                     (HttpMethod.Put, "/api/v1/admin/challenges/days/2026-12-13"), (HttpMethod.Delete, "/api/v1/admin/challenges/days/2026-12-13"),
                     (HttpMethod.Post, "/api/v1/admin/challenges/redrive"),
                 })
        {
            using var request = new HttpRequestMessage(method, path);
            if (method == HttpMethod.Put || method == HttpMethod.Post)
            {
                request.Content = JsonContent.Create(new { amount = 7 });
            }

            using var response = await http.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        foreach (var path in new[] { "/api/v1/challenges/other", "/internal/challenges", "/api/v1/internal/challenges", "/api/v1/admin/challenges/other" })
        {
            using var response = await http.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        var forwarded = factory.Challenges.Requests.ToList();
        Assert.Equal(9, forwarded.Count);
        Assert.All(forwarded, r => Assert.Equal($"Bearer {token}", r.Authorization));
        Assert.Contains(forwarded, r => r.PathAndQuery == "/api/v1/admin/challenges/rewards/standard" && r.Body!.Contains("\"amount\":7", StringComparison.Ordinal));
        Assert.Empty(factory.Inbox.Requests);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("route=\"challenges-admin\""));
        Assert.Contains("route=\"challenges\"", metrics);
    }

    /// <summary>F10: Challenges unreachable answers 503 1501 with a Retry-After on its paths only; runs, the economy and the inbox are untouched.</summary>
    [Fact]
    public async Task ProxyAnswers503_WhenServiceDown()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        factory.Challenges.Down = true;

        var refused = await RefusedAsync(() => client.GetChallengesAsync(Ct));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, ApiErrors.ServiceUnavailable), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(TimeSpan.FromSeconds(5), refused.RetryAfter);
        await client.GetCurrentRunAsync(Ct);
        await client.GetWalletAsync(Ct);
        await client.GetInboxSummaryAsync(Ct);
    }

    /// <summary>
    /// F9: with Challenges down, a run is played as before: it starts, takes its actions, is abandoned and another starts; its facts
    /// are written to the outbox for Challenges to count once it is back; and Runs never called Challenges on the way.
    /// </summary>
    [Fact]
    public async Task ChallengesDown_RunsUnaffected()
    {
        // The relay off, so the facts stay in the outbox to be read here.
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?> { ["Outbox:Enabled"] = "false" });
        var client = await ClientAsync(factory, "alice");
        factory.Challenges.Down = true;

        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);
        Assert.Equal(run.RunId, (await client.GetCurrentRunAsync(Ct))?.RunId);
        await client.AbandonRunAsync(run.RunId, Ct);
        var next = await client.StartFencedRunAsync(Start, Ct);

        Assert.NotEqual(run.RunId, next.RunId);
        foreach (var type in new[] { Rpg.Contracts.Facts.FactTypes.RunStarted, Rpg.Contracts.Facts.FactTypes.RunActionAccepted })
        {
            Assert.True(await ScalarAsync(factory,
                $"SELECT count(*) FROM outbox WHERE type = '{type}' AND payload::text LIKE '%{run.RunId}%'") > 0, type);
        }

        Assert.Empty(factory.Challenges.Requests);
    }

    /// <summary>3.7: the challenge paths need a token at the API and are never rate-limited (no bucket, however many calls).</summary>
    [Fact]
    public async Task ChallengesProxy_AnonymousAndNoRateLimit()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>
        {
            ["RateLimit:Buckets:actions:Capacity"] = "1", ["RateLimit:Buckets:actions:RefillPerSecond"] = "0.001",
            ["RateLimit:Buckets:runs:Capacity"] = "1", ["RateLimit:Buckets:runs:RefillPerSecond"] = "0.001",
            ["RateLimit:Buckets:floors:Capacity"] = "1", ["RateLimit:Buckets:floors:RefillPerSecond"] = "0.001",
        });
        using var anonymous = await factory.CreateClient().GetAsync("/api/v1/challenges", Ct);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", factory.TokenFor($"rl-{Guid.NewGuid():N}").AccessToken);

        for (var i = 0; i < 4; i++)
        {
            using var read = await http.GetAsync("/api/v1/challenges", Ct);
            using var put = await http.PutAsJsonAsync("/api/v1/admin/challenges/rewards/standard", new { amount = 1 }, Ct);
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (read.StatusCode, put.StatusCode));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(4, factory.Challenges.RequestsTo("/api/v1/challenges").Count);
        Assert.Equal(4, factory.Challenges.RequestsTo("/api/v1/admin/challenges/rewards").Count);
    }

    /// <summary>E2: the API keeps the per-player rate limits on the forwarded account actions; a refused request never reaches Economy.</summary>
    [Fact]
    public async Task Proxy_KeepsTheRateLimits()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: new Dictionary<string, string?>
        {
            ["RateLimit:Buckets:actions:Capacity"] = "1", ["RateLimit:Buckets:actions:RefillPerSecond"] = "0.001",
        });
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", factory.TokenFor($"rl-{Guid.NewGuid():N}").AccessToken);

        using var first = await http.PostAsync("/api/v1/account/session", null, Ct);
        using var second = await http.PostAsync("/api/v1/account/session", null, Ct);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Single(factory.Economy.RequestsTo("/api/v1/account/session"));
    }
}
