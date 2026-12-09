using System.Diagnostics;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.RateLimiting;
using Yarp.ReverseProxy.Forwarder;

namespace Rpg.GameServerApi.Inbox;

/// <summary>Configuration section <c>Inbox</c> (spec player-inbox 3.7): where the API forwards the inbox paths.</summary>
public sealed class InboxOptions
{
    public const string Section = "Inbox";

    /// <summary>The Inbox service (:5500). Required, no default: a deployment without it must not start (Development sets it).</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>The proxy's wait for the Inbox's answer to start.</summary>
    public TimeSpan ProxyTimeout { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Spec player-inbox I11 (slice 4e): the game reaches the Inbox through the API, as it reaches Economy (<c>EconomyProxy</c>, spec
/// economy-split E2). The listed paths only, each forwarded unchanged (method, path, query, body, the player's bearer token) with
/// YARP's forwarder, after the API's authentication and rate limits; the Inbox validates the token again and refuses service
/// tokens. <c>/internal/**</c> is never routed. The Inbox unreachable → 503 <c>errorCode</c> 1501 with a Retry-After on these paths
/// only: runs and the economy are untouched (F9).
/// </summary>
public static class InboxProxy
{
    public const string HttpClientName = "inbox";
    public const string RetryAfterSeconds = "5";

    /// <summary>The <c>route</c> labels of <c>rpg_proxy_requests_total</c>: never a path with an id in it.</summary>
    private const string PlayerRoute = "inbox";

    private const string AdminRoute = "inbox-admin";

    public static IServiceCollection AddInboxLink(this IServiceCollection services)
    {
        services.AddOptions<InboxOptions>().BindConfiguration(InboxOptions.Section)
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) && o.ProxyTimeout > TimeSpan.Zero,
                "Inbox: BaseUrl required (an absolute URL) and ProxyTimeout positive.")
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

    public static void MapInboxProxy(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization();
        // 3.6: the reads are polled (I9) and never rate-limited; the writes are in the actions bucket.
        Player(api.MapGet("/inbox/summary", ForwardPlayerAsync));
        Player(api.MapGet("/inbox/mail", ForwardPlayerAsync));
        Player(api.MapPost("/inbox/prompts/ack", ForwardPlayerAsync)).RateLimited(RateLimitOptions.Actions);
        Player(api.MapPost("/inbox/mail/read", ForwardPlayerAsync)).RateLimited(RateLimitOptions.Actions);
        Player(api.MapPost("/inbox/mail/delete", ForwardPlayerAsync)).RateLimited(RateLimitOptions.Actions);
        // Operators (ops-admin, checked by the Inbox): text-only mail and the redrive of parked facts.
        Admin(api.MapPost("/admin/inbox/mail", ForwardAdminAsync));
        Admin(api.MapPost("/admin/inbox/redrive", ForwardAdminAsync));
    }

    private static RouteHandlerBuilder Player(RouteHandlerBuilder builder) => builder.WithTags(PlayerRoute);

    private static RouteHandlerBuilder Admin(RouteHandlerBuilder builder) => builder.WithTags(AdminRoute);

    private static Task ForwardPlayerAsync(HttpContext context, IHttpForwarder forwarder, IHttpMessageHandlerFactory handlers,
        IOptions<InboxOptions> options, RpgMetrics metrics) => ForwardAsync(context, forwarder, handlers, options, metrics, PlayerRoute);

    private static Task ForwardAdminAsync(HttpContext context, IHttpForwarder forwarder, IHttpMessageHandlerFactory handlers,
        IOptions<InboxOptions> options, RpgMetrics metrics) => ForwardAsync(context, forwarder, handlers, options, metrics, AdminRoute);

    private static async Task ForwardAsync(HttpContext context, IHttpForwarder forwarder, IHttpMessageHandlerFactory handlers,
        IOptions<InboxOptions> options, RpgMetrics metrics, string route)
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
            // F9: the Inbox unreachable, refusing the connection or too slow. No prompts, a plain "Inbox"; tried at the next poll.
            context.Response.Clear();
            context.Response.Headers.RetryAfter = RetryAfterSeconds;
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Inbox unavailable",
                detail: "The inbox service is unavailable; try again shortly.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ServiceUnavailable }).ExecuteAsync(context);
        }

        metrics.ProxyRequest(route, context.Response.StatusCode);
    }
}
