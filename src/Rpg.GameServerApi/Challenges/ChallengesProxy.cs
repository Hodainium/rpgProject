using System.Diagnostics;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;
using Rpg.GameServerApi.Observability;
using Yarp.ReverseProxy.Forwarder;

namespace Rpg.GameServerApi.Challenges;

/// <summary>Configuration section <c>Challenges</c> (spec challenges 3.9): where the API forwards the challenge paths.</summary>
public sealed class ChallengesOptions
{
    public const string Section = "Challenges";

    /// <summary>
    /// The Challenges service (:5300). Required, no default, as Economy's and the Inbox's (review 4e): a deployment without it must
    /// not start (Development sets it).
    /// </summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>The proxy's wait for the service's answer to start (spec 3.9: 30 s).</summary>
    public TimeSpan ProxyTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Spec challenges J13 (slice 4j): the game reaches the Challenges service through the API, as Economy and the Inbox. The listed paths
/// only, each forwarded unchanged (method, path, query, body, the player's bearer token) with YARP's forwarder, after the API's
/// authentication; no Challenges path is rate-limited (3.7). The service validates the token again and refuses service tokens.
/// <c>/internal/**</c> is never routed. The service unreachable or slower than <c>Challenges:ProxyTimeout</c> → 503 <c>errorCode</c>
/// 1501 with a Retry-After on these paths only: runs, the economy and the inbox are untouched (F10).
/// </summary>
public static class ChallengesProxy
{
    public const string HttpClientName = "challenges";
    public const string RetryAfterSeconds = "5";

    /// <summary>The <c>route</c> labels of <c>rpg_proxy_requests_total</c>: never a path with an id in it.</summary>
    private const string PlayerRoute = "challenges";

    private const string AdminRoute = "challenges-admin";

    public static IServiceCollection AddChallengesLink(this IServiceCollection services)
    {
        services.AddOptions<ChallengesOptions>().BindConfiguration(ChallengesOptions.Section)
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) && o.ProxyTimeout > TimeSpan.Zero,
                "Challenges: BaseUrl required (an absolute URL) and ProxyTimeout positive.")
            .ValidateOnStart();
        services.AddHttpForwarder();
        services.AddHttpClient(HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(3),
                ActivityHeadersPropagator = new ReverseProxyPropagator(DistributedContextPropagator.Current),
            });
        return services;
    }

    public static void MapChallengesProxy(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization();
        // 3.7: the read is never rate-limited, nor are the admin paths.
        Player(api.MapGet("/challenges", ForwardPlayerAsync));
        // economy-admin (catalog, reward rules, weeks, days) and ops-admin (redrive), checked by the service.
        Admin(api.MapGet("/admin/challenges/catalog", ForwardAdminAsync));
        Admin(api.MapPut("/admin/challenges/catalog", ForwardAdminAsync));
        Admin(api.MapPut("/admin/challenges/rewards/{ruleId}", ForwardAdminAsync));
        Admin(api.MapPut("/admin/challenges/weeks/{weekKey}", ForwardAdminAsync));
        Admin(api.MapDelete("/admin/challenges/weeks/{weekKey}", ForwardAdminAsync));
        // Spec daily-challenges 3.7: a day's pin, as a week's.
        Admin(api.MapPut("/admin/challenges/days/{dayKey}", ForwardAdminAsync));
        Admin(api.MapDelete("/admin/challenges/days/{dayKey}", ForwardAdminAsync));
        Admin(api.MapPost("/admin/challenges/redrive", ForwardAdminAsync));
    }

    private static RouteHandlerBuilder Player(RouteHandlerBuilder builder) => builder.WithTags(PlayerRoute);

    private static RouteHandlerBuilder Admin(RouteHandlerBuilder builder) => builder.WithTags(AdminRoute);

    private static Task ForwardPlayerAsync(HttpContext context, IHttpForwarder forwarder, IHttpMessageHandlerFactory handlers,
        IOptions<ChallengesOptions> options, RpgMetrics metrics) => ForwardAsync(context, forwarder, handlers, options, metrics, PlayerRoute);

    private static Task ForwardAdminAsync(HttpContext context, IHttpForwarder forwarder, IHttpMessageHandlerFactory handlers,
        IOptions<ChallengesOptions> options, RpgMetrics metrics) => ForwardAsync(context, forwarder, handlers, options, metrics, AdminRoute);

    private static async Task ForwardAsync(HttpContext context, IHttpForwarder forwarder, IHttpMessageHandlerFactory handlers,
        IOptions<ChallengesOptions> options, RpgMetrics metrics, string route)
    {
        using var invoker = new HttpMessageInvoker(handlers.CreateHandler(HttpClientName), disposeHandler: false);
        var error = await forwarder.SendAsync(context, options.Value.BaseUrl.TrimEnd('/') + "/", invoker,
            new ForwarderRequestConfig { ActivityTimeout = options.Value.ProxyTimeout }, HttpTransformer.Default);
        if (context.RequestAborted.IsCancellationRequested || error is ForwarderError.RequestCanceled or ForwarderError.RequestBodyCanceled)
        {
            return;   // the player went away: nothing to answer, and no outage to count
        }

        if (error != ForwarderError.None && !context.Response.HasStarted)
        {
            // F10: the service unreachable, refusing the connection or too slow: "Challenges are unavailable right now."
            context.Response.Clear();
            context.Response.Headers.RetryAfter = RetryAfterSeconds;
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Challenges unavailable",
                detail: "The challenges service is unavailable; try again shortly.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ServiceUnavailable }).ExecuteAsync(context);
        }

        metrics.ProxyRequest(route, context.Response.StatusCode);
    }
}
