using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Rpg.Client.Auth;

namespace Rpg.Client.Testing;

/// <summary>
/// Test accounts in the test realm (spec player-auth A6, 2.5), replacing the dev token: the user <c>name</c> is created if
/// missing (verified email, the test password, the given realm roles) through the confidential client <c>rpg-dev-tools</c>'s
/// service account, then signed in with the password grant. Only the test realm has that client; this assembly is never in
/// the player build.
/// <para>The secret and password come from <c>RPG_TEST_REALM_SECRET</c> and <c>RPG_TEST_PASSWORD</c>, defaulting to the dev
/// values committed in <c>infra/keycloak/realms/rpg-test.json</c>.</para>
/// </summary>
public sealed partial class TestAccounts(HttpClient http, string realmUrl, string? secret = null, string? password = null)
{
    public const string ClientId = "rpg-dev-tools";
    public const string DevSecret = "rpg-dev-tools-secret-not-for-production";
    public const string DevPassword = "rpg-test-password-not-for-production";

    private readonly string _secret = secret ?? Environment.GetEnvironmentVariable("RPG_TEST_REALM_SECRET") ?? DevSecret;
    private readonly string _password = password ?? Environment.GetEnvironmentVariable("RPG_TEST_PASSWORD") ?? DevPassword;
    private readonly string _realmUrl = realmUrl.TrimEnd('/');
    /// <summary>The realm roles a test sign-in sets exactly (spec player-auth A8); other roles (defaults) are left alone.</summary>
    private static readonly string[] ManagedRoles = ["economy-admin", "ops-admin", "analytics-reader"];   // + game-analytics G13

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string> _ready = [];   // username → the role set last applied
    private OidcClient? _oidc;
    private string? _adminToken;
    private DateTimeOffset _adminExpires;

