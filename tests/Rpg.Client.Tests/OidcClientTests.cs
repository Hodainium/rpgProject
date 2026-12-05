using System.Net;
using Rpg.Client.Auth;
using Rpg.Client.Testing;

namespace Rpg.Client.Tests;

/// <summary>Spec player-auth 2.3, 3.6: PKCE and how the token endpoint's answers map to failures.</summary>
public sealed class OidcClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Pkce_MatchesRfc7636AppendixB()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", Pkce.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    [Fact]
    public void Pkce_VerifierIs43UnpaddedUrlSafeCharacters_AndFresh()
    {
        var verifier = Pkce.NewVerifier();
        Assert.Equal(43, verifier.Length);
        Assert.DoesNotContain('=', verifier);
        Assert.DoesNotContain('+', verifier);
        Assert.DoesNotContain('/', verifier);
        Assert.NotEqual(verifier, Pkce.NewVerifier());
    }

    [Fact]
    public async Task Refresh_ReadsTheNewTokensAndWhoTheyBelongTo()
    {
        var idp = new FakeIdentity { Answer = (_, _) => Task.FromResult(FakeIdentity.Tokens("rt-2")) };

        var tokens = await idp.Client().RefreshAsync("rt-1", Ct);

        Assert.Equal("rt-2", tokens.RefreshToken);
        Assert.Equal("alice", tokens.Username);
        Assert.Equal("11111111-2222-3333-4444-555555555555", tokens.Subject);
        Assert.Equal("refresh_token", idp.Requests[0]["grant_type"]);
        Assert.Equal("rt-1", idp.Requests[0]["refresh_token"]);
        Assert.Equal("rpg-game", idp.Requests[0]["client_id"]);
        Assert.False(idp.Requests[0].ContainsKey("client_secret"));   // a public client
    }

    /// <summary>F4/F5: a refused refresh (expired, revoked, reused) means sign in again.</summary>
    [Fact]
    public async Task Refresh_InvalidGrant_IsSignInExpired()
    {
        var idp = new FakeIdentity
        {
            Answer = (_, _) => Task.FromResult(FakeIdentity.Json(HttpStatusCode.BadRequest,
                new { error = "invalid_grant", error_description = "Token is not active" })),
        };

        var error = await Assert.ThrowsAsync<AuthException>(() => idp.Client().RefreshAsync("rt", Ct));
        Assert.Equal(AuthFailure.SignInExpired, error.Failure);
    }

    /// <summary>The same answer to a password sign-in is a refusal, not an expiry.</summary>
    [Fact]
    public async Task Password_InvalidGrant_IsRejected()
    {
        var idp = new FakeIdentity
        {
            Answer = (_, _) => Task.FromResult(FakeIdentity.Json(HttpStatusCode.Unauthorized, new { error = "invalid_grant" })),
        };

        var error = await Assert.ThrowsAsync<AuthException>(() => idp.Client().PasswordAsync("a", "b", "openid", Ct));
        Assert.Equal(AuthFailure.Rejected, error.Failure);
    }

    /// <summary>F1: Keycloak down or failing keeps the stored token (unreachable, not expired).</summary>
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Refresh_ServerError_IsUnreachable(HttpStatusCode status)
    {
        var idp = new FakeIdentity { Answer = (_, _) => Task.FromResult(new HttpResponseMessage(status)) };

        var error = await Assert.ThrowsAsync<AuthException>(() => idp.Client().RefreshAsync("rt", Ct));
        Assert.Equal(AuthFailure.IdentityUnreachable, error.Failure);
    }

    [Fact]
    public async Task Refresh_NetworkError_IsUnreachable()
    {
        var idp = new FakeIdentity { Answer = (_, _) => throw new HttpRequestException("connection refused") };

        var error = await Assert.ThrowsAsync<AuthException>(() => idp.Client().RefreshAsync("rt", Ct));
        Assert.Equal(AuthFailure.IdentityUnreachable, error.Failure);
    }

    /// <summary>3.6: one deadline covers the whole call, the body included.</summary>
    [Fact]
    public async Task Refresh_NoAnswerInTime_IsUnreachable()
    {
        var idp = new FakeIdentity
        {
            Answer = async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return FakeIdentity.Tokens("never");
            },
        };

        var started = DateTime.UtcNow;
        var error = await Assert.ThrowsAsync<AuthException>(() =>
            idp.Client(TimeSpan.FromMilliseconds(200)).RefreshAsync("rt", Ct));
        Assert.Equal(AuthFailure.IdentityUnreachable, error.Failure);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    /// <summary>2.4: sign-out's revoke is best effort.</summary>
    [Fact]
    public async Task Revoke_Unreachable_ReturnsFalse_AndSendsTheRefreshToken()
    {
        var idp = new FakeIdentity { Answer = (_, _) => throw new HttpRequestException("down") };
        Assert.False(await idp.Client().RevokeAsync("rt-9", Ct));
        Assert.Equal("rt-9", idp.Requests[0]["token"]);
        Assert.Equal("refresh_token", idp.Requests[0]["token_type_hint"]);
        Assert.EndsWith("/revoke", idp.Requests[0]["_url"]);

        idp.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        Assert.True(await idp.Client().RevokeAsync("rt-9", Ct));
    }

    /// <summary>OIDC Discovery 4.3: a document naming another issuer is refused.</summary>
    [Theory]
    [InlineData("https://id.test/realms/rpg", true)]
    [InlineData("https://id.test/realms/other", false)]
    public async Task Discover_ChecksTheIssuer(string documentIssuer, bool accepted)
    {
        var idp = new FakeIdentity
        {
            Answer = (_, _) => Task.FromResult(FakeIdentity.Json(HttpStatusCode.OK, new Dictionary<string, string>
            {
                ["issuer"] = documentIssuer,
                ["authorization_endpoint"] = FakeIdentity.Endpoints.Authorization,
                ["token_endpoint"] = FakeIdentity.Endpoints.Token,
            })),
        };
        var discover = () => OidcClient.DiscoverAsync(new HttpClient(idp), "https://id.test/realms/rpg/", Ct);

        if (accepted)
        {
            var endpoints = await discover();
            Assert.Equal(FakeIdentity.Endpoints.Revocation, endpoints.Revocation);   // derived when the document has none
        }
        else
        {
            Assert.Equal(AuthFailure.Rejected, (await Assert.ThrowsAsync<AuthException>(discover)).Failure);
        }
    }

    /// <summary>Security review 2026-12-05: endpoints that get the browser or refresh tokens are https, or http on the loopback.</summary>
    [Theory]
    [InlineData("https://id.example/realms/rpg/auth", true)]
    [InlineData("http://127.0.0.1:8080/realms/rpg/auth", true)]
    [InlineData("http://localhost:8080/realms/rpg/auth", true)]
    [InlineData("http://id.example/realms/rpg/auth", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData("/realms/rpg/auth", false)]
    public void SafeEndpoint_AllowsHttpsAndLoopbackHttpOnly(string url, bool safe) =>
        Assert.Equal(safe, OidcClient.SafeEndpoint(url));

    [Fact]
    public async Task Discover_UnsafeEndpoint_IsRefused()
    {
        var idp = new FakeIdentity
        {
            Answer = (_, _) => Task.FromResult(FakeIdentity.Json(HttpStatusCode.OK, new Dictionary<string, string>
            {
                ["issuer"] = "https://id.test/realms/rpg",
                ["authorization_endpoint"] = "ms-settings:privacy",
                ["token_endpoint"] = FakeIdentity.Endpoints.Token,
            })),
        };

        var error = await Assert.ThrowsAsync<AuthException>(() =>
            OidcClient.DiscoverAsync(new HttpClient(idp), "https://id.test/realms/rpg", Ct));
        Assert.Equal(AuthFailure.Rejected, error.Failure);
    }

    /// <summary>Review fix 2026-12-05: a missing realm (4xx) or a non-JSON page is a refusal; only 5xx and network errors are
    /// "unreachable" (retried).</summary>
    [Theory]
    [InlineData(404, "application/json", "{}", AuthFailure.Rejected)]
    [InlineData(200, "text/html", "<html>proxy login</html>", AuthFailure.Rejected)]
    [InlineData(503, "text/plain", "down", AuthFailure.IdentityUnreachable)]
    public async Task Discover_ClassifiesBadAnswers(int status, string type, string body, AuthFailure expected)
    {
        var idp = new FakeIdentity
        {
            Answer = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, type),
            }),
        };

        var error = await Assert.ThrowsAsync<AuthException>(() =>
            OidcClient.DiscoverAsync(new HttpClient(idp), "https://id.test/realms/rpg", Ct));
        Assert.Equal(expected, error.Failure);
    }

    [Fact]
    public void JwtPayload_ReadsStringClaims_AndIgnoresGarbage()
    {
        var claims = JwtPayload.Read(FakeIdentity.Jwt(new() { ["sub"] = "abc", ["exp"] = 5 }));
        Assert.Equal("abc", claims["sub"]);
        Assert.False(claims.ContainsKey("exp"));
        Assert.Empty(JwtPayload.Read("not a jwt"));
        Assert.Empty(JwtPayload.Read("a.!!!.c"));
    }

    /// <summary>A6: a test name maps to one valid, stable Keycloak username.</summary>
    [Theory]
    [InlineData("alice", "alice")]
    [InlineData("Alice", "alice")]
    [InlineData("bot.runner-7", "bot.runner-7")]
    public void TestAccounts_ValidNamesAreLowercased(string name, string expected)
    {
        Assert.Equal(expected, TestAccounts.UsernameFor(name));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("player with spaces")]
    [InlineData("a-very-long-test-player-name-indeed")]
    [InlineData("ünïcode")]
    public void TestAccounts_OtherNamesBecomeAStableValidUsername(string name)
    {
        var username = TestAccounts.UsernameFor(name);
        Assert.Matches("^[a-z0-9._-]{3,20}$", username);
        Assert.Equal(username, TestAccounts.UsernameFor(name));
        Assert.NotEqual(username, TestAccounts.UsernameFor(name + "x"));
    }
}
