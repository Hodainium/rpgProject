using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Serialization;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>
/// Spec economy-split PR 4b: the API suite's stand-in for the Economy service (its own suite tests the real one). It answers what
/// Runs and the game client ask of it: <c>POST /api/v1/account/session</c> (one session counter per player), the internal
/// <c>run-start</c> (the session fence, then the pool the test chose: none by default) and <c>fence</c>. Every request it receives
/// is recorded (<see cref="Requests"/>), so a test sees what the proxy forwarded; <see cref="Down"/> makes it unreachable and
/// <see cref="Answer"/> replaces any answer. Never a rule of Economy's beyond the session fence.
/// </summary>
public sealed class FakeEconomy
{
    private readonly ConcurrentDictionary<Guid, long> _sessions = new();

    public sealed record Received(HttpMethod Method, string PathAndQuery, string? Authorization, string? Body);

    public ConcurrentQueue<Received> Requests { get; } = new();

    /// <summary>True: every request fails as a refused connection (Economy down, F10).</summary>
    public volatile bool Down;

    /// <summary>The pool a run start returns (both null: no catalog, as Economy without one).</summary>
    public Func<Guid, RunStartCheckRequest, RunStartCheckResponse>? Pool { get; set; }

    /// <summary>A test's own answer for a request (null: the stand-in's).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Answer { get; set; }

    public long SessionOf(Guid playerId) => _sessions.GetValueOrDefault(playerId);

    /// <summary>A new session, as a login elsewhere would (the next fenced call with the old one is 1412).</summary>
    public long NewSession(Guid playerId) => _sessions.AddOrUpdate(playerId, 1, (_, s) => s + 1);

    public HttpMessageHandler Handler() => new StandIn(this);

    /// <summary>The token Runs gets for its Economy calls from <see cref="TokenEndpoint"/>.</summary>
    public const string ServiceToken = "rpg-runs-test-token";

    /// <summary>A client-credentials token endpoint that answers every request with <see cref="ServiceToken"/>.</summary>
    public static HttpMessageHandler TokenEndpoint() => new TokenStandIn();

    public IReadOnlyList<Received> RequestsTo(string pathPrefix) =>
        Requests.Where(r => r.PathAndQuery.StartsWith(pathPrefix, StringComparison.Ordinal)).ToList();

    private async Task<HttpResponseMessage> AnswerAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Enqueue(new Received(request.Method, request.RequestUri!.PathAndQuery, request.Headers.Authorization?.ToString(), body));
        if (Down)
        {
            throw new HttpRequestException("Connection refused (the stand-in Economy is down)");
        }

        if (Answer?.Invoke(request) is { } own)
        {
            return own;
        }

        var path = request.RequestUri!.AbsolutePath;
        var segments = path.Trim('/').Split('/');
        if (request.Method == HttpMethod.Post && path == "/api/v1/account/session")
        {
            var player = PlayerOf(request);
            var session = NewSession(player);
            return Json(HttpStatusCode.OK, new AccountSessionResponse(session,
                new CollectionResponse([], 0, 0, 0, null, null, [], [])));
        }

        if (request.Method == HttpMethod.Post && segments is ["internal", "v1", "accounts", var id, "run-start"])
        {
            var player = Guid.Parse(id);
            var start = JsonSerializer.Deserialize<RunStartCheckRequest>(body!, RpgJson.Options)!;
            if (Fenced(player, start.Session) is { } refused)
            {
                return refused;
            }

            return Json(HttpStatusCode.OK, Pool?.Invoke(player, start)
                                           ?? new RunStartCheckResponse(start.RunId, null, null, DateTimeOffset.UtcNow));
        }

        if (request.Method == HttpMethod.Post && segments is ["internal", "v1", "accounts", var fenceId, "fence"])
        {
            var fence = JsonSerializer.Deserialize<SessionFenceRequest>(body!, RpgJson.Options)!;
            return Fenced(Guid.Parse(fenceId), fence.Session) ?? new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return Json(HttpStatusCode.OK, new { forwarded = path });   // what a proxied economy path gets back here
    }

    /// <summary>The account-session fence (spec account-session 2.2): an older session is 409 1412 naming the current one.</summary>
    private HttpResponseMessage? Fenced(Guid playerId, long session)
    {
        var current = SessionOf(playerId);
        if (session == current)
        {
            return null;
        }

        var problem = new Dictionary<string, object?>
        {
            ["title"] = "Account session replaced", ["status"] = 409, ["detail"] = $"Session {session} was replaced by {current}.",
            ["errorCode"] = ApiErrors.AccountSessionReplaced, ["currentSession"] = current,
        };
        var response = Json(HttpStatusCode.Conflict, problem);
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
        return response;
    }

    private static Guid PlayerOf(HttpRequestMessage request) =>
        Guid.Parse(new JsonWebToken(request.Headers.Authorization!.Parameter).Subject);

    private static HttpResponseMessage Json<T>(HttpStatusCode status, T value) =>
        new(status) { Content = JsonContent.Create(value, options: RpgJson.Options) };

    /// <summary>A problem answer as Economy gives one (for <see cref="Answer"/>).</summary>
    public static HttpResponseMessage Problem(HttpStatusCode status, int errorCode, string detail = "")
    {
        var response = Json(status, new Dictionary<string, object?>
        {
            ["status"] = (int)status, ["detail"] = detail, ["errorCode"] = errorCode,
        });
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json");
        return response;
    }

    private sealed class TokenStandIn : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new Dictionary<string, object> { ["access_token"] = ServiceToken, ["expires_in"] = 300 }),
            });
    }

    private sealed class StandIn(FakeEconomy economy) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            economy.AnswerAsync(request, cancellationToken);
    }
}
