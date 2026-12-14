using System.Net;
using System.Net.Http.Json;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec live-dashboard 6.2 (slice 7, PR 2), L3, L18: Analytics serves the built dashboard (a temporary <c>dist</c> with an
/// <c>index.html</c> and one hashed asset) and its anonymous <c>dashboard-config</c>; F14 (the fallback never answers an API path)
/// and F15 (no path, no site).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class DashboardSiteTests(StackFixture stack) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Index = "<!doctype html><html><head><script type=\"module\" src=\"/assets/index-abc123.js\"></script></head><body><div id=\"root\"></div></body></html>";
    private const string Asset = "console.log('dashboard');";

    private readonly string _dist = Directory.CreateTempSubdirectory("rpg-dashboard-dist-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dist, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Build(string index = Index)
    {
        Directory.CreateDirectory(Path.Combine(_dist, "assets"));
        File.WriteAllText(Path.Combine(_dist, "index.html"), index);
        File.WriteAllText(Path.Combine(_dist, "assets", "index-abc123.js"), Asset);
    }

    private async Task<AnalyticsFactory> NewAsync(string? path, IReadOnlyDictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Analytics:ConsumerEnabled"] = "false",
            ["Analytics:EconomyConsumerEnabled"] = "false",
            ["Analytics:ChallengesConsumerEnabled"] = "false",
            ["Analytics:DashboardPath"] = path,
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        return await AnalyticsFactory.CreateAsync(stack, settings: settings, kafkaTopics: false);
    }

    private async Task<AnalyticsFactory> SiteAsync(IReadOnlyDictionary<string, string?>? extra = null)
    {
        Build();
        return await NewAsync(_dist, extra);
    }

    /// <summary>L3: the page is anonymous and carries its policy: scripts from its own origin, connections to it and Keycloak.</summary>
    [Fact]
    public async Task Index_is_served_anonymously_with_csp()
    {
        await using var factory = await SiteAsync();
        using var http = factory.CreateClient();
        var response = await http.GetAsync("/", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Index, await response.Content.ReadAsStringAsync(Ct));
        var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("script-src 'self';", csp);
        Assert.Contains($"connect-src 'self' {new Uri(TestTokens.Issuer).GetLeftPart(UriPartial.Authority)};", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.DoesNotContain("unsafe-eval", csp);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));

        // The file itself, asked by name, is the same page with the same headers.
        var named = await http.GetAsync("/index.html", Ct);
        Assert.Equal(HttpStatusCode.OK, named.StatusCode);
        Assert.Equal(csp, Assert.Single(named.Headers.GetValues("Content-Security-Policy")));
    }

    /// <summary>L3: a page path of the app (no file extension) is the app's: index.html answers it.</summary>
    [Fact]
    public async Task Page_path_falls_back_to_index()
    {
        await using var factory = await SiteAsync();
        using var http = factory.CreateClient();
        foreach (var path in new[] { "/players", "/economy/cards", "/callback?code=x&state=y" })
        {
            var response = await http.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(Index, await response.Content.ReadAsStringAsync(Ct));
            Assert.True(response.Headers.Contains("Content-Security-Policy"), path);
        }

        // A missing file is a 404, never the page (a wrong asset name must not run index.html as a script).
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/assets/missing-000.js", Ct)).StatusCode);
    }

    [Fact]
    public async Task Asset_is_served_with_its_type()
    {
        await using var factory = await SiteAsync();
        using var http = factory.CreateClient();
        var response = await http.GetAsync("/assets/index-abc123.js", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Asset, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    /// <summary>Hashed assets are cached for good; the page is revalidated, so a new build is picked up at the next load.</summary>
    [Fact]
    public async Task Index_is_no_cache_and_assets_immutable()
    {
        await using var factory = await SiteAsync();
        using var http = factory.CreateClient();

        var page = await http.GetAsync("/players", Ct);
        Assert.True(page.Headers.CacheControl?.NoCache);
        var asset = await http.GetAsync("/assets/index-abc123.js", Ct);
        Assert.Equal(TimeSpan.FromDays(365), asset.Headers.CacheControl?.MaxAge);
        Assert.True(asset.Headers.CacheControl?.Public);
        Assert.Contains(asset.Headers.CacheControl!.Extensions, e => e.Name == "immutable");
    }

    /// <summary>F14: an unknown path under /api/ (or /health/) is a 404 problem answer, never index.html.</summary>
    [Fact]
    public async Task Unknown_api_path_is_404_not_index()
    {
        await using var factory = await SiteAsync();
        using var http = factory.CreateClient();
        foreach (var path in new[] { "/api/v2/nothing", "/api/v1/analytics/leaderboards/fewest-moves/extra", "/api", "/health/nothing" })
        {
            var response = await http.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.DoesNotContain("<div id=\"root\">", await response.Content.ReadAsStringAsync(Ct));
        }

        // A mapped API route keeps its own answer: a POST is not caught by the GET-only fallback.
        using var reader = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await reader.PostAsync("/api/v1/analytics/now", null, Ct)).StatusCode);
    }

    /// <summary>L3: the files are anonymous, the API is not.</summary>
    [Fact]
    public async Task Api_still_needs_a_token_when_site_is_on()
    {
        await using var factory = await SiteAsync();
        using var http = factory.CreateClient();
        foreach (var path in new[] { "/api/v1/analytics/now", "/api/v1/analytics/feed", "/api/v1/analytics/characters", "/api/v1/analytics/flags" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(path, Ct)).StatusCode);
        }

        using var player = factory.ClientWith();   // signed in, no role
        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/v1/analytics/now", Ct)).StatusCode);
    }

    /// <summary>F15: no path, or a path that is not a folder: no files, no fallback, no dashboard-config; the API as before.</summary>
    [Fact]
    public async Task No_dashboard_path_serves_no_site()
    {
        Build();
        foreach (var path in new[] { null, "", Path.Combine(_dist, "not-built") })
        {
            await using var factory = await NewAsync(path);
            using var http = factory.CreateClient();
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/players", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/analytics/now", Ct)).StatusCode);
        }
    }

    /// <summary>L18: a rebuild replaces the files under a running host; the next request serves the new ones.</summary>
    [Fact]
    public async Task Rebuilt_site_is_served_without_restart()
    {
        await using var factory = await SiteAsync();
        using var http = factory.CreateClient();
        Assert.Equal(Index, await http.GetStringAsync("/", Ct));

        const string rebuilt = "<!doctype html><html><head><script type=\"module\" src=\"/assets/index-def456.js\"></script></head><body>v2</body></html>";
        File.WriteAllText(Path.Combine(_dist, "assets", "index-def456.js"), "console.log('v2');");
        File.WriteAllText(Path.Combine(_dist, "index.html"), rebuilt);
        File.Delete(Path.Combine(_dist, "assets", "index-abc123.js"));

        Assert.Equal(rebuilt, await http.GetStringAsync("/", Ct));
        Assert.Equal(rebuilt, await http.GetStringAsync("/leaderboards", Ct));
        Assert.Equal("console.log('v2');", await http.GetStringAsync("/assets/index-def456.js", Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/assets/index-abc123.js", Ct)).StatusCode);
    }

    /// <summary>L18: anonymous (the page needs it before it can sign in), from configuration; the realm defaults to Auth:Authority.</summary>
    [Fact]
    public async Task Dashboard_config_is_anonymous_and_from_configuration()
    {
        await using (var factory = await SiteAsync())
        {
            using var http = factory.CreateClient();
            var config = await http.GetFromJsonAsync<DashboardConfig>(DashboardSite.ConfigPath, RpgJson.Options, Ct);
            Assert.Equal(new DashboardConfig(TestTokens.Issuer.TrimEnd('/'), "rpg-dashboard", "http://127.0.0.1:3000/d/rpg-overview"), config);
        }

        await using (var factory = await SiteAsync(new Dictionary<string, string?>
                     {
                         ["Analytics:Dashboard:Authority"] = "http://keycloak.example:8080/realms/rpg/",
                         ["Analytics:Dashboard:ClientId"] = "other-dashboard",
                         ["Analytics:Dashboard:GrafanaUrl"] = "",
                     }))
        {
            using var http = factory.CreateClient();
            var config = await http.GetFromJsonAsync<DashboardConfig>(DashboardSite.ConfigPath, RpgJson.Options, Ct);
            Assert.Equal(new DashboardConfig("http://keycloak.example:8080/realms/rpg", "other-dashboard", null), config);
            // The page's policy follows the configured realm.
            var page = await http.GetAsync("/", Ct);
            Assert.Contains("connect-src 'self' http://keycloak.example:8080;", Assert.Single(page.Headers.GetValues("Content-Security-Policy")));
        }
    }

    /// <summary>The Grafana link lands in an href: anything but an absolute http(s) URL is refused at start.</summary>
    [Fact]
    public async Task Dashboard_config_refuses_a_link_that_is_not_http()
    {
        await using var factory = await SiteAsync(new Dictionary<string, string?> { ["Analytics:Dashboard:GrafanaUrl"] = "javascript:alert(1)" });
        Assert.ThrowsAny<Exception>(() => factory.CreateClient());
    }

    /// <summary>3.2: dashboard-config exists only with a site; without one the path is an (unknown) area as before.</summary>
    [Fact]
    public async Task No_dashboard_config_without_dashboard_path()
    {
        await using var factory = await NewAsync(null);
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(DashboardSite.ConfigPath, Ct)).StatusCode);
        using var reader = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync(DashboardSite.ConfigPath, Ct)).StatusCode);
    }
}
