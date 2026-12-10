using System.Diagnostics;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.RateLimiting;
using Yarp.ReverseProxy.Forwarder;

namespace Rpg.GameServerApi.Economy;

/// <summary>
/// Spec economy-split E2: the game reaches Economy through the API. Every economy path the game and the admin tools use is an
/// endpoint here that forwards the request unchanged (method, path, query, body, the player's bearer token) to the Economy service
/// with YARP's forwarder; Economy validates the token itself. Mapped endpoint by endpoint, so the API keeps its per-player rate
/// limits (the same buckets as before the split), its upload gate and its authentication, and so nothing else is ever forwarded:
/// <c>/internal/**</c> is not routed (F24). Economy unreachable → 503 <c>errorCode</c> 1501 with a Retry-After, on these paths only;
/// whatever Economy answers (its own 503 1501 included) is passed through as it is.
/// </summary>
public static class EconomyProxy
{
    public const string RetryAfterSeconds = "5";

    /// <summary>The <c>route</c> label of <c>rpg_proxy_requests_total</c>: one value, never a path with an id in it.</summary>
    private const string Route = "economy";

    public static IServiceCollection AddEconomyLink(this IServiceCollection services)
    {
        services.AddOptions<EconomyOptions>().BindConfiguration(EconomyOptions.Section)
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) && o.Timeout > TimeSpan.Zero
                           && o.ProxyTimeout > TimeSpan.Zero && o.RunWriteTimeout > TimeSpan.Zero && o.BreakerFailures >= 1 && o.BreakerOpenFor > TimeSpan.Zero
                           && (string.IsNullOrWhiteSpace(o.TokenEndpoint) || Uri.TryCreate(o.TokenEndpoint, UriKind.Absolute, out _)),
                "Economy: BaseUrl required (an absolute URL), TokenEndpoint empty or absolute, Timeout, ProxyTimeout, RunWriteTimeout and BreakerOpenFor positive, BreakerFailures at least 1.")
            // Review round 3: a deployment without a token would send Economy unauthenticated calls, each a 401 read as an outage.
            .Validate<IHostEnvironment>((o, environment) => !(environment.IsProduction() || environment.IsStaging())
                                                            || (!string.IsNullOrWhiteSpace(o.TokenEndpoint) && !string.IsNullOrWhiteSpace(o.ClientSecret)),
                "Economy: TokenEndpoint and ClientSecret are required in Production and Staging (the rpg-runs client's credentials).")
            .ValidateOnStart();
        services.AddHttpForwarder();
        services.AddHttpClient(ClientCredentialsTokens.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        // One named handler for both the internal calls and the proxy (a test replaces its primary handler with a stand-in Economy).
        services.AddHttpClient(EconomyClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.None,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(3),
                // The trace continues into Economy (spec economy-split 5: traceparent on every hop).
                ActivityHeadersPropagator = new ReverseProxyPropagator(DistributedContextPropagator.Current),
            });
        services.AddSingleton<EconomyTokens>();
        services.AddSingleton<EconomyBreaker>();
        services.AddSingleton<EconomyClient>();
        return services;
    }

    public static void MapEconomyProxy(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization();
        // Spec card-collection, pack-shop, account-session: the account's cards, packs and session (the buckets they had in the API).
        Forward(api.MapGet("/wallet", ForwardAsync));
        Forward(api.MapGet("/cards/catalog", ForwardAsync));
        Forward(api.MapGet("/cards/collection", ForwardAsync));
        Forward(api.MapGet("/packs", ForwardAsync));
        Forward(api.MapPost("/account/session", ForwardAsync)).RateLimited(RateLimitOptions.Actions);
        Forward(api.MapPost("/packs/refunds", ForwardAsync)).RateLimited(RateLimitOptions.Actions);
        Forward(api.MapPost("/packs/{packId}/buy", ForwardAsync)).RateLimited(RateLimitOptions.Actions);
        Forward(api.MapPost("/packs/{packId}/open", ForwardAsync)).RateLimited(RateLimitOptions.Actions);
        Forward(api.MapPost("/cards/{cardId}/dust", ForwardAsync)).RateLimited(RateLimitOptions.Actions);
        Forward(api.MapPost("/cards/{cardId}/craft", ForwardAsync)).RateLimited(RateLimitOptions.Actions);
        Forward(api.MapPost("/economy/gifts/claim", ForwardAsync)).RateLimited(RateLimitOptions.Actions);   // spec player-inbox 2.3
        // The economy admin (roles checked by Economy): reward rules and cycles, pack types, card rates, the payout and outbox redrives and the
        // Development-only gem grant (Economy maps it only in Development; elsewhere it answers 404 through here).
        Forward(api.MapMethods("/admin/reward-rules", ["GET", "PUT"], ForwardAsync));
        Forward(api.MapPost("/admin/reward-cycles/reset", ForwardAsync));
        Forward(api.MapMethods("/admin/pack-types", ["GET", "PUT"], ForwardAsync));
        Forward(api.MapMethods("/admin/card-rates", ["GET", "PUT"], ForwardAsync));
        Forward(api.MapPost("/admin/economy-runs/redrive", ForwardAsync));
        Forward(api.MapPost("/admin/economy-grants/redrive", ForwardAsync));   // spec challenges 2.6
        Forward(api.MapPost("/admin/economy-outbox/redrive", ForwardAsync));   // spec economy-split PR 5
        Forward(api.MapPost("/admin/gems/grant", ForwardAsync));
        Forward(api.MapPost("/admin/economy/gifts", ForwardAsync));   // spec player-inbox 2.2
    }

    private static RouteHandlerBuilder Forward(RouteHandlerBuilder builder) => builder.WithTags(Route);

    private static async Task ForwardAsync(HttpContext context, IHttpForwarder forwarder, IHttpMessageHandlerFactory handlers,
        IOptions<EconomyOptions> options, RpgMetrics metrics)
    {
        using var invoker = new HttpMessageInvoker(handlers.CreateHandler(EconomyClient.HttpClientName), disposeHandler: false);
        var error = await forwarder.SendAsync(context, options.Value.BaseUrl.TrimEnd('/') + "/", invoker,
            new ForwarderRequestConfig { ActivityTimeout = options.Value.ProxyTimeout }, HttpTransformer.Default);
        if (context.RequestAborted.IsCancellationRequested || error is ForwarderError.RequestCanceled or ForwarderError.RequestBodyCanceled)
        {
            return;   // the player went away (review): nothing to answer, and no outage to count
        }

        if (error != ForwarderError.None && !context.Response.HasStarted)
        {
            // Economy unreachable, refusing the connection or too slow (E2, E9): the game's existing unavailable path.
            context.Response.Clear();
            context.Response.Headers.RetryAfter = RetryAfterSeconds;
            await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Economy unavailable",
                detail: "The economy service is unavailable; try again shortly.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ServiceUnavailable }).ExecuteAsync(context);
        }

        metrics.ProxyRequest(Route, context.Response.StatusCode);
    }
}