    /// <summary>
    /// The realm's username for a test name: lowercase (Keycloak lowercases usernames); a name the realm's rule refuses (3-20
    /// letters, digits, '.', '_', '-') becomes its first 11 allowed characters, '-' and 8 hex digits of its SHA-256, so every
    /// test name still maps to one stable account.
    /// </summary>
    public static string UsernameFor(string name)
    {
        var lower = name.ToLowerInvariant();
        if (UsernameRule().IsMatch(lower))
        {
            return lower;
        }

        var kept = new string(lower.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').Take(11).ToArray());
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
        return (kept.Length > 0 ? kept + "-" : "p-") + hash;
    }

    /// <summary>
    /// Set (to 1) by a caller that made every account beforehand (tools/test_accounts.cs before a timed load pass, spec
    /// player-auth 6.4): a sign-in is then only the password grant, with no Keycloak admin call in the measured window.
    /// </summary>
    public const string AccountsReadyVariable = "RPG_TEST_ACCOUNTS_READY";

    /// <summary>Creates the account if missing (with <paramref name="roles"/> added) and signs it in; with
    /// <see cref="AccountsReadyVariable"/> set, only signs it in.</summary>
    public async Task<TokenSet> SignInAsync(string name, IReadOnlyList<string>? roles = null, CancellationToken ct = default)
    {
        var username = UsernameFor(name);
        var oidc = await OidcAsync(ct).ConfigureAwait(false);
        if (Environment.GetEnvironmentVariable(AccountsReadyVariable) != "1")
        {
            await EnsureUserAsync(username, roles ?? [], ct).ConfigureAwait(false);
        }

        return await oidc.PasswordAsync(username, _password, "openid", ct).ConfigureAwait(false);
    }

    private async Task<OidcClient> OidcAsync(CancellationToken ct)
    {
        if (_oidc is null)
        {
            var endpoints = await OidcClient.DiscoverAsync(http, _realmUrl, ct).ConfigureAwait(false);
            _oidc = new OidcClient(http, endpoints, ClientId, _secret);
        }

        return _oidc;
    }

    private async Task EnsureUserAsync(string username, IReadOnlyList<string> roles, CancellationToken ct)
    {
        var key = username + "|" + string.Join(',', roles.Order(StringComparer.Ordinal));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ready.GetValueOrDefault(username) == key)
            {
                return;
            }

            var admin = AdminBase();
            var id = await FindUserAsync(admin, username, ct).ConfigureAwait(false);
            if (id is null)
            {
                using var created = await SendAsync(HttpMethod.Post, $"{admin}/users", new NewUser(username,
                    $"{username}@test.invalid", [new Credential(_password)]), ct).ConfigureAwait(false);
                if (created.StatusCode != HttpStatusCode.Conflict)   // another process made it first: fine
                {
                    await EnsureOkAsync(created, "create the test user", ct).ConfigureAwait(false);
                }

                id = await FindUserAsync(admin, username, ct).ConfigureAwait(false)
                     ?? throw new InvalidOperationException($"The test user {username} was not found after creating it.");
            }

            // The account's admin roles become exactly the requested ones: Keycloak keeps accounts across runs, so a role granted
            // once must not stay on a later sign-in that did not ask for it.
            using (var current = await SendAsync(HttpMethod.Get, $"{admin}/users/{id}/role-mappings/realm", null, ct)
                       .ConfigureAwait(false))
            {
                await EnsureOkAsync(current, "read the test user's roles", ct).ConfigureAwait(false);
                var held = await current.Content.ReadFromJsonAsync<List<RoleRepresentation>>(ct).ConfigureAwait(false) ?? [];
                var extra = held.Where(r => ManagedRoles.Contains(r.Name) && !roles.Contains(r.Name)).ToList();
                if (extra.Count > 0)
                {
                    using var removed = await SendAsync(HttpMethod.Delete, $"{admin}/users/{id}/role-mappings/realm", extra, ct)
                        .ConfigureAwait(false);
                    await EnsureOkAsync(removed, "remove the test user's other roles", ct).ConfigureAwait(false);
                }
            }

            if (roles.Count > 0)
            {
                var representations = new List<RoleRepresentation>();
                foreach (var role in roles)
                {
                    using var read = await SendAsync(HttpMethod.Get, $"{admin}/roles/{Uri.EscapeDataString(role)}", null, ct)
                        .ConfigureAwait(false);
                    await EnsureOkAsync(read, $"read the realm role {role}", ct).ConfigureAwait(false);
                    representations.Add((await read.Content.ReadFromJsonAsync<RoleRepresentation>(ct).ConfigureAwait(false))!);
                }

                using var granted = await SendAsync(HttpMethod.Post, $"{admin}/users/{id}/role-mappings/realm", representations, ct)
                    .ConfigureAwait(false);
                await EnsureOkAsync(granted, "grant the test user's roles", ct).ConfigureAwait(false);
            }

            _ready[username] = key;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> FindUserAsync(string admin, string username, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"{admin}/users?username={Uri.EscapeDataString(username)}&exact=true", null, ct).ConfigureAwait(false);
        await EnsureOkAsync(response, "look up the test user", ct).ConfigureAwait(false);
        var users = await response.Content.ReadFromJsonAsync<List<UserRef>>(ct).ConfigureAwait(false);
        return users?.FirstOrDefault(u => u.Username == username)?.Id;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        if (_adminToken is null || DateTimeOffset.UtcNow > _adminExpires.AddSeconds(-30))
        {
            // Keycloak 26.8: the admin API wants its own audience, which the built-in kc-admin-api scope adds.
            (_adminToken, _adminExpires) = await (await OidcAsync(ct).ConfigureAwait(false))
                .ClientCredentialsAsync("kc-admin-api", ct).ConfigureAwait(false);
        }

        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType());
        }

        return await http.SendAsync(request, ct).ConfigureAwait(false);
    }

    private static async Task EnsureOkAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Could not {what}: {(int)response.StatusCode} {text}");
        }
    }

    /// <summary><c>http://host/realms/rpg-test</c> → <c>http://host/admin/realms/rpg-test</c>.</summary>
    private string AdminBase()
    {
        var marker = _realmUrl.LastIndexOf("/realms/", StringComparison.Ordinal);
        return _realmUrl[..marker] + "/admin" + _realmUrl[marker..];
    }

    [GeneratedRegex("^[a-z0-9._-]{3,20}$")]
    private static partial Regex UsernameRule();

    private sealed record NewUser(
        [property: JsonPropertyName("username")] string Username,
        [property: JsonPropertyName("email")] string Email,
        [property: JsonPropertyName("credentials")] List<Credential> Credentials)
    {
        [JsonPropertyName("enabled")] public bool Enabled => true;
        [JsonPropertyName("emailVerified")] public bool EmailVerified => true;
    }

    private sealed record Credential([property: JsonPropertyName("value")] string Value)
    {
        [JsonPropertyName("type")] public string Type => "password";
        [JsonPropertyName("temporary")] public bool Temporary => false;
    }

    private sealed record UserRef([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("username")] string Username);

    private sealed record RoleRepresentation(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name);
}
