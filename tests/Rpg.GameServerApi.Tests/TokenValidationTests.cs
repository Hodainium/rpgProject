using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Rpg.Client;
using Rpg.Contracts.Auth;
using Rpg.GameServerApi.Auth;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.GameServerApi.Tests;

/// <summary>Spec player-auth A9, F3, 5: what the API accepts as a player token, and how refusals are counted.</summary>
[Collection(StackCollection.Name)]
public class TokenValidationTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Sub => TestTokens.IdOf("val-player").ToString("D");

    /// <summary>A token's payload with <c>alg: none</c> and no signature.</summary>
    private static string Unsigned()
    {
        static string B64(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));
        var exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        return B64("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." +
               B64($"{{\"iss\":\"{TestTokens.Issuer}\",\"aud\":\"rpg-api\",\"sub\":\"{Sub}\",\"exp\":{exp}}}") + ".";
    }

    public static TheoryData<string, string> Refused() => new()
    {
        { "expired", TestTokens.Create(Sub, "v", [], expires: DateTime.UtcNow.AddMinutes(-5), notBefore: DateTime.UtcNow.AddMinutes(-20)) },
        { "not yet valid", TestTokens.Create(Sub, "v", [], notBefore: DateTime.UtcNow.AddMinutes(10), expires: DateTime.UtcNow.AddMinutes(30)) },
        { "other issuer", TestTokens.Create(Sub, "v", [], issuer: "https://keycloak.test/realms/rpg-test") },
        { "other audience", TestTokens.Create(Sub, "v", [], audience: "account") },
        { "no audience", TestTokens.Create(Sub, "v", [], audience: null) },
        { "unknown key", TestTokens.Create(Sub, "v", [], signing: new SigningCredentials(TestTokens.OtherKey, SecurityAlgorithms.RsaSha256)) },
        // Algorithm confusion: HS256 with the public key's bytes as the secret.
        { "hs256", TestTokens.Create(Sub, "v", [], signing: new SigningCredentials(
            new SymmetricSecurityKey(TestTokens.Key.Rsa.ExportSubjectPublicKeyInfo()) { KeyId = TestTokens.Key.KeyId },
            SecurityAlgorithms.HmacSha256)) },
        { "alg none", Unsigned() },
        { "sub not a uuid", TestTokens.Create("not-a-uuid", "v", []) },
        { "no sub", TestTokens.Create(null, "v", []) },
        { "garbage", "abc.def.ghi" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Refused_Is401(string why, string token)
    {
        await using var factory = ApiFactory.AllUp(stack);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await http.GetAsync("/api/v1/runs/current", Ct);

        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{why}: {(int)response.StatusCode}");
    }

    [Fact]
    public async Task ValidToken_IsAccepted_WithClockSkewOfAFewSeconds()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        using var http = factory.CreateClient();
        // Expired 10 s ago: inside the 30 s skew.
        var token = TestTokens.Create(Sub, "val-player", [], expires: DateTime.UtcNow.AddSeconds(-10),
            notBefore: DateTime.UtcNow.AddMinutes(-5));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var response = await http.GetAsync("/api/v1/runs/current", Ct);

        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}");
    }

    /// <summary>A8: admin endpoints need the realm role in the token; without it 403, counted by role.</summary>
    [Fact]
    public async Task AdminEndpoint_NeedsTheRealmRole()
    {
        await using var factory = await ApiFactory.RunsAsync(stack);
        // Runs' own ops-admin read (the economy admin is Economy's since spec economy-split PR 4, behind the proxy).
        async Task<HttpStatusCode> AdminReadAsync(string token)
        {
            using var http = factory.CreateClient();
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.GetAsync("/api/v1/admin/runs/awaiting-final-fact", Ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await AdminReadAsync(TestTokens.Issue("val-player").AccessToken));
        Assert.Equal(HttpStatusCode.OK, await AdminReadAsync(TestTokens.Issue("val-admin", [PlayerAuth.OpsAdminRole]).AccessToken));

        var metrics = await MetricsAsync(factory, "rpg_auth_forbidden_total");
        Assert.Contains("role=\"ops-admin\"", metrics);
    }

    /// <summary>5: each 401 is counted with its reason (a fixed, small label set).</summary>
    [Fact]
    public async Task Refusals_AreCountedByReason()
    {
        await using var factory = ApiFactory.AllUp(stack);
        using var http = factory.CreateClient();
        async Task Send(string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/runs/current");
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await http.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        await Send(null);
        await Send(TestTokens.Create(Sub, "v", [], expires: DateTime.UtcNow.AddMinutes(-5), notBefore: DateTime.UtcNow.AddMinutes(-20)));
        await Send(TestTokens.Create(Sub, "v", [], issuer: "https://elsewhere.test/realms/rpg"));
        await Send(TestTokens.Create(Sub, "v", [], audience: "account"));
        await Send(TestTokens.Create(Sub, "v", [], signing: new SigningCredentials(TestTokens.OtherKey, SecurityAlgorithms.RsaSha256)));

        var metrics = await MetricsAsync(factory, "reason=\"bad_signature\"");
        foreach (var reason in new[] { "missing", "expired", "bad_issuer", "bad_audience", "bad_signature" })
        {
            Assert.Contains($"reason=\"{reason}\"", metrics);
        }
    }

    /// <summary>A10: the game learns where to sign in from the API, anonymously.</summary>
    [Fact]
    public async Task AuthConfig_IsAnonymous_AndNamesTheRealmAndClient()
    {
        await using var factory = ApiFactory.AllUp(stack);
        var config = await new GameServerClient(factory.CreateClient()).GetAuthConfigAsync(Ct);

        Assert.Equal(TestTokens.Issuer, config.Issuer);
        Assert.Equal("rpg-game", config.ClientId);
        Assert.Equal(["openid", "offline_access"], config.Scopes);
    }

    /// <summary>F2: with the realm unreachable the API still starts and serves anonymous calls; tokens are refused 401 and
    /// counted as keys_unavailable.</summary>
    [Fact]
    public async Task RealmUnreachable_ApiStarts_AndRefusesTokensAsKeysUnavailable()
    {
        await using var factory = new ApiFactory(stack.PostgresConnectionString, stack.RedisConnectionString, stack.KafkaBootstrap,
            "Development", new Dictionary<string, string?>
            {
                ["Auth:Authority"] = "http://127.0.0.1:1/realms/rpg-test",
                ["Auth:RequireHttpsMetadata"] = "false",
            }) { RealIdentityProvider = true };
        using var http = factory.CreateClient();

        Assert.True((await http.GetAsync("/api/v1/auth/config", Ct)).IsSuccessStatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/runs/current");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            TestTokens.Create(Sub, "val-player", [], issuer: "http://127.0.0.1:1/realms/rpg-test"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(request, Ct)).StatusCode);

        var metrics = await MetricsAsync(factory, "reason=\"keys_unavailable\"");
        Assert.True(metrics.Contains("reason=\"keys_unavailable\""),
            string.Join('\n', metrics.Split('\n').Where(l => l.Contains("rpg_auth", StringComparison.Ordinal))));
    }

    /// <summary>A3: outside Development the API refuses to start on the test realm or without https.</summary>
    [Theory]
    [InlineData("https://keycloak.test/realms/rpg-test", "true")]
    [InlineData("http://keycloak.test/realms/rpg", "true")]
    [InlineData("https://keycloak.test/realms/rpg", "false")]
    [InlineData("not a url", "true")]
    public async Task Production_RefusesUnsafeAuthority(string authority, string requireHttps)
    {
        await using var factory = new ApiFactory(stack.PostgresConnectionString, stack.RedisConnectionString, stack.KafkaBootstrap,
            "Production", new Dictionary<string, string?>
            {
                ["Auth:Authority"] = authority,
                ["Auth:RequireHttpsMetadata"] = requireHttps,
            });

        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Auth:Authority", Flatten(error));
    }

    [Theory]
    [InlineData("Development", "http://127.0.0.1:8080/realms/rpg-test", false, true)]
    [InlineData("Testing", "http://127.0.0.1:8080/realms/rpg-test", false, true)]
    [InlineData("Production", "https://id.example/realms/rpg", true, true)]
    [InlineData("Staging", "https://id.example/realms/rpg-test", true, false)]
    [InlineData("Production", "https://id.example/realms/rpg", false, false)]
    [InlineData("Development", "", false, false)]
    [InlineData("Development", "ftp://id.example/realms/rpg", false, false)]
    public void Options_Problem(string environment, string authority, bool requireHttps, bool valid)
    {
        var options = new AuthOptions { Authority = authority, RequireHttpsMetadata = requireHttps };
        Assert.Equal(valid, options.Problem(new Environment(environment)) is null);
    }

    [Fact]
    public void Reason_MapsFailuresToTheFixedLabels()
    {
        Assert.Equal("missing", PlayerAuth.Reason(null, hadToken: false));
        Assert.Equal("other", PlayerAuth.Reason(null, hadToken: true));
        Assert.Equal("expired", PlayerAuth.Reason(new SecurityTokenExpiredException(), true));
        Assert.Equal("bad_issuer", PlayerAuth.Reason(new SecurityTokenInvalidIssuerException(), true));
        Assert.Equal("bad_audience", PlayerAuth.Reason(new SecurityTokenInvalidAudienceException(), true));
        Assert.Equal("bad_algorithm", PlayerAuth.Reason(new SecurityTokenInvalidAlgorithmException(), true));
        Assert.Equal("bad_signature", PlayerAuth.Reason(new SecurityTokenSignatureKeyNotFoundException(), true));
        Assert.Equal("bad_signature", PlayerAuth.Reason(new SecurityTokenInvalidSignatureException(), true));
        Assert.Equal("keys_unavailable", PlayerAuth.Reason(new InvalidOperationException(), true));
        Assert.Equal("other", PlayerAuth.Reason(new CryptographicException(), true));
    }

    private static string Flatten(Exception error) =>
        error.ToString() + (error is AggregateException a ? string.Join("\n", a.InnerExceptions.Select(Flatten)) : "") +
        (error is OptionsValidationException o ? string.Join("\n", o.Failures) : "");

    /// <summary>Polls /metrics until it contains <paramref name="expected"/> (the exporter collects on its own schedule).</summary>
    internal static async Task<string> MetricsAsync(ApiFactory factory, string expected)
    {
        using var http = factory.CreateClient();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        string metrics;
        do
        {
            metrics = await http.GetStringAsync("/metrics", Ct);
            if (metrics.Contains(expected, StringComparison.Ordinal))
            {
                break;
            }

            await Task.Delay(250, Ct);
        } while (DateTime.UtcNow < deadline);

        return metrics;
    }

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Rpg.GameServerApi";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
