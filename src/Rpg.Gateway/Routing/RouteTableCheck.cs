using Rpg.Gateway.RateLimiting;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Rpg.Gateway.Routing;

/// <summary>
/// Spec api-gateway GW2: YARP's config filter over the route table, run when the table is first loaded (a bad table stops the gateway
/// from starting) and on every reload (a bad table is refused and the last good one kept). A route must lie under <c>/api/v1/</c>
/// behind a literal first segment, so <c>/internal/**</c> (another service's service-to-service paths, F24 of economy-split) and a
/// catch-all can never be routed; must carry its bounded <c>MetricRoute</c> label (section 5.1) and, when limited, a known bucket.
/// A cluster must name its destination (no default address: a deployment without one must not start) and its timeout (GW7).
/// </summary>
public sealed class RouteTableCheck : IProxyConfigFilter
{
    public const string ApiPrefix = "/api/v1/";
    public const string MetricRouteKey = "MetricRoute";

    public ValueTask<ClusterConfig> ConfigureClusterAsync(ClusterConfig cluster, CancellationToken cancel)
    {
        if (cluster.Destinations is not { Count: > 0 } destinations
            || destinations.Values.Any(d => !Uri.TryCreate(d.Address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
        {
            throw new InvalidOperationException(
                $"Gateway cluster '{cluster.ClusterId}': ReverseProxy:Clusters:{cluster.ClusterId}:Destinations needs an absolute http(s) Address.");
        }

        if (cluster.HttpRequest?.ActivityTimeout is not { } timeout || timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"Gateway cluster '{cluster.ClusterId}': HttpRequest:ActivityTimeout must be set and positive (spec api-gateway GW7).");
        }

        return ValueTask.FromResult(cluster);
    }

    public ValueTask<RouteConfig> ConfigureRouteAsync(RouteConfig route, ClusterConfig? cluster, CancellationToken cancel)
    {
        if (Problem(route, cluster) is { } problem)
        {
            throw new InvalidOperationException($"Gateway route '{route.RouteId}': {problem}");
        }

        return ValueTask.FromResult(route);
    }

    /// <summary>Why the route may not be served, or null.</summary>
    public static string? Problem(RouteConfig route, ClusterConfig? cluster)
    {
        var path = route.Match.Path;
        if (path is null || !path.StartsWith(ApiPrefix, StringComparison.OrdinalIgnoreCase)
            || path.Length == ApiPrefix.Length || path[ApiPrefix.Length] == '{')
        {
            return $"the path '{path}' is not under {ApiPrefix} behind a literal segment (spec api-gateway GW2: only player API paths are routed, never /internal/**).";
        }

        if (cluster is null)
        {
            return $"its cluster '{route.ClusterId}' does not exist.";
        }

        if (route.Metadata?.GetValueOrDefault(MetricRouteKey) is not { Length: > 0 })
        {
            return $"metadata {MetricRouteKey} is required (the bounded route label of rpg_proxy_requests_total).";
        }

        if (route.Metadata.GetValueOrDefault(RateLimitPipeline.BucketKey) is { } bucket && !RateLimitOptions.Known.Contains(bucket))
        {
            return $"metadata {RateLimitPipeline.BucketKey} '{bucket}' is not a bucket ({string.Join(", ", RateLimitOptions.Known)}).";
        }

        return null;
    }
}

/// <summary>
/// The upstream connections (spec api-gateway 3.1): YARP's defaults (no proxy, no redirects, no automatic decompression, no cookies,
/// <c>traceparent</c> forwarded) with the 3 s connect timeout the proxies in Runs used, so a service that does not answer the
/// connection is a 503 well before the cluster's activity timeout.
/// </summary>
public sealed class GatewayHttpClientFactory(ILogger<ForwarderHttpClientFactory> logger) : ForwarderHttpClientFactory(logger)
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    protected override void ConfigureHandler(ForwarderHttpClientContext context, SocketsHttpHandler handler)
    {
        base.ConfigureHandler(context, handler);
        handler.ConnectTimeout = ConnectTimeout;
    }
}
