using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests;
using Rpg.Hosting.Redis;

namespace Rpg.EconomyApi.Tests.Infrastructure;

/// <summary>
/// Runs' part in the tests ported from the API suite (spec economy-split 4b): what <c>POST /api/v1/runs</c> and the abandon asked of
/// the economy is now Economy's side of the same rule. A run start is the internal run-start call with Runs' service token (the
/// pool and the lock are Economy's); a run's end is its <c>RunEnded</c> fact through the lock handler; the abandon's session fence
/// is the internal fence call. A refusal is thrown as the game client would see it (<see cref="GameServerApiException"/>), so the
/// ported assertions read the same.
/// </summary>
public static class RunCalls
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The internal run-start call Runs makes (spec economy-split E7), with an explicit run id and session.</summary>
    public static async Task<RunStartCheckResponse> StartRunAsync(this EconomyFactory factory, Guid playerId, Guid runId, long session,
        params string[] party)
    {
        using var service = factory.Service();
        using var response = await service.PostAsJsonAsync($"/internal/v1/accounts/{playerId:D}/run-start",
            new RunStartCheckRequest(runId, session, party.Length == 0 ? ["hero.a"] : party, "p"), RpgJson.Options, Ct);
        await ThrowIfRefusedAsync(response);
        return (await response.Content.ReadFromJsonAsync<RunStartCheckResponse>(RpgJson.Options, Ct))!;
    }

    /// <summary>
    /// A run start with the client's account session (the API suite's <c>StartFencedRunAsync</c>): a new run id (UUIDv7, later than
    /// any before), and a 1412 the helper caused itself (another client of the same player logged in) answered with a new session.
    /// </summary>
    public static async Task<RunStartCheckResponse> StartRunAsync(this EconomyFactory factory, GameServerClient client, Guid playerId,
        params string[] party)
    {
        long replaced = 0;
        for (var attempt = 0; ; attempt++)
        {
            var session = await client.SessionAsync(Ct, replaced);
            try
            {
                return await factory.StartRunAsync(playerId, RunIds.Next(), session, party);
            }
            catch (GameServerApiException ex) when (attempt < 50 && ex.ErrorCode == ApiErrors.AccountSessionReplaced)
            {
                replaced = session;
            }
        }
    }

    /// <summary>The abandon's session fence (spec economy-split E10): 204, or the refusal thrown.</summary>
    public static async Task FenceAsync(this EconomyFactory factory, Guid playerId, long session, HttpClient? service = null)
    {
        using var owned = service is null ? factory.Service() : null;
        using var response = await (service ?? owned!).PostAsJsonAsync($"/internal/v1/accounts/{playerId:D}/fence",
            new SessionFenceRequest(session), RpgJson.Options, Ct);
        await ThrowIfRefusedAsync(response);
    }

    /// <summary>The run's end as Runs publishes it: its <c>RunEnded</c> fact, handled by the run-lock consumer's handler.</summary>
    public static async Task EndRunAsync(this EconomyFactory factory, Guid playerId, Guid runId, RunStatus status)
    {
        var results = await factory.LockHandler.HandleBatchAsync([KafkaFacts.Ended(playerId, runId, status)], Ct);
        Assert.Equal([FactResults.Processed], results);
    }

    /// <summary>Runs' abandon, Economy's part: the fence with the client's session, then the run's <c>RunEnded</c> (Abandoned).</summary>
    public static async Task AbandonRunAsync(this EconomyFactory factory, GameServerClient client, Guid playerId, Guid runId)
    {
        await factory.FenceAsync(playerId, await client.SessionAsync(Ct));
        await factory.EndRunAsync(playerId, runId, RunStatus.Abandoned);
    }

    /// <summary>Waits until Economy's Redis connection is up (it connects in the background; the API suite waited on readiness).</summary>
    public static Task RedisConnectedAsync(this EconomyFactory factory)
    {
        var redis = factory.Services.GetRequiredService<RedisConnection>();
        return Eventually.TrueAsync(() => Task.FromResult(redis.DatabaseIfConnected is not null), "Redis is connected");
    }

    /// <summary>Gauges appear after their first observation, counters after the first scrape; polls briefly (the API suite's).</summary>
    public static async Task<string> PollMetricsAsync(this EconomyFactory factory, Func<string, bool> ready)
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

            await Task.Delay(100, Ct);
        }
        while (deadline.Elapsed < TimeSpan.FromSeconds(10));

        return text;
    }

    private static async Task ThrowIfRefusedAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        ApiProblem? problem = null;
        try
        {
            problem = await response.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, Ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Not a problem body (a bare 401).
        }

        throw new GameServerApiException(response.StatusCode, problem, $"{(int)response.StatusCode} {problem?.Title}",
            response.Headers.RetryAfter?.Delta);
    }
}
