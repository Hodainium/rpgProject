using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec server-authority Part A, section 4 (failure modes) and 6 (server and client tests): runs, floor seeds, the
/// run read model, through the real Rpg.Client against the real server with dev
/// tokens. Every test gets a database of its own. No actions are uploaded here, so the stairs go after seq 0.
/// </summary>
[Collection(StackCollection.Name)]
public class RunTests(StackFixture stack)
{
    private static readonly RunStartRequest Start =
        new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null);   // the session is added per call (AccountTestExtensions.StartFencedRunAsync)

    /// <summary>The stairs with nothing uploaded: Part B's gate wants the last stored seq, 0.</summary>
    private static readonly FloorSeedRequest Stairs = new(0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StartRun_CreatesActiveRun_WithFloorZeroSeedFromHmac()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");

        var started = await client.StartFencedRunAsync(Start, Ct);
        var summary = await client.GetRunAsync(started.RunId, Ct);

        Assert.Equal(0, started.Floor);
        Assert.Equal(Seeds(factory).Derive(Guid.Parse(started.RunId), 0).ToString(), started.FloorSeed);
        Assert.Equal(RunStatus.Active, summary.Status);
        Assert.Equal(0, summary.CurrentFloor);
        Assert.Equal(0, summary.LastSeq);
        Assert.Equal(ApiFactory.TestRuleset, summary.RulesetVersion);
        Assert.Null(summary.EndedAt);
    }

    [Fact]
    public async Task StartRun_AbandonsPrevious()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");

        var first = await client.StartFencedRunAsync(Start, Ct);
        var firstBefore = await client.GetRunAsync(first.RunId, Ct);
        var second = await client.StartFencedRunAsync(Start, Ct);

        var firstAfter = await client.GetRunAsync(first.RunId, Ct);
        var current = await client.GetCurrentRunAsync(Ct);
        Assert.Equal(RunStatus.Active, firstBefore.Status);
        Assert.Equal(RunStatus.Abandoned, firstAfter.Status);
        Assert.NotNull(firstAfter.EndedAt);
        Assert.Equal(second.RunId, current?.RunId);
        Assert.NotEqual(first.FloorSeed, second.FloorSeed);
    }

    /// <summary>
    /// Test isolation: "alice" is a different player in each factory.
    /// </summary>
    [Fact]
    public async Task ThePlayerOfOneFactory_IsNotThePlayerOfAnother()
    {
        await using var first = await ApiFactory.RunsAsync(stack);
        var alice = await ClientAsync(first, "alice");
        var run = await alice.StartFencedRunAsync(Start, Ct);
        Assert.Equal(run.RunId, (await alice.GetCurrentRunAsync(Ct))?.RunId);

        await using var second = await ApiFactory.RunsAsync(stack);

        Assert.NotEqual(first.PlayerIdFor("alice"), second.PlayerIdFor("alice"));
        Assert.Null(await (await ClientAsync(second, "alice")).GetCurrentRunAsync(Ct));
    }

    [Fact]
    public async Task StartRun_UnknownRuleset_Rejected()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.StartFencedRunAsync(Start with { RulesetVersion = "4.7.2.stable.mono+ffffffffffffffff" }, Ct));

        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Equal(ApiErrors.RulesetMismatch, ex.ErrorCode);
        Assert.Null(await client.GetCurrentRunAsync(Ct));
    }

    [Fact]
    public async Task StartRun_InvalidBody_Returns400()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");

        var noParty = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.StartFencedRunAsync(Start with { CharacterIds = [] }, Ct));
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", client.AccessToken);
        var malformed = await http.PostAsync("/api/v1/runs",
            new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, noParty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Fact]
    public async Task FloorSeed_NextFloor_IssuedOnceVerified()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await GateOpenAsync(factory, run.RunId);
        var floor1 = await client.GetFloorSeedAsync(run.RunId, 1, Stairs, Ct);
        await GateOpenAsync(factory, run.RunId);
        var floor2 = await client.GetFloorSeedAsync(run.RunId, 2, Stairs, Ct);

        Assert.Equal(Seeds(factory).Derive(Guid.Parse(run.RunId), 1).ToString(), floor1.FloorSeed);
        Assert.NotEqual(floor1.FloorSeed, floor2.FloorSeed);
        Assert.Equal(2, (await client.GetRunAsync(run.RunId, Ct)).CurrentFloor);
    }

    [Fact]
    public async Task FloorSeed_Retry_ReturnsSameSeed()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await GateOpenAsync(factory, run.RunId);
        var first = await client.GetFloorSeedAsync(run.RunId, 1, Stairs, Ct);
        var retry = await client.GetFloorSeedAsync(run.RunId, 1, Stairs, Ct);

        Assert.Equal(first, retry);
        Assert.Equal(1, (await client.GetRunAsync(run.RunId, Ct)).CurrentFloor);
        Assert.Equal(2L, await ScalarAsync(factory, $"SELECT count(*) FROM run_floors WHERE run_id = '{run.RunId}'"));
    }

    [Fact]
    public async Task FloorSeed_NotNextFloor_Rejected()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        var skip = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 2, Stairs, Ct));
        await GateOpenAsync(factory, run.RunId);
        await client.GetFloorSeedAsync(run.RunId, 1, Stairs, Ct);
        var back = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetFloorSeedAsync(run.RunId, 0, Stairs, Ct));

        Assert.Equal(ApiErrors.FloorNotReachable, skip.ErrorCode);
        Assert.Equal(ApiErrors.FloorNotReachable, back.ErrorCode);
        Assert.Equal(HttpStatusCode.Conflict, back.StatusCode);
        Assert.Equal(1, (await client.GetRunAsync(run.RunId, Ct)).CurrentFloor);
    }

    [Fact]
    public async Task FloorSeed_EndedRun_Rejected()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var abandoned = await client.StartFencedRunAsync(Start, Ct);
        await client.StartFencedRunAsync(Start, Ct);

        var ex = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.GetFloorSeedAsync(abandoned.RunId, 1, Stairs, Ct));

        Assert.Equal(ApiErrors.RunNotActive, ex.ErrorCode);
    }

    [Fact]
    public async Task Runs_OtherPlayer_NotFound()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var alice = await ClientAsync(factory, "alice");
        var bob = await ClientAsync(factory, "bob");
        var run = await alice.StartFencedRunAsync(Start, Ct);
        await alice.GetRunAsync(run.RunId, Ct);

        var read = await Assert.ThrowsAsync<GameServerApiException>(() => bob.GetRunAsync(run.RunId, Ct));
        var stairs = await Assert.ThrowsAsync<GameServerApiException>(() => bob.GetFloorSeedAsync(run.RunId, 1, Stairs, Ct));
        var missing = await Assert.ThrowsAsync<GameServerApiException>(() =>
            bob.GetRunAsync(Guid.NewGuid().ToString(), Ct));

        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, stairs.StatusCode);
        Assert.Equal(read.Problem?.Title, missing.Problem?.Title);
        Assert.Null(await bob.GetCurrentRunAsync(Ct));
    }

    [Fact]
    public async Task Endpoints_RequireAuth()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var alice = await ClientAsync(factory, "alice");
        var run = await alice.StartFencedRunAsync(Start, Ct);
        // Spec player-auth F3: a token signed by a key the realm does not publish.
        var forged = TestTokens.Create(factory.PlayerIdFor("alice").ToString("D"), "alice", [],
            signing: new Microsoft.IdentityModel.Tokens.SigningCredentials(TestTokens.OtherKey,
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.RsaSha256));

        foreach (var token in new string?[] { null, "not-a-token", forged })
        {
            var client = new GameServerClient(factory.CreateClient(), token);
            Func<Task>[] calls =
            [
                () => client.StartRunAsync(Start with { Session = 1 }, Ct),
                () => client.GetFloorSeedAsync(run.RunId, 1, Stairs, Ct),
                () => client.GetRunAsync(run.RunId, Ct),
                () => client.GetCurrentRunAsync(Ct),
                () => client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(1)), Ct),
                () => client.EndRunAsync(run.RunId, RunLog.End(1, RunEndStatus.Lost), Ct),
                () => client.ResumeAsync(run.RunId, Ct),
                () => client.GetBattleAsync(run.RunId, 1, Ct),
            ];
            foreach (var call in calls)
            {
                var ex = await Assert.ThrowsAsync<GameServerApiException>(call);
                Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
            }
        }

        Assert.Equal(0, (await alice.GetRunAsync(run.RunId, Ct)).LastSeq);
    }

    [Fact]
    public async Task StartRun_PostgresDown_Returns503()
    {
        await using var factory = new ApiFactory(StackFixture.Unreachable.Postgres,
            stack.KafkaBootstrap, "Development");
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", Token(factory, "alice"));

        using var response = await http.PostAsJsonAsync("/api/v1/runs", Start with { Session = 1 }, Ct);   // a valid body (spec account-session)

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task DevConveniences_OffOutsideDevelopment()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, environment: "Production",
            settings: new Dictionary<string, string?>
            {
                ["Ruleset:AcceptAny"] = "true",
            });

        // A properly signed token works: bearer auth itself isn't a development convenience.
        var client = new GameServerClient(factory.GameClient(), Token(factory, "alice"));

        // AcceptAny is set, but outside Development only the Accepted list counts.
        var refused = await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.StartFencedRunAsync(Start with { RulesetVersion = "anything" }, Ct));
        Assert.Equal(ApiErrors.RulesetMismatch, refused.ErrorCode);
        var ruleset = factory.Services.GetRequiredService<RulesetPolicy>();
        Assert.False(ruleset.Accepts("anything"));
        Assert.True(ruleset.Accepts(ApiFactory.TestRuleset));

        // A won run waits for its verdict (Run:AutoApproveWins is gone, spec run-verify 2.6).
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(1)), Ct);
        var end = await client.EndRunAsync(run.RunId, RunLog.End(2, RunEndStatus.Won), Ct);
        Assert.Equal(RunStatus.Verifying, end.Status);
    }

    [Fact]
    public async Task Metrics_CountRunStartsAndFloorSeeds()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.StartFencedRunAsync(Start, Ct);
        await client.GetFloorSeedAsync(run.RunId, 1, Stairs, Ct).ContinueWith(_ => { }, Ct);  // ended: not counted
        var live = await client.StartFencedRunAsync(Start, Ct);
        await GateOpenAsync(factory, live.RunId);
        await client.GetFloorSeedAsync(live.RunId, 1, Stairs, Ct);
        await client.GetFloorSeedAsync(live.RunId, 1, new FloorSeedRequest(), Ct);   // without AfterSeq: not the stairs
        await client.GetFloorSeedAsync(live.RunId, 3, Stairs, Ct).ContinueWith(_ => { }, Ct);

        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_runs_in_progress"));

        Assert.Equal("1", Sample(metrics, "rpg_run_starts_total", "result=\"created\""));
        Assert.Equal("2", Sample(metrics, "rpg_run_starts_total", "result=\"abandoned_previous\""));
        Assert.Equal("1", Sample(metrics, "rpg_floor_seeds_total", "result=\"issued\""));
        Assert.Equal("1", Sample(metrics, "rpg_floor_seeds_total", "result=\"repeated\""));
        Assert.Equal("1", Sample(metrics, "rpg_floor_seeds_total", "result=\"not_reachable\""));
    }

    /// <summary>The value of the series <paramref name="name"/> carrying <paramref name="label"/> (other labels, such as
    /// the exporter's scope labels, may sit beside it), or null.</summary>
    internal static string? Sample(string metrics, string name, string label) =>
        metrics.Split('\n')
            .Where(line => line.StartsWith(name + "{", StringComparison.Ordinal) && line.Contains(label))
            .Select(line => line[(line.LastIndexOf('}') + 1)..].Trim().Split(' ')[0])
            .FirstOrDefault();

    [Fact]
    public async Task Traces_IncludeNpgsqlSpans()
    {
        var sources = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => sources[activity.Source.Name] = true,
        };
        ActivitySource.AddActivityListener(listener);
        await using var factory = await ApiFactory.RunsAsync(stack);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await client.GetRunAsync(run.RunId, Ct);

        Assert.Contains("Npgsql", sources.Keys);
    }

    /// <summary>A client holding a token for <paramref name="player"/> (spec player-auth A13: the test key).</summary>
    internal static Task<GameServerClient> ClientAsync(ApiFactory factory, string player) =>
        Task.FromResult(new GameServerClient(factory.GameClient(), Token(factory, player)));

    /// <summary>A token for <paramref name="player"/> (works in any environment: the factory trusts the test key).</summary>
    internal static string Token(ApiFactory factory, string player) => factory.TokenFor(player).AccessToken;

    private static FloorSeeds Seeds(ApiFactory factory) =>
        new(factory.Services.GetRequiredService<IOptions<SeedOptions>>());

    /// <summary>
    /// What the upload of <c>next_floor</c> and the verdict that verifies the floor leave behind (spec read-optimization 2.6): the
    /// current floor verified, the next one stored with its seed and current. The seed and stairs tests here are about seeds and
    /// ordering; the gate itself (1107) is tested in RunVerifyTests, the verdict in Rpg.VerifierWorker.Tests.
    /// </summary>
    internal static async Task GateOpenAsync(ApiFactory factory, string runId)
    {
        var next = (int)await ScalarAsync(factory, $"SELECT current_floor::bigint + 1 FROM runs WHERE run_id = '{runId}'");
        await ExecuteAsync(factory,
            $"""
             INSERT INTO run_floors (run_id, floor, floor_seed, issued_at)
             VALUES ('{runId}', {next}, {Seeds(factory).Derive(Guid.Parse(runId), next)}, now()) ON CONFLICT DO NOTHING;
             UPDATE run_floors SET verified_at = now() WHERE run_id = '{runId}' AND floor < {next};
             UPDATE runs SET current_floor = {next} WHERE run_id = '{runId}';
             """);
    }

    internal static async Task ExecuteAsync(ApiFactory factory, string sql)
    {
        // Migrations run in the background (as Runs' own raw SQL does, wait for them): since spec api-gateway a test's account
        // session goes to the Economy stand-in, not through Runs, so no request gives them time before the first statement.
        await factory.Services.GetRequiredService<Migrations.MigrationRunner>().EnsureMigratedAsync(Ct);
        await using var command = factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    internal static async Task<long> ScalarAsync(ApiFactory factory, string sql)
    {
        await factory.Services.GetRequiredService<Migrations.MigrationRunner>().EnsureMigratedAsync(Ct);
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Gauges appear after their first observation, counters after the first scrape; poll briefly.</summary>
    internal static async Task<string> PollMetricsAsync(ApiFactory factory, Func<string, bool> ready)
    {
        var http = factory.CreateClient();
        var deadline = Stopwatch.StartNew();
        string text;
        do
        {
            text = await http.GetStringAsync("/metrics", Ct);
            if (ready(text))
            {
                break;
            }

            await Task.Delay(250, Ct);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(15));

        return text;
    }
}
