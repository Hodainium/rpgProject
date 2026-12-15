using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Runs.Steps;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Auth;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec economy-split E4 (2.1): the claim check. The worker asks Runs for a step's input on
/// <c>GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input</c> with a service token (the <c>runs-internal</c> role);
/// Runs answers 200 with the request it built, 425 not ready, 409 decided or voided, 404 unknown.
/// </summary>
[Collection(StackCollection.Name)]
public class StepInputTests(StackFixture stack)
{
    private static readonly Dictionary<string, string?> Quiet = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
        ["Verdicts:Enabled"] = "false",
    };

    private static readonly RunStartRequest Start = new(ApiFactory.TestRuleset, "descent", ["warrior"], Session: null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpClient Service(ApiFactory factory, params string[] roles)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            TestTokens.Issue("rpg-verifier", roles.Length == 0 ? [PlayerAuth.RunsInternalRole] : roles, client: "rpg-verifier").AccessToken);
        return client;
    }

    private static string InputUrl(string runId, int epoch, int stepNo) => $"/internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input";

    /// <summary>F24: a player's token (no role) is refused 403 with the code of a missing role; no token is 401.</summary>
    [Fact]
    public async Task Internal_RequiresRole()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var player = await ClientAsync(factory, "alice");
        var run = await player.StartFencedRunAsync(Start, Ct);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(InputUrl(run.RunId, 0, 0), Ct)).StatusCode);
        using var game = Service(factory, "ops-admin");   // any role but runs-internal
        var refused = await game.GetAsync(InputUrl(run.RunId, 0, 0), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("1305", await refused.Content.ReadAsStringAsync(Ct));   // RunsInternalRequired
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT attempts::bigint FROM run_steps WHERE run_id = '{run.RunId}'"));

        using var worker = Service(factory);
        Assert.Equal(HttpStatusCode.OK, (await worker.GetAsync(InputUrl(run.RunId, 0, 0), Ct)).StatusCode);
    }

    /// <summary>
    /// Spec economy-split E8: Economy's orphan check asks Runs whether a run exists. 200 with its status; 404 is a problem naming
    /// the run asked about (so a bare 404 from a wrong address never drops a lock); its own role, runs-status (not
    /// runs-internal: the verifier reads step inputs, Economy run status).
    /// </summary>
    [Fact]
    public async Task RunStatus_ForTheOrphanCheck()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var player = await ClientAsync(factory, "alice");
        var run = await player.StartFencedRunAsync(Start, Ct);
        using var economy = Service(factory, PlayerAuth.RunsStatusRole);
        using var game = Service(factory, "ops-admin");
        using var verifier = Service(factory);   // runs-internal: step inputs, not run status (review, 4a)
        var missing = Guid.NewGuid();

        var found = await economy.GetFromJsonAsync<Rpg.Contracts.Internal.RunStatusResponse>($"/internal/v1/runs/{run.RunId}",
            Rpg.Contracts.Serialization.RpgJson.Options, Ct);
        using var notFound = await economy.GetAsync($"/internal/v1/runs/{missing:D}", Ct);
        using var refused = await game.GetAsync($"/internal/v1/runs/{run.RunId}", Ct);
        using var notTheVerifiers = await verifier.GetAsync($"/internal/v1/runs/{run.RunId}", Ct);

        Assert.Equal((Guid.Parse(run.RunId), RunStatus.Active, (DateTimeOffset?)null), (found!.RunId, found.Status, found.EndedAt));
        Assert.Equal(factory.PlayerIdFor("alice"), found.PlayerId);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Equal("application/problem+json", notFound.Content.Headers.ContentType?.MediaType);
        Assert.Contains($"\"runId\":\"{missing:D}\"", await notFound.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("1305", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, notTheVerifiers.StatusCode);
    }

    /// <summary>The 200 body is the request Runs built, byte for byte, and each served input counts one attempt.</summary>
    [Fact]
    public async Task StepInput_IsTheBuiltRequest_ByteForByte_AndCountsAnAttempt()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var player = await ClientAsync(factory, "alice");
        var run = await player.StartFencedRunAsync(Start, Ct);
        using var worker = Service(factory);

        var response = await worker.GetAsync(InputUrl(run.RunId, 0, 0), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var store = factory.Services.GetRequiredService<StepStore>();
        var step = await store.LoadAsync(Guid.Parse(run.RunId), 0, 0, Ct);
        var built = await store.BuildAsync(step!, Ct);
        Assert.Equal(built!.RequestJson, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1L, await ScalarAsync(factory, $"SELECT attempts::bigint FROM run_steps WHERE run_id = '{run.RunId}'"));
    }

    /// <summary>F18: step 1 before the genesis snapshot is 425; nothing is counted.</summary>
    [Fact]
    public async Task StepInput_NotReady_425()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var player = await ClientAsync(factory, "alice");
        var run = await player.StartFencedRunAsync(Start, Ct);
        await player.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3)), Ct);
        using var worker = Service(factory);

        var response = await worker.GetAsync(InputUrl(run.RunId, 0, 1), Ct);

        Assert.Equal(425, (int)response.StatusCode);
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT attempts::bigint FROM run_steps WHERE run_id = '{run.RunId}' AND step_no = 1"));
    }

    /// <summary>F19: a step of an epoch the run left is voided on the call and answered 409 superseded.</summary>
    [Fact]
    public async Task StepInput_StaleEpoch_Voided()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var player = await ClientAsync(factory, "alice");
        var run = await player.StartFencedRunAsync(Start, Ct);
        await player.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3)), Ct);
        await ExecuteAsync(factory, $"UPDATE runs SET epoch = 1 WHERE run_id = '{run.RunId}'");   // a rollback moved the run on
        using var worker = Service(factory);

        var response = await worker.GetAsync(InputUrl(run.RunId, 0, 1), Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var conflict = await response.Content.ReadFromJsonAsync<StepInputConflict>(RpgJson.Options, Ct);
        Assert.Equal(StepInputReasons.Superseded, conflict!.Reason);
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}' AND step_no = 1 AND status = 'Voided'"));
    }

    /// <summary>A decided step is 409 duplicate (the job was a second copy); an unknown step is 404.</summary>
    [Fact]
    public async Task StepInput_Decided_409_AndUnknown_404()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var player = await ClientAsync(factory, "alice");
        var run = await player.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $"UPDATE run_steps SET status = 'Verified', verdict = '{{}}', verified_at = now() WHERE run_id = '{run.RunId}'");
        using var worker = Service(factory);

        var decided = await worker.GetAsync(InputUrl(run.RunId, 0, 0), Ct);
        Assert.Equal(HttpStatusCode.Conflict, decided.StatusCode);
        var conflict = await decided.Content.ReadFromJsonAsync<StepInputConflict>(RpgJson.Options, Ct);
        Assert.Equal(("Verified", StepInputReasons.Duplicate), (conflict!.Status, conflict.Reason));

        foreach (var url in new[] { InputUrl(run.RunId, 0, 9), InputUrl(Guid.NewGuid().ToString("D"), 0, 0) })
        {
            using var unknown = await worker.GetAsync(url, Ct);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            // Runs' own 404 names the step unknown, so the worker can tell it from a route that does not exist.
            var body = await unknown.Content.ReadFromJsonAsync<StepInputConflict>(RpgJson.Options, Ct);
            Assert.Equal(("Unknown", StepInputReasons.UnknownStep), (body!.Status, body.Reason));
        }
    }

    /// <summary>
    /// What Runs stored cannot be built into a request (here a card pool that is not a list): asking again cannot help, so the
    /// step is dead-lettered (409 DeadLettered input_error) instead of answering 500 to every retry for ever.
    /// </summary>
    [Fact]
    public async Task StepInput_Unbuildable_DeadLettersTheStep()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var player = await ClientAsync(factory, "alice");
        var run = await player.StartFencedRunAsync(Start, Ct);
        await ExecuteAsync(factory, $$"""UPDATE runs SET card_pool = '{"not":"a list"}' WHERE run_id = '{{run.RunId}}'""");
        using var worker = Service(factory);

        using var response = await worker.GetAsync(InputUrl(run.RunId, 0, 0), Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var conflict = await response.Content.ReadFromJsonAsync<StepInputConflict>(RpgJson.Options, Ct);
        Assert.Equal(("DeadLettered", StepInputReasons.InputError), (conflict!.Status, conflict.Reason));
        Assert.Equal(1L, await ScalarAsync(factory,
            $"SELECT count(*) FROM run_steps WHERE run_id = '{run.RunId}' AND step_no = 0 AND dead_lettered_at IS NOT NULL AND dead_letter_reason = 'input_error'"));
    }

    /// <summary>
    /// Spec economy-split E11 (the condition on player-auth A6): the verifier's service token passes the realm's checks, but it
    /// is no player. Every endpoint outside /internal/** refuses it 403 (code 1304), so a service account never gets or creates
    /// a players row, a run or a wallet.
    /// </summary>
    [Fact]
    public async Task AServiceToken_IsNoPlayer()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        using var worker = Service(factory);
        var serviceId = TestTokens.IdOf("rpg-verifier");
        await factory.Services.GetRequiredService<Rpg.GameServerApi.Migrations.MigrationRunner>().EnsureMigratedAsync(Ct);   // no refused request migrates

        using var start = await worker.PostAsJsonAsync("/api/v1/runs", Start with { Session = 1 }, RpgJson.Options, Ct);
        using var current = await worker.GetAsync("/api/v1/runs/current", Ct);
        using var wallet = await worker.GetAsync("/api/v1/wallet", Ct);

        foreach (var response in new[] { start, current, wallet })
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>(Ct);
            Assert.Equal(Rpg.Contracts.Api.V1.ApiErrors.ServiceAccountNotAPlayer, (int)problem!["errorCode"]!);
        }

        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM players WHERE player_id = '{serviceId}'"));
        Assert.Equal(0L, await ScalarAsync(factory, $"SELECT count(*) FROM runs WHERE player_id = '{serviceId}'"));
    }

    /// <summary>
    /// Spec economy-split 2.1: a job older than the step's last redrive is answered 409 Pending/requeued (its replacement is on
    /// its way), so it never runs Godot; the current generation, and a job without one at generation 0, are served.
    /// </summary>
    [Fact]
    public async Task StepInput_OlderGeneration_IsRequeued()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Quiet);
        var run = await (await ClientAsync(factory, "alice")).StartFencedRunAsync(Start, Ct);
        using var worker = Service(factory);
        Assert.Equal(HttpStatusCode.OK, (await worker.GetAsync(InputUrl(run.RunId, 0, 0), Ct)).StatusCode);
        await ExecuteAsync(factory, $"UPDATE run_steps SET requeue_gen = 2 WHERE run_id = '{run.RunId}' AND step_no = 0");

        using var stale = await worker.GetAsync(InputUrl(run.RunId, 0, 0) + "?gen=1", Ct);
        using var current = await worker.GetAsync(InputUrl(run.RunId, 0, 0) + "?gen=2", Ct);

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var conflict = await stale.Content.ReadFromJsonAsync<StepInputConflict>(RpgJson.Options, Ct);
        Assert.Equal(("Pending", StepInputReasons.Requeued), (conflict!.Status, conflict.Reason));
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }
}
