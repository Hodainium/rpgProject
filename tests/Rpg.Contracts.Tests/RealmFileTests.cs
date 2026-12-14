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

    /// <summary>
    /// A6: the player realm has no test client and no test users; no committed secret. Since spec economy-split E11 it holds the
    /// service clients (confidential, client credentials only; Keycloak generates their secrets) and their service accounts.
    /// </summary>
    [Fact]
    public void PlayerRealm_HasNothingFromTheTestRealm()
    {
        var player = Realm("rpg");
        Assert.Equal(["rpg-game", "rpg-dashboard", "rpg-verifier", "rpg-runs", "rpg-economy"],   // the service clients: spec economy-split E11
            player["clients"]!.AsArray().Select(c => (string)c!["clientId"]!));
        Assert.All(player["users"]!.AsArray(), u => Assert.NotNull((string?)u!["serviceAccountClientId"]));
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

    /// <summary>
    /// Spec economy-split E4, E11: the verifier's client in both realms, the same but for the test realm's fixed secret: client
    /// credentials only, the rpg-api audience, and a service account with the runs-internal role in the roles claim.
    /// </summary>
    [Theory]
    [InlineData("rpg")]
    [InlineData("rpg-test")]
    public void Realm_HasTheVerifierServiceClient(string name)
    {
        var realm = Realm(name);
        var verifier = Client(realm, "rpg-verifier");
        Assert.False((bool)verifier["publicClient"]!);
        Assert.True((bool)verifier["serviceAccountsEnabled"]!);
        Assert.False((bool)verifier["standardFlowEnabled"]!);
        Assert.False((bool)verifier["directAccessGrantsEnabled"]!);
        var mappers = verifier["protocolMappers"]!.AsArray();
        Assert.Contains(mappers, m => (string?)m!["config"]!["included.custom.audience"] == "rpg-api");
        Assert.Contains(mappers, m => (string?)m!["protocolMapper"] == "oidc-usermodel-realm-role-mapper"
                                      && (string?)m["config"]!["claim.name"] == "roles");
        var account = realm["users"]!.AsArray().Single(u => (string?)u!["serviceAccountClientId"] == "rpg-verifier")!;
        Assert.Equal(["runs-internal"], account["realmRoles"]!.AsArray().Select(r => (string)r!));
        Assert.Equal(name == "rpg-test", verifier.ContainsKey("secret"));
        var withoutSecret = verifier.DeepClone().AsObject();
        withoutSecret.Remove("secret");
        var other = Client(Realm(name == "rpg" ? "rpg-test" : "rpg"), "rpg-verifier").DeepClone().AsObject();
        other.Remove("secret");
        Assert.True(JsonNode.DeepEquals(withoutSecret, other), "rpg-verifier differs between the realms beyond its secret");
    }

    /// <summary>
    /// Spec economy-split E11 (PR 4b): Runs' client <c>rpg-runs</c> (role economy-internal, Economy's run start and fence) and
    /// Economy's <c>rpg-economy</c> (role runs-status, the orphan check), shaped as the verifier's: client credentials only, the
    /// rpg-api audience, the roles claim, a service account with its one role; the same in both realms but for the test secret.
    /// </summary>
    [Theory]
    [InlineData("rpg", "rpg-runs", "economy-internal")]
    [InlineData("rpg-test", "rpg-runs", "economy-internal")]
    [InlineData("rpg", "rpg-economy", "runs-status")]
    [InlineData("rpg-test", "rpg-economy", "runs-status")]
    public void Realm_HasTheServiceClientsOfTheSplit(string name, string clientId, string role)
    {
        var realm = Realm(name);
        var client = Client(realm, clientId);
        Assert.False((bool)client["publicClient"]!);
        Assert.True((bool)client["serviceAccountsEnabled"]!);
        Assert.False((bool)client["standardFlowEnabled"]!);
        Assert.False((bool)client["directAccessGrantsEnabled"]!);
        var mappers = client["protocolMappers"]!.AsArray();
        Assert.Contains(mappers, m => (string?)m!["config"]!["included.custom.audience"] == "rpg-api");
        Assert.Contains(mappers, m => (string?)m!["protocolMapper"] == "oidc-usermodel-realm-role-mapper"
                                      && (string?)m["config"]!["claim.name"] == "roles");
        var account = realm["users"]!.AsArray().Single(u => (string?)u!["serviceAccountClientId"] == clientId)!;
        Assert.Equal([role], account["realmRoles"]!.AsArray().Select(r => (string)r!));
        Assert.Contains(realm["roles"]!["realm"]!.AsArray(), r => (string?)r!["name"] == role);
        Assert.Equal(name == "rpg-test", client.ContainsKey("secret"));
        var withoutSecret = client.DeepClone().AsObject();
        withoutSecret.Remove("secret");
        var other = Client(Realm(name == "rpg" ? "rpg-test" : "rpg"), clientId).DeepClone().AsObject();
        other.Remove("secret");
        Assert.True(JsonNode.DeepEquals(withoutSecret, other), $"{clientId} differs between the realms beyond its secret");
    }

    /// <summary>
    /// Spec economy-split E11 (the condition on player-auth A6, user 2026-12-06): runs-internal reaches no player. The realm
    /// sets no default role of its own (Keycloak's default-roles-{realm} then holds only its built-in roles), no role or group
    /// is a composite that includes it, and the verifier's service account is the only user that holds it.
    /// </summary>
    [Theory]
    [InlineData("rpg")]
    [InlineData("rpg-test")]
    public void RunsInternal_IsHeldByTheVerifierAlone(string name)
    {
        var realm = Realm(name);
        Assert.False(realm.ContainsKey("defaultRole"), "a defaultRole in the realm file could carry runs-internal to every player");
        Assert.False(realm.ContainsKey("defaultRoles"));
        Assert.DoesNotContain("\"composites\"", realm.ToJsonString());   // no realm or client role bundles another
        foreach (var role in realm["roles"]!["realm"]!.AsArray())
        {
            Assert.False((bool?)role!["composite"] ?? false, $"realm role {role["name"]} is a composite");
        }

        Assert.Empty(realm["groups"]?.AsArray() ?? []);
        // PR 4b: each service role of the split has exactly one holder too.
        foreach (var (role, holder) in new[] { ("runs-internal", "rpg-verifier"), ("economy-internal", "rpg-runs"), ("runs-status", "rpg-economy") })
        {
            var holders = (realm["users"]?.AsArray() ?? [])
                .Where(u => u!["realmRoles"]?.AsArray().Any(r => (string?)r == role) == true)
                .Select(u => (string?)u!["serviceAccountClientId"]);
            Assert.Equal([holder], holders);
        }
    }

    /// <summary>
    /// Spec keycloak-theme K1, K4, K6: both realms show the game's login theme and the name "rpgDemo" (header, tab, mails);
    /// emails and the account console keep Keycloak's own themes.
    /// </summary>
    [Theory]
    [InlineData("rpg")]
    [InlineData("rpg-test")]
    public void Realm_UsesTheGamesLoginThemeAndName(string name)
    {
        var realm = Realm(name);
        Assert.Equal("rpg", (string?)realm["loginTheme"]);
        Assert.Equal("rpgDemo", (string?)realm["displayName"]);
        Assert.Equal("rpgDemo", (string?)realm["smtpServer"]!["fromDisplayName"]);
        Assert.False(realm.ContainsKey("displayNameHtml"), "the header must come from displayName (K4)");
        Assert.False(realm.ContainsKey("emailTheme"));
        Assert.False(realm.ContainsKey("accountTheme"));
        Assert.False(realm.ContainsKey("adminTheme"));
    }

    /// <summary>
    /// Spec live-dashboard L5, 6.1: the dashboard's public client in both realms, the same in each: Authorization Code with PKCE
    /// S256 only, the two dashboard origins (served by Analytics, and Vite dev) as redirect URIs and web origins, and the
    /// rpg-api audience and roles mappers of the game's client.
    /// </summary>
    [Theory]
    [InlineData("rpg")]
    [InlineData("rpg-test")]
    public void Realm_HasTheDashboardClient(string name)
    {
        var dashboard = Client(Realm(name), "rpg-dashboard");
        Assert.True((bool)dashboard["publicClient"]!);
        Assert.True((bool)dashboard["standardFlowEnabled"]!);
        Assert.False((bool?)dashboard["directAccessGrantsEnabled"] ?? false);
        Assert.False((bool?)dashboard["implicitFlowEnabled"] ?? false);
        Assert.False((bool?)dashboard["serviceAccountsEnabled"] ?? false);
        Assert.Equal("S256", (string?)dashboard["attributes"]?["pkce.code.challenge.method"]);
        Assert.Equal(["http://127.0.0.1:5200/*", "http://127.0.0.1:5173/*"],
            dashboard["redirectUris"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["http://127.0.0.1:5200", "http://127.0.0.1:5173"], dashboard["webOrigins"]!.AsArray().Select(n => (string)n!));
        var mappers = dashboard["protocolMappers"]!.AsArray().Select(m => m!.AsObject()).ToList();
        Assert.Contains(mappers, m => (string?)m["protocolMapper"] == "oidc-audience-mapper"
                                      && (string?)m["config"]!["included.custom.audience"] == "rpg-api");
        Assert.Contains(mappers, m => (string?)m["protocolMapper"] == "oidc-usermodel-realm-role-mapper"
                                      && (string?)m["config"]!["claim.name"] == "roles");
        Assert.True(JsonNode.DeepEquals(dashboard, Client(Realm(name == "rpg" ? "rpg-test" : "rpg"), "rpg-dashboard")),
            "the rpg-dashboard client differs between the realms");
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
