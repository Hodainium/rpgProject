using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rpg.Hosting.Auth;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec player-auth A6 (economy-split PR 2, user 2026-12-06): <see cref="ServiceTokenGuard"/>, shared by every service. Only a
/// token issued to a player client (azp) is a player's; any other authenticated caller is refused 403 1304 outside
/// /internal/** (by path segments); an anonymous request passes on to the endpoint's own 401.
/// </summary>
public sealed class ServiceTokenGuardTests
{
    private static readonly AuthOptions Production = new() { Authority = "https://id.example/realms/rpg" };
    private static readonly AuthOptions TestRealm = new() { Authority = "http://127.0.0.1:8080/realms/rpg-test" };

    private static ClaimsPrincipal Token(string? client, params string[] roles)
    {
        var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString("D")) };
        if (client is not null)
        {
            claims.Add(new Claim(ServiceTokenGuard.AuthorizedPartyClaim, client));
        }

        claims.AddRange(roles.Select(r => new Claim("roles", r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static HttpContext Request(ClaimsPrincipal user, string path) =>
        new DefaultHttpContext { User = user, Request = { Path = path } };

    [Fact]
    public void PlayerClients_AreTheGame_AndInTheTestRealmTheDevTools()
    {
        Assert.Equal(["rpg-game"], Production.PlayerClients);
        Assert.Equal(["rpg-game", "rpg-dev-tools"], TestRealm.PlayerClients);
    }

    /// <summary>
    /// Spec live-dashboard L5: a service that lists a further client (Analytics: rpg-dashboard) takes its tokens; one that does
    /// not refuses them as any other client's.
    /// </summary>
    [Fact]
    public void AnExtraAllowedClient_IsTakenOnlyWhereListed()
    {
        var analytics = new AuthOptions { Authority = "https://id.example/realms/rpg", ExtraAllowedClients = ["rpg-dashboard"] };
        Assert.Equal(["rpg-game", "rpg-dashboard"], analytics.PlayerClients);
        Assert.False(ServiceTokenGuard.Refuses(Request(Token("rpg-dashboard", "analytics-reader"), "/api/v1/analytics/now"), analytics));
        Assert.True(ServiceTokenGuard.Refuses(Request(Token("rpg-dashboard", "analytics-reader"), "/api/v1/runs"), Production));
        Assert.True(ServiceTokenGuard.Refuses(Request(Token("rpg-verifier"), "/api/v1/analytics/now"), analytics));
    }

    [Theory]
    [InlineData("rpg-game", "/api/v1/runs/current", false)]
    [InlineData("rpg-verifier", "/api/v1/runs/current", true)]
    [InlineData("rpg-verifier", "/internal/v1/runs/x/steps/0/0/input", false)]   // the internal endpoint checks its role
    [InlineData("rpg-verifier", "/INTERNAL/v1/runs", false)]                      // segments ignore case, like routing
    [InlineData("rpg-verifier", "/internalx/v1", true)]                           // not under /internal
    [InlineData("rpg-dev-tools", "/api/v1/wallet", true)]                         // a test-realm client, not in production
    [InlineData("some-new-service", "/api/v1/analytics/live", true)]              // an allowlist: unknown clients are refused
    [InlineData(null, "/api/v1/wallet", true)]                                    // no azp: no player client
    public void Production_RefusesEveryTokenButThePlayerClients(string? client, string path, bool refused) =>
        Assert.Equal(refused, ServiceTokenGuard.Refuses(Request(Token(client), path), Production));

    [Fact]
    public void TheTestRealm_TakesItsTestAccounts_AndStillRefusesTheVerifier()
    {
        Assert.False(ServiceTokenGuard.Refuses(Request(Token("rpg-dev-tools"), "/api/v1/wallet"), TestRealm));
        Assert.True(ServiceTokenGuard.Refuses(Request(Token("rpg-verifier", "runs-internal", "ops-admin"), "/api/v1/wallet"), TestRealm));
    }

    [Fact]
    public void AnAnonymousRequest_PassesOn() =>
        Assert.False(ServiceTokenGuard.Refuses(Request(new ClaimsPrincipal(new ClaimsIdentity()), "/api/v1/wallet"), Production));

    [Fact]
    public async Task TheMiddleware_Answers403WithCode1304_AndNeverRunsTheEndpoint()
    {
        var services = new ServiceCollection().AddLogging().AddSingleton(Options.Create(Production)).BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseServiceTokenGuard();
        var reached = false;
        app.Run(_ => { reached = true; return Task.CompletedTask; });
        var pipeline = app.Build();

        var refused = Request(Token("rpg-verifier"), "/api/v1/runs");
        refused.RequestServices = services;
        refused.Response.Body = new MemoryStream();
        await pipeline(refused);
        Assert.False(reached);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.Response.StatusCode);
        refused.Response.Body.Position = 0;
        Assert.Contains("1304", await new StreamReader(refused.Response.Body).ReadToEndAsync(TestContext.Current.CancellationToken));

        var player = Request(Token("rpg-game"), "/api/v1/runs");
        player.RequestServices = services;
        await pipeline(player);
        Assert.True(reached);
    }
}
