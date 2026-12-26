using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Rpg.GameServerApi.Tests.Infrastructure;
using Testcontainers.Redis;

namespace Rpg.Gateway.Tests.Infrastructure;

/// <summary>Redis in Docker (the image of infra/docker-compose.yml). Docker is required: these tests fail, not skip, without it.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    public RedisContainer Redis { get; } = new RedisBuilder("redis:7-alpine").Build();

    public string ConnectionString => Redis.GetConnectionString() + ",abortConnect=false";

    public ValueTask InitializeAsync() => new(Redis.StartAsync());

    public ValueTask DisposeAsync() => Redis.DisposeAsync();
}

[CollectionDefinition(Name)]
public sealed class GatewayCollection : ICollectionFixture<RedisFixture>
{
    public const string Name = "gateway";
}

/// <summary>The four services the gateway fronts, as stand-ins (spec api-gateway 3.1's clusters).</summary>
public sealed class Upstreams : IAsyncDisposable
{
    public static readonly string[] Clusters = ["runs", "economy", "inbox", "challenges"];

    private Upstreams(IReadOnlyDictionary<string, StandIn> services) => Services = services;

    public IReadOnlyDictionary<string, StandIn> Services { get; }

    public StandIn Runs => Services["runs"];
    public StandIn Economy => Services["economy"];
    public StandIn Inbox => Services["inbox"];
    public StandIn Challenges => Services["challenges"];

    public static async Task<Upstreams> StartAsync()
    {
        var started = await Task.WhenAll(Clusters.Select(StandIn.StartAsync));
        return new Upstreams(started.ToDictionary(s => s.Name));
    }

    /// <summary>Every cluster's address, with the ones a test replaces (a closed port: down; a broken service).</summary>
    public Dictionary<string, string> Addresses(IReadOnlyDictionary<string, string>? replaced = null) =>
        Clusters.ToDictionary(c => c, c => replaced?.GetValueOrDefault(c) ?? Services[c].Address);

    public IEnumerable<Received> AllRequests => Services.Values.SelectMany(s => s.Requests);

    public async ValueTask DisposeAsync()
    {
        foreach (var service in Services.Values)
        {
            await service.DisposeAsync();
        }
    }
}

/// <summary>
/// Hosts the real gateway on Kestrel (a free loopback port: bodies stream, clients disconnect and limits apply as in a deployment)
/// with the upstream addresses and settings a test chooses. Environment "Testing": only appsettings.json (the shipped route table)
/// and these settings apply. Tokens are <see cref="TestTokens"/>' (the test key in place of the realm's JWKS).
/// </summary>
public sealed class GatewayFactory : WebApplicationFactory<Program>
{
    private readonly string _redis;
    private readonly IReadOnlyDictionary<string, string> _upstreams;
    private readonly IReadOnlyDictionary<string, string?> _settings;

    public GatewayFactory(string redis, IReadOnlyDictionary<string, string> upstreams, IReadOnlyDictionary<string, string?>? settings = null)
    {
        _redis = redis;
        _upstreams = upstreams;
        _settings = settings ?? new Dictionary<string, string?>();
        UseKestrel(FreePort());
    }

    /// <summary>Services a test adds or replaces (set before the first request).</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    /// <summary>A random salt per factory: "alice" is another player in every factory (rate-limit buckets and presence share Redis).</summary>
    public Guid PlayerSalt { get; } = Guid.NewGuid();

    public Guid PlayerIdFor(string name) => TestTokens.IdOf($"{PlayerSalt:N}|{name}");

    public string TokenFor(string name, string client = "rpg-game") =>
        TestTokens.Issue(name, client: client, playerId: PlayerIdFor(name)).AccessToken;

    /// <summary>A client of the gateway holding <paramref name="player"/>'s token (none for null).</summary>
    public HttpClient ClientFor(string? player)
    {
        var http = CreateClient();
        if (player is not null)
        {
            http.DefaultRequestHeaders.Authorization = new("Bearer", TokenFor(player));
        }

        return http;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(config =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Redis"] = _redis,
                ["Auth:Authority"] = TestTokens.Issuer,
                ["Monitors:Interval"] = "00:00:01",
            };
            foreach (var (cluster, address) in _upstreams)
            {
                values[$"ReverseProxy:Clusters:{cluster}:Destinations:main:Address"] = address;
            }

            foreach (var bucket in new[] { "actions", "runs", "floors", "reads" })
            {
                values[$"RateLimit:Buckets:{bucket}:Capacity"] = "100000";
                values[$"RateLimit:Buckets:{bucket}:RefillPerSecond"] = "100000";
            }

            foreach (var (key, value) in _settings)
            {
                values[key] = value;
            }

            config.AddInMemoryCollection(values);
        });
        // The configuration the realm's discovery document would give, with the test key: no metadata fetch.
        builder.ConfigureTestServices(services => services.PostConfigure<JwtBearerOptions>(
            JwtBearerDefaults.AuthenticationScheme, jwt =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                configuration.SigningKeys.Add(TestTokens.Key);
                jwt.Configuration = configuration;
                jwt.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            }));
        builder.ConfigureTestServices(services => TestServices?.Invoke(services));
    }

    /// <summary>A port that was free a moment ago: bind to port 0, read the port, release it.</summary>
    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>An address where nothing listens: a service that is down.</summary>
    public static string Down() => $"http://127.0.0.1:{FreePort()}";

    /// <summary>A Redis where nothing listens.</summary>
    public static string RedisDown() => $"127.0.0.1:{FreePort()},abortConnect=false";
}
