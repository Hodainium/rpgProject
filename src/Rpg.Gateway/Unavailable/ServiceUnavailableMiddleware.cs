using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;
using Rpg.Gateway.Observability;
using Rpg.Gateway.Routing;
using Yarp.ReverseProxy.Forwarder;

namespace Rpg.Gateway.Unavailable;

/// <summary>Configuration section <c>Gateway</c> (spec api-gateway 3.2).</summary>
public sealed class GatewayOptions
{
    public const string Section = "Gateway";

    /// <summary>GW5's coarse cap on a request body, in wire bytes (Runs' decompressed log limit: a valid upload is always under it).</summary>
    public long MaxRequestBodyBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>The <c>Retry-After</c> of the gateway's own 503 1501.</summary>
    public int RetryAfterSeconds { get; set; } = 5;
}

/// <summary>
/// Spec api-gateway GW7, in YARP's proxy pipeline around the forwarder: when the forward failed and no byte of an answer was sent, the
/// answer says whether the request reached the service. <b>Not reached</b> (the connection was refused or never made, no destination):
/// 503 <c>errorCode</c> 1501 with <c>Retry-After</c>, safe to repeat. <b>Reached, no answer within the cluster's ActivityTimeout</b>:
/// 504. <b>Reached, the connection broke</b>: 502. 502 and 504 carry no <c>errorCode</c> and no <c>Retry-After</c>: the service may
/// have done the work. Whatever a service answers itself is passed through untouched (F13); a client that went away gets nothing and
/// counts as no failure (F8). Also counts <c>rpg_proxy_requests_total</c> by the route's <c>MetricRoute</c>, and turns a body that
/// passed GW5's cap while it streamed into a 413.
/// </summary>
public static partial class ServiceUnavailableMiddleware
{
    public static IReverseProxyApplicationBuilder UseGatewayAnswers(this IReverseProxyApplicationBuilder proxy)
    {
        proxy.Use(async (context, next) =>
        {
            await next();

            var route = context.GetReverseProxyFeature().Route;
            var cluster = route.Config.ClusterId ?? "unknown";
            var metrics = context.RequestServices.GetRequiredService<GatewayMetrics>();
            if (context.GetForwarderErrorFeature() is { Error: not ForwarderError.None } failure)
            {
                // A connection never made is no client's doing, whatever YARP calls it (a connect timeout is a cancellation to it).
                if (context.RequestAborted.IsCancellationRequested
                    || (ClientWentAway(failure.Error) && !NeverConnected(failure.Exception)))
                {
                    return;   // F8: nothing to answer, and no outage to count
                }

                if (BodyTooLarge(failure.Exception))
                {
                    if (!context.Response.HasStarted)
                    {
                        context.Response.Clear();
                        var cap = context.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value.MaxRequestBodyBytes;
                        await BodyCap.TooLargeAsync(context, cap);
                    }
                }
                else if (Classify(failure.Error, failure.Exception) is { } status && !context.Response.HasStarted)
                {
                    // Spec api-gateway D6: the metric says what happened (cluster, status); the log line says why (YARP's own line is
                    // Information, under the gateway's Yarp: Warning filter), and the HttpClient span carries the exception too.
                    metrics.ProxyUnavailable(cluster, status);
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServiceUnavailableMiddleware))
                        .LogWarning(failure.Exception, "Gateway answered {Status} for cluster {Cluster}: {Error}", status, cluster,
                            ErrorName(failure.Error));
                    await AnswerAsync(context, cluster, status);
                }
            }

            metrics.ProxyRequest(route.Config.Metadata?.GetValueOrDefault(RouteTableCheck.MetricRouteKey) ?? "other",
                context.Response.StatusCode);
        });
        return proxy;
    }

    /// <summary>The player cancelled or disconnected: YARP cancelled the upstream call.</summary>
    public static bool ClientWentAway(ForwarderError error) => error is ForwarderError.RequestCanceled
        or ForwarderError.RequestBodyCanceled or ForwarderError.ResponseBodyCanceled or ForwarderError.ResponseBodyClient
        or ForwarderError.UpgradeRequestCanceled or ForwarderError.UpgradeResponseCanceled or ForwarderError.UpgradeResponseClient;

    /// <summary>
    /// The gateway's own status for a failed forward: 503 not reached, 504 timed out, 502 broken; null for a failure of the client's
    /// own (a body it could not send: YARP's 400 stands, no service is at fault).
    /// </summary>
    public static int? Classify(ForwarderError error, Exception? exception) => error switch
    {
        ForwarderError.NoAvailableDestinations => StatusCodes.Status503ServiceUnavailable,
        // Before the timeout case (review fix): YARP reports the connect timeout, a cancellation, as RequestTimedOut, though
        // nothing was sent.
        _ when NeverConnected(exception) => StatusCodes.Status503ServiceUnavailable,
        ForwarderError.RequestTimedOut or ForwarderError.UpgradeActivityTimeout => StatusCodes.Status504GatewayTimeout,
        ForwarderError.RequestBodyClient or ForwarderError.UpgradeRequestClient => null,
        _ => StatusCodes.Status502BadGateway,
    };

    /// <summary>
    /// True when no connection to the service was made, so nothing was sent: the connection was refused or failed (.NET reports
    /// <see cref="HttpRequestError.ConnectionError"/>), its name did not resolve, or the connect timeout passed (a
    /// <see cref="TaskCanceledException"/> over a <see cref="TimeoutException"/>, which YARP files under
    /// <see cref="ForwarderError.RequestTimedOut"/> like the activity timeout; that one's cancellation has no
    /// <see cref="TimeoutException"/> in it).
    /// </summary>
    public static bool NeverConnected(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError }
                || e is TaskCanceledException { InnerException: TimeoutException })
            {
                return true;
            }
        }

        return false;
    }

    private static bool BodyTooLarge(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>YARP's <see cref="ForwarderError"/> name in snake case, for the log line (no longer a label: spec api-gateway D6).</summary>
    public static string ErrorName(ForwarderError error) => SnakeCase().Replace(error.ToString(), "$1_$2").ToLowerInvariant();

    [GeneratedRegex("([a-z0-9])([A-Z])")]
    private static partial Regex SnakeCase();

    /// <summary>"runs" → "Runs": the service as a title names it.</summary>
    public static string ServiceName(string cluster) =>
        cluster.Length == 0 ? cluster : char.ToUpperInvariant(cluster[0]) + cluster[1..];

    private static async Task AnswerAsync(HttpContext context, string cluster, int status)
    {
        var service = ServiceName(cluster);
        context.Response.Clear();
        if (status == StatusCodes.Status503ServiceUnavailable)
        {
            var retryAfter = context.RequestServices.GetRequiredService<IOptions<GatewayOptions>>().Value.RetryAfterSeconds;
            context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
            await Results.Problem(statusCode: status, title: $"{service} unavailable",
                detail: $"The {cluster} service cannot be reached; nothing was sent to it. Try again shortly.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ServiceUnavailable }).ExecuteAsync(context);
            return;
        }

        var (title, detail) = status == StatusCodes.Status504GatewayTimeout
            ? ($"{service} timed out", $"The {cluster} service did not answer in time; it may have carried the request out.")
            : ($"{service} failed", $"The connection to the {cluster} service broke before it answered; it may have carried the request out.");
        await Results.Problem(statusCode: status, title: title, detail: detail).ExecuteAsync(context);
    }
}

/// <summary>
/// Spec api-gateway GW5: one coarse cap on a request body, <see cref="GatewayOptions.MaxRequestBodyBytes"/> on the wire, before
/// routing. A declared <c>Content-Length</c> over it is 413 with nothing read; a streamed body that passes it fails while YARP sends
/// it on (the server's body-size limit, set here), which <see cref="ServiceUnavailableMiddleware"/> answers 413. The body is never
/// decompressed or inspected: the exact per-endpoint limits are the services' own.
/// </summary>
public static class BodyCap
{
    public static void UseBodyCap(this WebApplication app)
    {
        var cap = app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value.MaxRequestBodyBytes;
        app.Use(async (context, next) =>
        {
            if (context.Request.ContentLength > cap)
            {
                await TooLargeAsync(context, cap);
                return;
            }

            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                size.MaxRequestBodySize = cap;
            }

            await next(context);
        });
    }

    public static Task TooLargeAsync(HttpContext context, long cap) =>
        Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Request body too large",
            detail: $"The body may be at most {cap} bytes on the wire.").ExecuteAsync(context);
}
