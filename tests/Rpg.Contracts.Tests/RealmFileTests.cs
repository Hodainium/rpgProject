using System.Text.Json.Nodes;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec player-auth A3, A4, A6, A7, A12: the committed realm files. The player realm (rpg) and the test realm (rpg-test)
/// share every security setting; only the test realm has the dev-tools client and test users. Neither has an identity
/// provider: username and password only (Google sign-in removed, the user 2026-12-05).
/// </summary>
public class RealmFileTests
{
    private static JsonObject Realm(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "infra", "keycloak", "realms", name + ".json")))!.AsObject();

    private static readonly string[] Shared =
    [
        "sslRequired", "registrationAllowed", "registrationEmailAsUsername", "verifyEmail", "resetPasswordAllowed",
        "loginWithEmailAllowed", "duplicateEmailsAllowed", "editUsernameAllowed", "bruteForceProtected", "passwordPolicy",
        "accessTokenLifespan", "ssoSessionIdleTimeout", "ssoSessionMaxLifespan", "offlineSessionIdleTimeout", "revokeRefreshToken",
        "refreshTokenMaxReuse", "eventsEnabled", "smtpServer", "roles", "components",
        "registrationFlow", "authenticationFlows", "authenticatorConfig", "localizationTexts",
    ];

    [Fact]
    public void PlayerAndTestRealms_ShareEverySecuritySetting()
    {
        var player = Realm("rpg");
        var test = Realm("rpg-test");
        foreach (var key in Shared)
        {
            Assert.True(player.ContainsKey(key), $"rpg.json lacks {key}");
            Assert.True(JsonNode.DeepEquals(player[key], test[key]), $"{key} differs between rpg.json and rpg-test.json");
        }

        Assert.True(JsonNode.DeepEquals(Client(player, "rpg-game"), Client(test, "rpg-game")), "the rpg-game client differs");
    }

    [Theory]
    [InlineData("rpg")]
    [InlineData("rpg-test")]
    public void Realm_HasTheDecidedSettings(string name)
    {
        var realm = Realm(name);
        Assert.Equal(name, (string?)realm["realm"]);
        Assert.Equal(300, (int)realm["accessTokenLifespan"]!);
        Assert.True((bool)realm["revokeRefreshToken"]!);
        Assert.Equal(1, (int)realm["refreshTokenMaxReuse"]!);   // A4: one reuse, then the session dies
        Assert.True((bool)realm["bruteForceProtected"]!);
        Assert.True((bool)realm["verifyEmail"]!);
        Assert.False((bool)realm["editUsernameAllowed"]!);
        Assert.Contains("length(8)", (string)realm["passwordPolicy"]!);

        var game = Client(realm, "rpg-game");
        Assert.True((bool)game["publicClient"]!);
        Assert.True((bool)game["standardFlowEnabled"]!);
        Assert.False((bool?)game["directAccessGrantsEnabled"] ?? false);
        Assert.False((bool?)game["implicitFlowEnabled"] ?? false);
        Assert.Equal(["http://127.0.0.1/callback"], game["redirectUris"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("S256", (string?)game["attributes"]?["pkce.code.challenge.method"]);
        Assert.Contains("offline_access", game["optionalClientScopes"]!.AsArray().Select(n => (string)n!));
        var mappers = game["protocolMappers"]!.AsArray().Select(m => (string)m!["protocolMapper"]!).ToList();
        Assert.Contains("oidc-audience-mapper", mappers);
        Assert.Contains("oidc-usermodel-realm-role-mapper", mappers);

        var roles = realm["roles"]!["realm"]!.AsArray().Select(r => (string)r!["name"]!).ToList();
        Assert.Contains("economy-admin", roles);
        Assert.Contains("ops-admin", roles);
        Assert.Contains("analytics-reader", roles);   // spec game-analytics G13

        Assert.False(realm.ContainsKey("identityProviders"));

        // Sign-up (user, 2026-12-05): the Create new account page asks for the password itself. Keycloak 26.8 otherwise asks
        // it only after the email link when verifyEmail is on, and calls the switch deprecated: if an upgrade drops it, the
        // KeycloakAuthTests registration test fails.
        Assert.Equal("registration with password", (string?)realm["registrationFlow"]);
        var form = realm["authenticationFlows"]!.AsArray().Single(f => (string?)f!["alias"] == "registration form with password")!;
        var password = form["authenticationExecutions"]!.AsArray().Single(e => (string?)e!["authenticator"] == "registration-password-action")!;
        var config = realm["authenticatorConfig"]!.AsArray().Single(c => (string?)c!["alias"] == (string?)password["authenticatorConfig"])!;
        Assert.Equal("true", (string?)config["config"]!["always_set_password_on_register_form"]);
        Assert.Equal("Create new account", (string?)realm["localizationTexts"]!["en"]!["doRegister"]);
    }

    /// <summary>A6: the player realm has no confidential client and no test users; no committed secret.</summary>
    [Fact]
    public void PlayerRealm_HasNothingFromTheTestRealm()
    {
        var player = Realm("rpg");
        Assert.Equal(["rpg-game"], player["clients"]!.AsArray().Select(c => (string)c!["clientId"]!));
        Assert.False(player.ContainsKey("users"));
        var text = player.ToJsonString();
        Assert.DoesNotContain("not-for-production", text);
        Assert.DoesNotContain("\"secret\"", text);
    }

    [Fact]
    public void TestRealm_HasTheDevToolsClient()
    {
        var test = Realm("rpg-test");
        var tools = Client(test, "rpg-dev-tools");
        Assert.False((bool)tools["publicClient"]!);
        Assert.True((bool)tools["serviceAccountsEnabled"]!);
    }

    private static JsonObject Client(JsonObject realm, string clientId) =>
        realm["clients"]!.AsArray().Single(c => (string)c!["clientId"]! == clientId)!.AsObject();

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Rpg.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found above the test output.");
    }
}
