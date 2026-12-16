using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Observability;

namespace Rpg.GameServerApi.Economy;

/// <summary>
/// Configuration section <c>Economy</c> (spec economy-split 3.10): where the Economy service is, how long Runs waits for it, the
/// circuit breaker, and Runs' own Keycloak client (<c>rpg-runs</c>, role <c>economy-internal</c>, E11).
/// </summary>
public sealed class EconomyOptions
{
    public const string Section = "Economy";

    /// <summary>The Economy service (:5400), for Runs' internal calls (E7, E10; the game reaches Economy through the gateway since spec
    /// api-gateway). Required, no default: a deployment without it must not start (Development sets it).</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>One run-start or fence call, token included (E7: 3 s).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Consecutive failures that open the breaker (3.10: 5).</summary>
    public int BreakerFailures { get; set; } = 5;

    /// <summary>How long the breaker stays open before one trial call (3.10: 10 s).</summary>
    public TimeSpan BreakerOpenFor { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The realm's token endpoint. Empty = no token sent (tests with a stand-in Economy).</summary>
    public string TokenEndpoint { get; set; } = "";

    public string ClientId { get; set; } = "rpg-runs";

    public string ClientSecret { get; set; } = "";

    /// <summary>
    /// Spec economy-split E8 (user 2026-12-07): the most Runs' start transaction may take once Economy has locked the run; past it
    /// the transaction is cancelled (503 1501) and the run is never written. Economy drops an unconfirmed lock whose run Runs does
    /// not know only once it is older than its <c>Runs:OrphanAfter</c> (2 min), which must stay well above this.
    /// </summary>
    public TimeSpan RunWriteTimeout { get; set; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// Spec economy-split E7, E10 (PR 4b): Runs calls Economy at a run start and an abandon, behind a circuit breaker, with its own service
/// token. Spec api-gateway GW9: the forwarder half (E2's proxy of the economy paths) moved to the gateway; these calls are Runs' own.
/// </summary>
public static class EconomyLinkExtensions
{
    public static IServiceCollection AddEconomyLink(this IServiceCollection services)
    {
        services.AddOptions<EconomyOptions>().BindConfiguration(EconomyOptions.Section)
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) && o.Timeout > TimeSpan.Zero
                           && o.RunWriteTimeout > TimeSpan.Zero && o.BreakerFailures >= 1 && o.BreakerOpenFor > TimeSpan.Zero
                           && (string.IsNullOrWhiteSpace(o.TokenEndpoint) || Uri.TryCreate(o.TokenEndpoint, UriKind.Absolute, out _)),
                "Economy: BaseUrl required (an absolute URL), TokenEndpoint empty or absolute, Timeout, RunWriteTimeout and BreakerOpenFor positive, BreakerFailures at least 1.")
            // Review round 3: a deployment without a token would send Economy unauthenticated calls, each a 401 read as an outage.
            .Validate<IHostEnvironment>((o, environment) => !(environment.IsProduction() || environment.IsStaging())
                                                            || (!string.IsNullOrWhiteSpace(o.TokenEndpoint) && !string.IsNullOrWhiteSpace(o.ClientSecret)),
                "Economy: TokenEndpoint and ClientSecret are required in Production and Staging (the rpg-runs client's credentials).")
            .ValidateOnStart();
        services.AddHttpClient(ClientCredentialsTokens.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        // A test replaces this primary handler with a stand-in Economy. HttpClient's own propagator carries traceparent into Economy
        // (spec economy-split 5: traceparent on every hop).
        services.AddHttpClient(EconomyClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(3),
            });
        services.AddSingleton<EconomyTokens>();
        services.AddSingleton<EconomyBreaker>();
        services.AddSingleton<EconomyClient>();
        return services;
    }
}

/// <summary>Runs' own service token for Economy (client <c>rpg-runs</c>, role <c>economy-internal</c>; spec economy-split E11).</summary>
public sealed class EconomyTokens(IHttpClientFactory clients, IOptions<EconomyOptions> options, TimeProvider clock)
    : ClientCredentialsTokens(clients, () => new ClientCredentials(options.Value.TokenEndpoint, options.Value.ClientId,
        options.Value.ClientSecret), clock);

/// <summary>
/// The circuit breaker in front of Runs' calls to Economy (spec economy-split E7, E9, 3.10): it opens after
/// <see cref="EconomyOptions.BreakerFailures"/> consecutive failures, refuses every call while open (a run start is answered 503
/// 1501 at once instead of waiting 3 s), and after <see cref="EconomyOptions.BreakerOpenFor"/> lets one trial call through
/// (half-open): its success closes the breaker, its failure opens it again. Refusals (1412, 1409) are answers, not failures.
/// </summary>
public sealed class EconomyBreaker(IOptions<EconomyOptions> options, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private int _failures;
    private DateTimeOffset? _openUntil;
    private bool _trialOut;

    /// <summary>
    /// True while calls are refused without being made (the gauge <c>rpg_economy_breaker_open</c>): inside the open window, or while
    /// the half-open trial is out. Past the window with no trial taken it reads closed (review: an alert must not outlive the
    /// outage just because no run start came to try again).
    /// </summary>
    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return _openUntil is { } until && (clock.GetUtcNow() < until || _trialOut);
            }
        }
    }

    /// <summary>
    /// Whether a call may be made now. While open, one caller at a time gets the half-open trial once the wait is over
    /// (<paramref name="trial"/>); the trial must end in <see cref="Succeeded"/>, <see cref="Failed"/> or <see cref="Released"/>.
    /// </summary>
    public bool TryEnter(out bool trial)
    {
        lock (_gate)
        {
            trial = false;
            if (_openUntil is not { } until)
            {
                return true;
            }

            if (clock.GetUtcNow() < until || _trialOut)
            {
                return false;
            }

            _trialOut = true;
            trial = true;
            return true;
        }
    }

    /// <summary>A trial that ended with no outcome (its caller went away): the next caller may try (review: else it stayed out for good).</summary>
    public void Released()
    {
        lock (_gate)
        {
            _trialOut = false;
        }
    }

    public void Succeeded()
    {
        lock (_gate)
        {
            _failures = 0;
            _openUntil = null;
            _trialOut = false;
        }
    }

    /// <param name="trial">The call was the half-open trial (from <see cref="TryEnter"/>).</param>
    public void Failed(bool trial)
    {
        lock (_gate)
        {
            _failures++;
            if (_openUntil is not null)
            {
                if (trial)
                {
                    _openUntil = clock.GetUtcNow() + options.Value.BreakerOpenFor;   // a failed trial opens it again
                    _trialOut = false;
                }

                return;   // a call already in flight when it opened (review): neither a trial nor a reason to let a second one out
            }

            if (_failures >= Math.Max(1, options.Value.BreakerFailures))
            {
                _openUntil = clock.GetUtcNow() + options.Value.BreakerOpenFor;
                _trialOut = false;
            }
        }
    }
}

