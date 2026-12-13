using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Rpg.Client;
using Rpg.Client.Auth;
using Rpg.Client.Testing;
using Rpg.GameServerApi.Auth;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec player-auth 6.2: the real path against a real Keycloak with the committed realm files. The tests of this class run one
/// after another (one class), so pausing Keycloak or adding a key never overlaps another test.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class KeycloakAuthTests(StackFixture stack, KeycloakFixture keycloak) : IClassFixture<KeycloakFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _http = new();

    private async Task<ApiFactory> ApiAsync() =>
        new(await stack.NewDatabaseAsync(), stack.RedisConnectionString, stack.KafkaBootstrap, "Development",
            new Dictionary<string, string?>
            {
                ["Auth:Authority"] = keycloak.TestRealm,
                ["Auth:RequireHttpsMetadata"] = "false",
            }) { RealIdentityProvider = true };

    private TestAccounts Accounts() => new(_http, keycloak.TestRealm);

    private async Task<OidcClient> GameClientAsync(TimeSpan? timeout = null) =>
        new(_http, await OidcClient.DiscoverAsync(_http, keycloak.TestRealm, Ct), "rpg-game", timeout: timeout);

    private async Task<OidcClient> ToolsClientAsync(TimeSpan? timeout = null) =>
        new(_http, await OidcClient.DiscoverAsync(_http, keycloak.TestRealm, Ct), TestAccounts.ClientId, TestAccounts.DevSecret, timeout);

    /// <summary>A6, A8, A9: a test account's token passes the API's validation; its realm role opens admin endpoints.</summary>
    [Fact]
    public async Task TestAccountToken_IsAccepted_WithItsRoles()
    {
        await using var factory = await ApiAsync();
        var player = await Accounts().SignInAsync("kc-player", ct: Ct);
        var admin = await Accounts().SignInAsync("kc-admin", [PlayerAuth.OpsAdminRole], Ct);

        var claims = JwtPayload.Read(player.AccessToken);
        Assert.Equal(keycloak.TestRealm, claims["iss"]);
        Assert.True(Guid.TryParse(player.Subject, out _));
        Assert.Equal("kc-player", player.Username);

        var playerClient = new GameServerClient(factory.CreateClient(), player.AccessToken);
        await playerClient.GetCurrentRunAsync(Ct);
        // An admin endpoint of Runs' own (the economy admin is Economy's since spec economy-split PR 4, behind the proxy).
        Assert.Equal(HttpStatusCode.Forbidden, await AdminStatusAsync(factory, player.AccessToken));
        Assert.Equal(HttpStatusCode.OK, await AdminStatusAsync(factory, admin.AccessToken));
    }

    /// <summary>A later test sign-in without the role takes it away again (review fix 2026-12-04).</summary>
    [Fact]
    public async Task TestAccount_RolesFollowTheLatestRequest()
    {
        await using var factory = await ApiAsync();
        var admin = await Accounts().SignInAsync("kc-demoted", [PlayerAuth.OpsAdminRole], Ct);
        Assert.Equal(HttpStatusCode.OK, await AdminStatusAsync(factory, admin.AccessToken));

        var player = await Accounts().SignInAsync("kc-demoted", ct: Ct);

        Assert.Equal(HttpStatusCode.Forbidden, await AdminStatusAsync(factory, player.AccessToken));
    }

    /// <summary>Runs' own ops-admin read (spec economy-split F26), as a token's admin role sees it.</summary>
    private static async Task<HttpStatusCode> AdminStatusAsync(ApiFactory factory, string token)
    {
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await http.GetAsync("/api/v1/admin/runs/awaiting-final-fact", Ct);
        return response.StatusCode;
    }

    /// <summary>
    /// Spec economy-split E4, E11: the verifier's client credentials (client rpg-verifier, the committed test-realm secret) give
    /// a token with the runs-internal role that the API accepts on the internal step-input endpoint (404: authorised, no such
    /// run); a player's token is refused 403.
    /// </summary>
    [Fact]
    public async Task VerifierServiceToken_OpensTheInternalEndpoint_APlayersDoesNot()
    {
        await using var factory = await ApiAsync();
        using var tokenResponse = await _http.PostAsync(keycloak.TestRealm + "/protocol/openid-connect/token",
            new FormUrlEncodedContent([
                new("grant_type", "client_credentials"), new("client_id", "rpg-verifier"),
                new("client_secret", "rpg-verifier-secret-not-for-production"),
            ]), Ct);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var service = (string)(await tokenResponse.Content.ReadFromJsonAsync<JsonObject>(Ct))!["access_token"]!;
        var player = await Accounts().SignInAsync("kc-player", ct: Ct);
        var url = $"/internal/v1/runs/{Guid.NewGuid():D}/steps/0/0/input";

        using var client = factory.CreateClient();
        using var asService = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Authorization = new("Bearer", service) } };
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(asService, Ct)).StatusCode);
        using var asPlayer = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Authorization = new("Bearer", player.AccessToken) } };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(asPlayer, Ct)).StatusCode);   // no player holds runs-internal
        // The condition on player-auth A6: the real service token is no player on a player endpoint either.
        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => new GameServerClient(client, service).GetCurrentRunAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    /// <summary>A3: a token from another realm of the same Keycloak (here master's admin token) is not a player token.</summary>
    [Fact]
    public async Task OtherRealmsToken_IsRefused()
    {
        await using var factory = await ApiAsync();
        var client = new GameServerClient(factory.CreateClient(), await keycloak.AdminTokenAsync(_http, Ct));

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => client.GetCurrentRunAsync(Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    /// <summary>2.1, A5: the browser sign-in with PKCE and a loopback redirect on any port gives an offline refresh token.</summary>
    [Fact]
    public async Task BrowserSignIn_WithPkce_GivesAnOfflineToken()
    {
        await Accounts().SignInAsync("kc-browser", ct: Ct);   // creates the account
        var oidc = await GameClientAsync();
        using var pending = NativeSignIn.Begin(oidc, ["openid", "offline_access"]);
        var completing = pending.CompleteAsync(TimeSpan.FromMinutes(1), Ct);

        using var browser = new TestBrowser();
        await browser.OpenAsync(pending.AuthorizeUrl, pending.RedirectUri, Ct);
        await browser.SubmitAsync(new() { ["username"] = "kc-browser", ["password"] = TestAccounts.DevPassword },
            pending.RedirectUri, Ct);
        Assert.True(browser.ReachedCallback, browser.Page[..Math.Min(browser.Page.Length, 1500)]);

        var tokens = await completing;
        Assert.Equal("kc-browser", tokens.Username);
        Assert.Equal("Offline", JwtPayload.Read(tokens.RefreshToken).GetValueOrDefault("typ"));
        var refreshed = await oidc.RefreshAsync(tokens.RefreshToken, Ct);
        Assert.NotEqual(tokens.RefreshToken, refreshed.RefreshToken);   // rotation
    }

    /// <summary>A4, F5: one reuse of an old refresh token is allowed; the next is refused and ends the whole session.</summary>
    [Fact]
    public async Task RefreshReuse_SecondReuse_EndsTheSession()
    {
        await Accounts().SignInAsync("kc-reuse", ct: Ct);
        var oidc = await ToolsClientAsync();
        var first = await oidc.PasswordAsync("kc-reuse", TestAccounts.DevPassword, "openid offline_access", Ct);

        var second = await oidc.RefreshAsync(first.RefreshToken, Ct);
        var reused = await oidc.RefreshAsync(first.RefreshToken, Ct);   // the one allowed reuse

        var refused = await Assert.ThrowsAsync<AuthException>(() => oidc.RefreshAsync(first.RefreshToken, Ct));
        Assert.Equal(AuthFailure.SignInExpired, refused.Failure);
        Assert.Equal(AuthFailure.SignInExpired,
            (await Assert.ThrowsAsync<AuthException>(() => oidc.RefreshAsync(reused.RefreshToken, Ct))).Failure);
        Assert.Equal(AuthFailure.SignInExpired,
            (await Assert.ThrowsAsync<AuthException>(() => oidc.RefreshAsync(second.RefreshToken, Ct))).Failure);
    }

    /// <summary>2.4: sign-out's revoke makes the refresh token useless.</summary>
    [Fact]
    public async Task Revoke_EndsTheRefreshToken()
    {
        await Accounts().SignInAsync("kc-signout", ct: Ct);
        var oidc = await ToolsClientAsync();
        var tokens = await oidc.PasswordAsync("kc-signout", TestAccounts.DevPassword, "openid offline_access", Ct);

        Assert.True(await oidc.RevokeAsync(tokens.RefreshToken, Ct));

        Assert.Equal(AuthFailure.SignInExpired,
            (await Assert.ThrowsAsync<AuthException>(() => oidc.RefreshAsync(tokens.RefreshToken, Ct))).Failure);
    }

    /// <summary>A9: a new realm key (rotation) is picked up by the API without a restart; the old key's tokens still pass.</summary>
    [Fact]
    public async Task KeyRotation_IsPickedUpWithoutRestart()
    {
        await using var factory = await ApiAsync();
        var before = await Accounts().SignInAsync("kc-rotate", ct: Ct);
        await new GameServerClient(factory.CreateClient(), before.AccessToken).GetCurrentRunAsync(Ct);   // keys now cached

        var admin = await keycloak.AdminTokenAsync(_http, Ct);
        using (var realm = new HttpRequestMessage(HttpMethod.Get, keycloak.BaseUrl + "/admin/realms/rpg-test"))
        {
            realm.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
            using var read = await _http.SendAsync(realm, Ct);
            var realmId = (string)(await read.Content.ReadFromJsonAsync<JsonObject>(Ct))!["id"]!;
            using var add = new HttpRequestMessage(HttpMethod.Post, keycloak.BaseUrl + "/admin/realms/rpg-test/components")
            {
                Content = JsonContent.Create(new JsonObject
                {
                    ["name"] = "rotated-" + Guid.NewGuid().ToString("N")[..8],
                    ["providerId"] = "rsa-generated",
                    ["providerType"] = "org.keycloak.keys.KeyProvider",
                    ["parentId"] = realmId,
                    ["config"] = new JsonObject
                    {
                        ["priority"] = new JsonArray("1000"), ["algorithm"] = new JsonArray("RS256"),
                        ["active"] = new JsonArray("true"), ["enabled"] = new JsonArray("true"),
                    },
                }),
            };
            add.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
            using var added = await _http.SendAsync(add, Ct);
            Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        }

        var after = await Accounts().SignInAsync("kc-rotate", ct: Ct);
        Assert.NotEqual(Kid(before.AccessToken), Kid(after.AccessToken));

        // An unknown kid makes the API fetch the keys again (rate-limited by the handler), so allow a few seconds.
        var client = new GameServerClient(factory.CreateClient(), after.AccessToken);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            try
            {
                await client.GetCurrentRunAsync(Ct);
                break;
            }
            catch (GameServerApiException e) when (e.StatusCode == HttpStatusCode.Unauthorized && DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, Ct);
            }
        }

        await new GameServerClient(factory.CreateClient(), before.AccessToken).GetCurrentRunAsync(Ct);
    }

    /// <summary>F1: with Keycloak gone, signed-in players keep playing on their access token (keys cached); a refresh is
    /// "unreachable" (the stored token is kept), not "expired".</summary>
    [Fact]
    public async Task KeycloakDown_SignedInPlayersKeepPlaying_RefreshIsUnreachable()
    {
        await using var factory = await ApiAsync();
        await Accounts().SignInAsync("kc-outage", ct: Ct);
        var oidc = await ToolsClientAsync(TimeSpan.FromSeconds(2));
        var tokens = await oidc.PasswordAsync("kc-outage", TestAccounts.DevPassword, "openid offline_access", Ct);
        var client = new GameServerClient(factory.CreateClient(), tokens.AccessToken);
        await client.GetCurrentRunAsync(Ct);

        await keycloak.Container.PauseAsync(Ct);
        try
        {
            await client.GetCurrentRunAsync(Ct);
            Assert.Equal(AuthFailure.IdentityUnreachable,
                (await Assert.ThrowsAsync<AuthException>(() => oidc.RefreshAsync(tokens.RefreshToken, Ct))).Failure);
        }
        finally
        {
            await keycloak.Container.UnpauseAsync(CancellationToken.None);
        }

        await oidc.RefreshAsync(tokens.RefreshToken, Ct);   // back: the kept token still works
    }

    /// <summary>A1, A11 (user, 2026-12-05): the sign-in page's "Create new account" opens one page with username, email and
    /// password; it sends a verification mail, the account can't finish signing in until the link is followed, and then the
    /// game gets the new account's tokens with no further page (Keycloak 26.8 would otherwise ask the password only after the
    /// link: the realm's "always set password on register form", pinned in RealmFileTests).</summary>
    [Fact]
    public async Task Registration_NeedsTheMailedLink_ThenSignsIn()
    {
        var oidc = await GameClientAsync();
        using var pending = NativeSignIn.Begin(oidc, ["openid", "offline_access"]);
        var completing = pending.CompleteAsync(TimeSpan.FromMinutes(2), Ct);
        using var browser = new TestBrowser();
        await browser.OpenAsync(pending.AuthorizeUrl, pending.RedirectUri, Ct);
        Assert.Contains("Create new account", browser.Page);
        await browser.FollowAsync("login-actions/registration", pending.RedirectUri, Ct);
        Assert.Equal(["email", "password", "password-confirm", "username"], browser.Inputs().Keys.Order());
        await browser.SubmitAsync(new()
        {
            ["username"] = "kc-register", ["email"] = "kc-register@test.invalid",
            ["password"] = "Register-pw-1", ["password-confirm"] = "Register-pw-1",
        }, pending.RedirectUri, Ct);
        Assert.False(browser.ReachedCallback, "signed in before the email was verified");
        Assert.False(completing.IsCompleted);

        await browser.OpenAsync(await keycloak.MailLinkAsync(_http, "kc-register@test.invalid", "Verify email", Ct),
            pending.RedirectUri, Ct);
        Assert.True(browser.ReachedCallback, Shown(browser));   // straight back to the game: no "Update password" page
        Assert.Equal("kc-register", (await completing).Username);
        await (await ToolsClientAsync()).PasswordAsync("kc-register", "Register-pw-1", "openid", Ct);
    }

    /// <summary>A1, A11: Forgot password mails a reset link; the new password works, the old one no longer does.</summary>
    [Fact]
    public async Task PasswordReset_ByMail_ReplacesThePassword()
    {
        await Accounts().SignInAsync("kc-reset", ct: Ct);   // email kc-reset@test.invalid, verified
        var oidc = await GameClientAsync();
        using var pending = NativeSignIn.Begin(oidc, ["openid", "offline_access"]);
        var completing = pending.CompleteAsync(TimeSpan.FromMinutes(2), Ct);
        using var browser = new TestBrowser();
        await browser.OpenAsync(pending.AuthorizeUrl, pending.RedirectUri, Ct);
        await browser.FollowAsync("login-actions/reset-credentials", pending.RedirectUri, Ct);
        await browser.SubmitAsync(new() { ["username"] = "kc-reset" }, pending.RedirectUri, Ct);

        await browser.OpenAsync(await keycloak.MailLinkAsync(_http, "kc-reset@test.invalid", "Reset password", Ct),
            pending.RedirectUri, Ct);
        await ContinueAsync(browser, pending.RedirectUri, new() { ["password-new"] = "Reset-pw-2", ["password-confirm"] = "Reset-pw-2" });
        Assert.True(browser.ReachedCallback, Shown(browser));
        Assert.Equal("kc-reset", (await completing).Username);

        var tools = await ToolsClientAsync();
        await tools.PasswordAsync("kc-reset", "Reset-pw-2", "openid", Ct);
        await Assert.ThrowsAsync<AuthException>(() => tools.PasswordAsync("kc-reset", TestAccounts.DevPassword, "openid", Ct));
    }

    /// <summary>F7: an admin disabling the user ends its refresh token (the game then asks for a sign-in again).</summary>
    [Fact]
    public async Task DisabledUser_RefreshFails()
    {
        await Accounts().SignInAsync("kc-disabled", ct: Ct);
        var oidc = await ToolsClientAsync();
        var tokens = await oidc.PasswordAsync("kc-disabled", TestAccounts.DevPassword, "openid offline_access", Ct);

        using (var disable = await AdminAsync(HttpMethod.Put, $"users/{await UserIdAsync("kc-disabled")}",
                   JsonContent.Create(new { enabled = false })))
        {
            disable.EnsureSuccessStatusCode();
        }

        Assert.Equal(AuthFailure.SignInExpired,
            (await Assert.ThrowsAsync<AuthException>(() => oidc.RefreshAsync(tokens.RefreshToken, Ct))).Failure);
    }

    /// <summary>F10: repeated wrong passwords lock the account (Keycloak's brute-force detection, on in both realms); while
    /// locked, even the right password is refused.</summary>
    [Fact]
    public async Task BruteForce_LocksAccount()
    {
        await Accounts().SignInAsync("kc-brute", ct: Ct);
        var oidc = await ToolsClientAsync();
        var id = await UserIdAsync("kc-brute");
        int failureFactor;
        using (var realm = await AdminAsync(HttpMethod.Get, ""))
        {
            var settings = (await realm.Content.ReadFromJsonAsync<JsonObject>(Ct))!;
            Assert.True((bool)settings["bruteForceProtected"]!);
            failureFactor = (int)settings["failureFactor"]!;
        }

        var locked = false;
        for (var attempt = 0; attempt <= failureFactor && !locked; attempt++)
        {
            await Assert.ThrowsAsync<AuthException>(() => oidc.PasswordAsync("kc-brute", "wrong-password", "openid", Ct));
            using var status = await AdminAsync(HttpMethod.Get, $"attack-detection/brute-force/users/{id}");
            locked = (bool)(await status.Content.ReadFromJsonAsync<JsonObject>(Ct))!["disabled"]!;
        }

        Assert.True(locked, $"not locked after {failureFactor + 1} wrong passwords");
        await Assert.ThrowsAsync<AuthException>(() => oidc.PasswordAsync("kc-brute", TestAccounts.DevPassword, "openid", Ct));
    }

    /// <summary>After an action link (email verified, password reset): submits Keycloak's next form or follows its
    /// "proceed" link until the browser reaches the game's callback.</summary>
    private async Task ContinueAsync(TestBrowser browser, string redirectUri, Dictionary<string, string>? fields = null)
    {
        for (var step = 0; step < 4 && !browser.ReachedCallback; step++)
        {
            if (browser.HasForm)
            {
                await browser.SubmitAsync(fields ?? [], redirectUri, Ct);
            }
            else
            {
                await browser.FollowAsync("login-actions", redirectUri, Ct);
            }
        }
    }

    /// <summary>
    /// Spec keycloak-theme 6.2 (F1, F4): the sign-in, registration, reset and error pages render through the game's theme
    /// (the realm's name in the header, our stylesheet after the parent's, no template error), and the stylesheet and fonts
    /// it loads are served. Keycloak answers its error page with 400.
    /// </summary>
    [Fact]
    public async Task ThemedPages_LinkTheGamesStylesheet_AndItsFilesAreServed()
    {
        var oidc = await GameClientAsync();
        using var pending = NativeSignIn.Begin(oidc, ["openid"]);
        using var browser = new TestBrowser();
        var pages = new List<(string Name, string Html)>();
        await browser.OpenAsync(pending.AuthorizeUrl, pending.RedirectUri, Ct);
        pages.Add(("sign-in", browser.Page));
        await browser.FollowAsync("login-actions/registration", pending.RedirectUri, Ct);
        pages.Add(("registration", browser.Page));
        await browser.OpenAsync(pending.AuthorizeUrl, pending.RedirectUri, Ct);
        await browser.FollowAsync("login-actions/reset-credentials", pending.RedirectUri, Ct);
        pages.Add(("reset", browser.Page));
        using (var error = await _http.GetAsync(
                   $"{keycloak.TestRealm}/protocol/openid-connect/auth?client_id=no-such-client&response_type=code&scope=openid&redirect_uri=x", Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
            pages.Add(("error", await error.Content.ReadAsStringAsync(Ct)));
        }

        string? stylesheet = null;
        foreach (var (name, html) in pages)
        {
            var link = System.Text.RegularExpressions.Regex.Match(html, "href=\"(/resources/[^\"]+/login/rpg/css/rpg\\.css)\"");
            Assert.True(link.Success, $"the {name} page does not link rpg.css");
            var parent = html.IndexOf("/login/rpg/css/styles.css", StringComparison.Ordinal);
            Assert.True(parent >= 0 && parent < link.Index, $"the {name} page does not load the parent's stylesheet before ours");
            Assert.Contains(">rpgDemo<", html);
            Assert.DoesNotContain("FreeMarker", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("pf-v5-theme-dark", html);   // K7: darkMode=false
            stylesheet ??= link.Groups[1].Value;
        }

        Assert.NotNull(stylesheet);
        using var css = await _http.GetAsync(keycloak.BaseUrl + stylesheet, Ct);
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        Assert.Contains("ChakraPetch-Bold.ttf", await css.Content.ReadAsStringAsync(Ct));
        var resources = keycloak.BaseUrl + stylesheet[..stylesheet.LastIndexOf("/css/", StringComparison.Ordinal)];
        foreach (var file in new[] { "css/styles.css", "fonts/ChakraPetch-SemiBold.ttf", "fonts/ChakraPetch-Bold.ttf", "fonts/OFL.txt" })
        {
            using var served = await _http.GetAsync($"{resources}/{file}", Ct);
            Assert.True(served.StatusCode == HttpStatusCode.OK, $"{file}: {served.StatusCode}");
            Assert.True((await served.Content.ReadAsByteArrayAsync(Ct)).Length > 0, $"{file} is empty");
        }
    }

    /// <summary>Where the browser stopped, and the page's visible text (no head, no markup), for a failure message.</summary>
    private static string Shown(TestBrowser browser)
    {
        var body = browser.Page.IndexOf("<body", StringComparison.Ordinal) is var at and >= 0 ? browser.Page[at..] : browser.Page;
        body = System.Text.RegularExpressions.Regex.Replace(body, @"<script[\s\S]*?</script>|<[^>]+>", " ");
        body = System.Text.RegularExpressions.Regex.Replace(body, @"\s+", " ").Trim();
        return $"{browser.Url}: {body[..Math.Min(body.Length, 1500)]}";
    }

    private async Task<HttpResponseMessage> AdminAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, $"{keycloak.BaseUrl}/admin/realms/rpg-test/{path}".TrimEnd('/'))
        {
            Content = content,
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await keycloak.AdminTokenAsync(_http, Ct));
        return await _http.SendAsync(request, Ct);
    }

    private async Task<string> UserIdAsync(string username)
    {
        using var found = await AdminAsync(HttpMethod.Get, $"users?exact=true&username={username}");
        found.EnsureSuccessStatusCode();
        return (string)(await found.Content.ReadFromJsonAsync<JsonArray>(Ct))![0]!["id"]!;
    }

    private static string Kid(string jwt)
    {
        var header = jwt.Split('.')[0];
        var json = System.Text.Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(header));
        return (string)JsonNode.Parse(json)!["kid"]!;
    }
}
