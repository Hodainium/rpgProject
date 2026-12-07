using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace Rpg.VerifierWorker;

/// <summary>What Runs answered for a step's input (spec economy-split 2.1).</summary>
public abstract record StepInputAnswer
{
    /// <summary>200: the request JSON as Runs built it (passed to Godot unchanged) and its kind.</summary>
    public sealed record Ready(string RequestJson, StepKind Kind) : StepInputAnswer;

    /// <summary>425: not ready (step 1 waits for the genesis snapshot).</summary>
    public sealed record NotReady : StepInputAnswer;

    /// <summary>409: decided, voided or dead-lettered (<see cref="StepInputConflict"/>).</summary>
    public sealed record Gone(StepInputConflict Conflict) : StepInputAnswer;

    /// <summary>404: no such step.</summary>
    public sealed record NotFound : StepInputAnswer;

    /// <summary>
    /// 200 with a body the worker cannot read (no usable <c>kind</c>: a contract bug or version skew). Asking again gives the same
    /// body, so the job is dead-lettered (<c>input_error</c>) with a result, instead of waiting on a retry tier for ever.
    /// </summary>
    public sealed record Unreadable(string Detail) : StepInputAnswer;

    /// <summary>Runs did not answer usably (down, a timeout, a 5xx, a 401/403): the job waits on a retry tier (F17).</summary>
    public sealed record Unavailable(string Detail) : StepInputAnswer;
}

/// <summary>Where a step's input comes from: Runs over HTTP; tests may answer in process.</summary>
public interface IStepInputSource
{
    Task<StepInputAnswer> GetAsync(VerifyStepJob job, CancellationToken ct);
}

/// <summary>
/// The claim check (spec economy-split E4): <c>GET /internal/v1/runs/{runId}/steps/{epoch}/{stepNo}/input</c> on Runs, with a
/// service token (<see cref="ServiceTokens"/>). Never throws for Runs' trouble: that is <see cref="StepInputAnswer.Unavailable"/>.
/// </summary>
public sealed class HttpStepInputSource(IHttpClientFactory clients, ServiceTokens tokens, WorkerMetrics metrics,
    ILogger<HttpStepInputSource> logger) : IStepInputSource
{
    public const string HttpClientName = "runs";

    public async Task<StepInputAnswer> GetAsync(VerifyStepJob job, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var answer = await AskAsync(job, ct);
        metrics.StepInput(answer switch
        {
            StepInputAnswer.Ready => "ok",
            StepInputAnswer.NotReady => "not_ready",
            StepInputAnswer.Gone => "gone",
            StepInputAnswer.NotFound => "not_found",
            StepInputAnswer.Unreadable => "unreadable",
            _ => "unavailable",
        }, Stopwatch.GetElapsedTime(started));
        return answer;
    }

    private async Task<StepInputAnswer> AskAsync(VerifyStepJob job, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"internal/v1/runs/{job.RunId:D}/steps/{job.Epoch}/{job.StepNo}/input"
                + (job.RequeueGen > 0 ? $"?gen={job.RequeueGen}" : ""));   // a redriven job's generation (spec economy-split 2.1)
            if (await tokens.GetAsync(ct) is { } token)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, ct);
            switch ((int)response.StatusCode)
            {
                case 200:
                    var json = await response.Content.ReadAsStringAsync(ct);
                    try
                    {
                        var kind = JsonSerializer.Deserialize<KindOnly>(json, RpgJson.Options)?.Kind
                                   ?? throw new JsonException("the step request has no kind");
                        return new StepInputAnswer.Ready(json, kind);
                    }
                    catch (JsonException ex)
                    {
                        return new StepInputAnswer.Unreadable(ex.Message);
                    }
                case 425:
                    return new StepInputAnswer.NotReady();
                case 409:
                    var conflict = await response.Content.ReadFromJsonAsync<StepInputConflict>(RpgJson.Options, ct);
                    return conflict is null
                        ? new StepInputAnswer.Unavailable("409 without a body")
                        : new StepInputAnswer.Gone(conflict);
                case 404:
                    // Runs' own 404 names the step unknown; any other (a wrong base address, an API without the route) is not an
                    // answer about the step, and dropping the job on it would lose it.
                    var unknown = await ReadConflictAsync(response, ct);
                    return unknown?.Reason == StepInputReasons.UnknownStep
                        ? new StepInputAnswer.NotFound()
                        : new StepInputAnswer.Unavailable("404 that is not Runs' unknown step");
                case 401 or 403:
                    tokens.Forget();   // a revoked or expired token: the next attempt fetches a new one
                    logger.LogWarning("Runs refused the worker's token ({Status}): is the rpg-verifier client set up?", (int)response.StatusCode);
                    return new StepInputAnswer.Unavailable($"{(int)response.StatusCode} from Runs");
                default:
                    return new StepInputAnswer.Unavailable($"{(int)response.StatusCode} from Runs");
            }
        }
        // InvalidOperationException and UriFormatException: a setting the HTTP client cannot use (a token endpoint without a
        // scheme). A configuration mistake postpones the job; it must not dead-letter every step.
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or TokenException
                                       or InvalidOperationException or UriFormatException
                                   && !ct.IsCancellationRequested)
        {
            return new StepInputAnswer.Unavailable(ex.Message);
        }
    }

    private static async Task<StepInputConflict?> ReadConflictAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<StepInputConflict>(RpgJson.Options, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed record KindOnly([property: JsonPropertyName("kind")] StepKind? Kind);
}

/// <summary>A service token could not be had (Keycloak down, a wrong secret).</summary>
public sealed class TokenException(string message) : Exception(message);

/// <summary>
/// The worker's service token (spec economy-split E11): Keycloak client credentials (<c>rpg-verifier</c>), cached until shortly
/// before it expires. No token endpoint configured = no token (a stand-in Runs in tests).
/// </summary>
public sealed class ServiceTokens(IHttpClientFactory clients, IOptions<RunsOptions> options, TimeProvider clock)
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CachedToken? _cached;   // one reference: never read half written by another slot

    public const string HttpClientName = "keycloak";

    public async Task<string?> GetAsync(CancellationToken ct)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.TokenEndpoint))
        {
            return null;
        }

        if (_cached is { } cached && cached.Until > clock.GetUtcNow())
        {
            return cached.Token;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } again && again.Until > clock.GetUtcNow())
            {
                return again.Token;
            }

            using var response = await clients.CreateClient(HttpClientName).PostAsync(settings.TokenEndpoint,
                new FormUrlEncodedContent([
                    new("grant_type", "client_credentials"), new("client_id", settings.ClientId),
                    new("client_secret", settings.ClientSecret),
                ]), ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new TokenException($"the token endpoint answered {(int)response.StatusCode}");
            }

            var token = await response.Content.ReadFromJsonAsync<TokenResponse>(ct)
                        ?? throw new TokenException("the token endpoint answered no token");
            var lifetime = TimeSpan.FromSeconds(Math.Max(0, token.ExpiresIn));
            _cached = new CachedToken(token.AccessToken, clock.GetUtcNow() + (lifetime > Margin * 2 ? lifetime - Margin : lifetime / 2));
            return token.AccessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token (Runs refused it).</summary>
    public void Forget() => _cached = null;

    private sealed record CachedToken(string Token, DateTimeOffset Until);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
