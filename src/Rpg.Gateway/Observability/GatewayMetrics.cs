using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Rpg.Gateway.Observability;

/// <summary>The running build (<c>rpg_build_info</c>).</summary>
public sealed class BuildInfo
{
    public const string ServiceName = "rpg-gateway";

    /// <summary>Assembly informational version, e.g. "0.1.0+f81f7ac..." (the SDK appends the git commit).</summary>
    public string Version { get; } =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";
}

/// <summary>
/// Spec api-gateway 5.1: the gateway's own instruments (meter <c>Rpg.Gateway</c>, job <c>rpg-gateway</c>). The proxy, rate-limit,
/// cache-error and presence instruments keep the names they had in Runs, so a dashboard only changes its job. Labels are small
/// fixed sets: a route's <c>MetricRoute</c>, a cluster id, a bucket, a <c>ForwarderError</c> name; never a path with an id in it.
/// </summary>
public sealed class GatewayMetrics : IAuthMetrics
{
    public const string MeterName = "Rpg.Gateway";

    private readonly ConcurrentDictionary<string, HealthStatus> _dependencyHealth = new();
    private readonly Counter<long> _proxyRequests;
    private readonly Counter<long> _proxyUnavailable;
    private readonly Counter<long> _rateLimited;
    private readonly Counter<long> _authRejected;
    private readonly Counter<long> _authForbidden;
    private readonly Counter<long> _cacheErrors;
    private long _playersOnline = -1;
    private long _playersInBattle = -1;

    public GatewayMetrics(IMeterFactory meterFactory, BuildInfo build)
    {
        var meter = meterFactory.Create(MeterName);

        meter.CreateObservableGauge("rpg.build_info",
            () => new Measurement<int>(1,
                new KeyValuePair<string, object?>("service", BuildInfo.ServiceName),
                new KeyValuePair<string, object?>("version", build.Version)),
            description: "Always 1; labels identify the running build.");
        meter.CreateObservableGauge("rpg.dependency_health",
            () => _dependencyHealth.Select(kv => new Measurement<double>(
                kv.Value switch
                {
                    HealthStatus.Healthy => 1.0,
                    HealthStatus.Degraded => 0.5,
                    _ => 0.0,
                },
                new KeyValuePair<string, object?>("dependency", kv.Key))),
            description: "1 healthy, 0.5 degraded, 0 unhealthy. Updated by the health-check publisher.");

        _proxyRequests = meter.CreateCounter<long>("rpg.proxy_requests",
            description: "Requests the gateway forwarded, by route (a route's MetricRoute) and status class (2xx | 4xx | 5xx).");
        _proxyUnavailable = meter.CreateCounter<long>("rpg.proxy_unavailable",
            description: "Answers the gateway made itself for a service: 503 not reached, 504 no answer in time, 502 broken; by cluster, status and YARP's error.");
        _rateLimited = meter.CreateCounter<long>("rpg.rate_limited", description: "Requests refused with 429 by bucket.");
        _authRejected = meter.CreateCounter<long>("rpg.auth_rejected",
            description: "Requests refused 401 by reason (missing, expired, bad_signature, bad_issuer, bad_audience, bad_algorithm, keys_unavailable, other).");
        _authForbidden = meter.CreateCounter<long>("rpg.auth_forbidden",
            description: "Requests refused 403 by the role they lacked (the gateway's only one: player, a service account's token, 1304).");
        _cacheErrors = meter.CreateCounter<long>("rpg.cache_errors",
            description: "Redis operations that failed and were skipped (ratelimit: the request passed; zadd: presence not stored).");
        meter.CreateObservableGauge("rpg.players_online",
            () => Interlocked.Read(ref _playersOnline) is var count and >= 0
                ? [new Measurement<long>(count)]
                : Array.Empty<Measurement<long>>(),
            description: "Players seen in the last 5 minutes (presence:online).");
        meter.CreateObservableGauge("rpg.players_in_battle",
            () => Interlocked.Read(ref _playersInBattle) is var count and >= 0
                ? [new Measurement<long>(count)]
                : Array.Empty<Measurement<long>>(),
            description: "Players whose heartbeat said Battle in the last 2 minutes (a client hint).");
    }

    /// <summary>route: a route's <c>MetricRoute</c> metadata (spec 3.1), never a path.</summary>
    public void ProxyRequest(string route, int status) => _proxyRequests.Add(1, new KeyValuePair<string, object?>("route", route),
        new KeyValuePair<string, object?>("status_class", $"{status / 100}xx"));

    /// <summary>cluster: a cluster id; status: 503 | 504 | 502; error: a <c>ForwarderError</c> name in snake case.</summary>
    public void ProxyUnavailable(string cluster, int status, string error) => _proxyUnavailable.Add(1,
        new KeyValuePair<string, object?>("cluster", cluster), new KeyValuePair<string, object?>("status", status.ToString()),
        new KeyValuePair<string, object?>("error", error));

    /// <summary>bucket: actions | runs | floors.</summary>
    public void RateLimited(string bucket) => _rateLimited.Add(1, new KeyValuePair<string, object?>("bucket", bucket));

    /// <summary>Spec player-auth 5: a request refused 401 (through the shared <see cref="IAuthMetrics"/>).</summary>
    public void AuthRejected(string reason) => _authRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>
    /// Spec api-gateway D3: a request refused 403 at the edge. role: the role it lacked; at the gateway only <c>player</c> (a service
    /// account's token, which never belongs at the edge: a misconfigured service or a client secret used from outside).
    /// </summary>
    public void AuthForbidden(string role) => _authForbidden.Add(1, new KeyValuePair<string, object?>("role", role));

    /// <summary>operation: ratelimit | zadd.</summary>
    public void CacheError(string operation) =>
        _cacheErrors.Add(1, new KeyValuePair<string, object?>("operation", operation));

    /// <summary>Set by <c>PresenceMonitor</c>; kept (stale, not zero) while Redis is down.</summary>
    public void SetPresence(long online, long inBattle)
    {
        Interlocked.Exchange(ref _playersOnline, online);
        Interlocked.Exchange(ref _playersInBattle, inBattle);
    }

    public void SetDependencyHealth(string dependency, HealthStatus status) => _dependencyHealth[dependency] = status;
}

/// <summary>Feeds every health-check result into <see cref="GatewayMetrics"/>.</summary>
public sealed class DependencyHealthPublisher(GatewayMetrics metrics) : IHealthCheckPublisher
{
    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        foreach (var (name, entry) in report.Entries)
        {
            metrics.SetDependencyHealth(name, entry.Status);
        }

        return Task.CompletedTask;
    }
}