public enum EconomyCallOutcome { Ok, SessionReplaced, CharacterLocked, Unavailable }

/// <summary>An internal call's answer: the pool (run start), or a refusal with its detail and the current session.</summary>
public sealed record EconomyCallResult(EconomyCallOutcome Outcome, RunStartCheckResponse? Pool = null, string? Detail = null,
    long? CurrentSession = null);

/// <summary>
/// Runs' synchronous calls to Economy (spec economy-split E7, E10): the run start (fence, ownership, pool and run lock, before Runs
/// inserts the run) and the abandon's session fence. Each is bounded by <see cref="EconomyOptions.Timeout"/> and guarded by
/// <see cref="EconomyBreaker"/>; unreachable, a timeout, a 5xx, a token failure or any answer the contract does not name is
/// <see cref="EconomyCallOutcome.Unavailable"/> (the client gets 503 1501 with a Retry-After, E9). Never retried here: a run-start
/// retry with the same run id is safe (Economy replays it), but the player's own retry is what the 503 asks for.
/// </summary>
public class EconomyClient(IHttpClientFactory clients, EconomyTokens tokens, EconomyBreaker breaker, IOptions<EconomyOptions> options,
    RpgMetrics metrics, ILogger<EconomyClient> logger)
{
    public const string HttpClientName = "economy";

    public virtual Task<EconomyCallResult> StartRunAsync(Guid playerId, RunStartCheckRequest request, CancellationToken ct) =>
        CallAsync("run_start", $"internal/v1/accounts/{playerId:D}/run-start", request, async (response, token) =>
            response.StatusCode == HttpStatusCode.OK
            && await response.Content.ReadFromJsonAsync<RunStartCheckResponse>(RpgJson.Options, token) is { } pool
            && pool.RunId == request.RunId
                ? new EconomyCallResult(EconomyCallOutcome.Ok, pool)
                : null, ct);

    public virtual Task<EconomyCallResult> FenceAsync(Guid playerId, long session, CancellationToken ct) =>
        CallAsync("fence", $"internal/v1/accounts/{playerId:D}/fence", new SessionFenceRequest(session), (response, _) =>
            Task.FromResult(response.StatusCode == HttpStatusCode.NoContent ? new EconomyCallResult(EconomyCallOutcome.Ok) : null), ct);

    private async Task<EconomyCallResult> CallAsync<T>(string call, string path, T body,
        Func<HttpResponseMessage, CancellationToken, Task<EconomyCallResult?>> success, CancellationToken ct)
    {
        if (!breaker.TryEnter(out var trial))
        {
            metrics.EconomyCall(call, "breaker_open", TimeSpan.Zero);
            return new EconomyCallResult(EconomyCallOutcome.Unavailable, Detail: "Economy's circuit breaker is open.");
        }

        var watch = Stopwatch.StartNew();
        var decided = false;   // Succeeded or Failed was called: a trial is released either way
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.Value.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(new Uri(options.Value.BaseUrl.TrimEnd('/') + "/"), path))
            {
                Content = JsonContent.Create(body, options: RpgJson.Options),
            };
            if (await tokens.GetAsync(timeout.Token) is { } token)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
            var result = await success(response, timeout.Token) ?? await RefusalAsync(response, timeout.Token);
            if (result is null && response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                // Economy answered, quickly, that it cannot serve yet (its catalog loading, its Postgres down: 503 1501). Not a
                // breaker failure (review: five starts while it seeds would block abandons too); the client gets 503 all the same.
                breaker.Succeeded();
                decided = true;
                logger.LogWarning("Economy answered 503 to {Call}", call);
                metrics.EconomyCall(call, "unavailable", watch.Elapsed);
                return new EconomyCallResult(EconomyCallOutcome.Unavailable, Detail: "The economy service is unavailable.");
            }

            if (result is null)
            {
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    tokens.Forget();   // a rotated secret or a role taken away: ask Keycloak again next time
                }

                logger.LogWarning("Economy answered {Status} to {Call}: treated as unavailable", (int)response.StatusCode, call);
                decided = true;
                return Unavailable(call, watch.Elapsed, trial);
            }

            breaker.Succeeded();
            decided = true;
            metrics.EconomyCall(call, result.Outcome == EconomyCallOutcome.Ok ? "ok" : "refused", watch.Elapsed);
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException
                                       or JsonException or TokenException or NotSupportedException
                                   && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Economy could not be reached for {Call}: {Message}", call, ex.Message);
            decided = true;
            return Unavailable(call, watch.Elapsed, trial);
        }
        finally
        {
            if (trial && !decided)
            {
                breaker.Released();   // the caller cancelled, or an exception the filter does not name escaped
            }
        }
    }

    private EconomyCallResult Unavailable(string call, TimeSpan elapsed, bool trial)
    {
        breaker.Failed(trial);
        metrics.EconomyCall(call, "unavailable", elapsed);
        return new EconomyCallResult(EconomyCallOutcome.Unavailable, Detail: "The economy service is unavailable.");
    }

    /// <summary>The refusals the contract names (3.3): 409 1412, 400 1409. Anything else is null (unavailable).</summary>
    private static async Task<EconomyCallResult?> RefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode is not (HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            || response.Content.Headers.ContentType?.MediaType != "application/problem+json")
        {
            return null;
        }

        using var problem = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = problem.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("errorCode", out var code)
            || code.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        var detail = root.TryGetProperty("detail", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        return (response.StatusCode, code.GetInt32()) switch
        {
            (HttpStatusCode.Conflict, ApiErrors.AccountSessionReplaced) => new EconomyCallResult(EconomyCallOutcome.SessionReplaced,
                Detail: detail,
                CurrentSession: root.TryGetProperty("currentSession", out var current) && current.ValueKind == JsonValueKind.Number
                    ? current.GetInt64()
                    : null),
            (HttpStatusCode.BadRequest, ApiErrors.CharacterLocked) => new EconomyCallResult(EconomyCallOutcome.CharacterLocked, Detail: detail),
            _ => null,
        };
    }
}
