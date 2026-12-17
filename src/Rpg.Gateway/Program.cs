using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Rpg.Contracts.Auth;
using Rpg.Contracts.Serialization;
using Rpg.Gateway.Health;
using Rpg.Gateway.Infrastructure;
using Rpg.Gateway.Observability;
using Rpg.Gateway.Presence;
using Rpg.Gateway.RateLimiting;
using Rpg.Gateway.Routing;
using Rpg.Gateway.Unavailable;
using Rpg.Hosting.Telemetry;
using Yarp.ReverseProxy.Forwarder;

// Spec api-gateway (slice 7b4): the thin edge on :5000 in front of Runs (:5600), Economy (:5400), the Inbox (:5500) and Challenges
// (:5300). It routes by a table in configuration (GW2), refuses a missing, bad or service token before forwarding (GW3), takes each
// player's rate-limit token (GW4), caps the body (GW5), keeps presence (GW6) and answers for a service that cannot be reached, is
// slow or fails (GW7). It never retries, caches or aggregates (GW8). Every service still validates the token itself. Nothing here
// connects during startup: the gateway starts while Redis and every service are down.
var builder = WebApplication.CreateBuilder(args);
var buildInfo = new BuildInfo();

builder.Services.AddSingleton(buildInfo);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.ConfigureHttpJsonOptions(o => RpgJson.Apply(o.SerializerOptions));
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);

builder.Services.AddOptions<GatewayOptions>().BindConfiguration(GatewayOptions.Section)
    .Validate(o => o.MaxRequestBodyBytes > 0 && o.RetryAfterSeconds >= 1,
        "Gateway: MaxRequestBodyBytes positive and RetryAfterSeconds at least 1.")
    .ValidateOnStart();
// GW5: Kestrel's own limit is the same cap, so a streamed body past it fails as it is read (by Content-Length it is refused first).
builder.WebHost.ConfigureKestrel((context, kestrel) => kestrel.Limits.MaxRequestBodySize =
    context.Configuration.GetValue<long?>($"{GatewayOptions.Section}:{nameof(GatewayOptions.MaxRequestBodyBytes)}")
    ?? new GatewayOptions().MaxRequestBodyBytes);

builder.Services.AddSingleton<RedisConnection>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RedisConnection>());
builder.Services.AddSingleton<GatewayMetrics>();

// GW3: the same realm settings and checks as every service (spec player-auth); the gateway checks no role.
builder.Services.AddSingleton<IAuthMetrics>(sp => sp.GetRequiredService<GatewayMetrics>());
builder.Services.AddPlayerAuth();

// GW4, GW6: moved from Runs with their keys, defaults and settings.
builder.Services.AddOptions<RateLimitOptions>().BindConfiguration(RateLimitOptions.Section);
builder.Services.AddSingleton<RateLimiter>();
builder.Services.AddOptions<MonitorOptions>().BindConfiguration(MonitorOptions.Section);
builder.Services.AddSingleton<PresenceTracker>();
builder.Services.AddHostedService<PresenceMonitor>();

// GW2: YARP's full proxy over the route table in configuration, checked when it loads (RouteTableCheck).
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddConfigFilter<RouteTableCheck>();
builder.Services.AddSingleton<IForwarderHttpClientFactory, GatewayHttpClientFactory>();

// GW10: Redis only degrades; no upstream is part of readiness.
string[] ready = [GatewayHealth.ReadyTag];
builder.Services.AddHealthChecks()
    .AddCheck<RedisHealthCheck>("redis", HealthStatus.Degraded, ready, TimeSpan.FromSeconds(1));
builder.Services.Configure<HealthCheckPublisherOptions>(o =>
{
    o.Delay = TimeSpan.FromSeconds(2);
    o.Period = TimeSpan.FromSeconds(10);
});
builder.Services.AddSingleton<IHealthCheckPublisher, DependencyHealthPublisher>();

// Spec observability, api-gateway 5: the shared setup; the gateway's span is the root of every player request, and YARP forwards
// traceparent to the service (HttpClient instrumentation: the upstream call's span and latency).
builder.AddRpgTelemetry(BuildInfo.ServiceName,
    metrics => metrics
        .AddHttpClientInstrumentation()
        .AddMeter(GatewayMetrics.MeterName),
    tracing => tracing
        .AddHttpClientInstrumentation()
        .AddRedisInstrumentation()
        .ConfigureRedisInstrumentation((sp, instrumentation) =>
            sp.GetRequiredService<RedisConnection>().WhenConnected(m => instrumentation.AddConnection(m))),
    serviceVersion: buildInfo.Version);

var app = builder.Build();
app.Services.GetRequiredService<GatewayMetrics>();   // the instruments exist before the first scrape
// Spec api-gateway D6: every cluster's 503/504/502 series at 0 before its first failure. Once the host has started: OpenTelemetry's
// meter listener starts with it, and a measurement taken before that is dropped.
app.Lifetime.ApplicationStarted.Register(app.Services.PrecreateUnavailableSeries);

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseBodyCap();   // GW5: before routing, so an absurd body is refused before anything else
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();   // GW3: no or bad token → 401 before forwarding (the proxied routes require it)
// D3: the shared guard counts nothing; the gateway counts what it is about to refuse (the guard's own test, so the two agree).
var authOptions = app.Services.GetRequiredService<IOptions<AuthOptions>>();
app.Use((context, next) =>
{
    if (ServiceTokenGuard.Refuses(context, authOptions.Value))
    {
        context.RequestServices.GetRequiredService<GatewayMetrics>().AuthForbidden("player");
    }

    return next(context);
});
app.UseServiceTokenGuard();   // GW3: a service account's token → 403 (spec player-auth A6)
app.UsePresence();   // GW6: every authenticated request routed, whatever the service

app.MapGatewayHealth();
app.MapPrometheusScrapingEndpoint().DisableHttpMetrics();

// GW3: the gateway owns the auth settings, so it answers the game's sign-in configuration (spec player-auth A10; was Runs').
app.MapGet("/api/v1/auth/config", (IOptions<AuthOptions> options) =>
{
    var auth = options.Value;
    return new AuthConfigResponse(auth.Issuer, auth.ClientId, AuthOptions.Scopes);
});
app.MapPresenceEndpoints();

app.MapReverseProxy(proxy =>
{
    // F13: a service's own answer is passed through as it is, so status code pages never add a body to it.
    proxy.Use((context, next) =>
    {
        if (context.Features.Get<IStatusCodePagesFeature>() is { } pages)
        {
            pages.Enabled = false;
        }

        return next();
    });
    proxy.UseRateLimits();   // GW4: before forwarding, so a refused request's body is never sent on
    proxy.UseGatewayAnswers();   // GW7, the route's request count, and GW5's streamed 413
    proxy.UseLoadBalancing();
}).RequireAuthorization();   // every route needs a player; a route marks itself anonymous (runs-info)

app.Run();

/// <summary>Entry point; public so WebApplicationFactory can host it in tests.</summary>
public partial class Program;
