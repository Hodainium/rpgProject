using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Rpg.Hosting.Auth;

/// <summary>
/// Configuration section <c>Auth</c> (spec player-auth 3.3): the Keycloak realm whose tokens the API accepts. Tokens are
/// checked locally against the realm's JWKS; the API issues none.
/// </summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>The realm URL, which must equal the tokens' <c>iss</c> exactly (Keycloak's hostname is fixed, 3.5).</summary>
    public string Authority { get; set; } = "";

    /// <summary>Optional: where to fetch discovery and keys from when that differs from <see cref="Authority"/> (a service in a
    /// container: <c>http://keycloak:8080/realms/…/.well-known/openid-configuration</c>, the back channel).</summary>
    public string? MetadataAddress { get; set; }

    public string Audience { get; set; } = "rpg-api";

    /// <summary>The public client the game signs in as, served by <c>/auth/config</c>.</summary>
    public string ClientId { get; set; } = "rpg-game";

    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>The test realm's confidential client the test accounts sign in through (password grant, <c>Rpg.Client.Testing</c>).</summary>
    public const string TestToolsClientId = "rpg-dev-tools";

    /// <summary>The test realm, never trusted outside Development and Testing (A3).</summary>
    public bool IsTestRealm => Issuer.EndsWith("/realms/rpg-test", StringComparison.Ordinal);

    /// <summary>
    /// Spec live-dashboard L5: further clients whose tokens are a person's on this service, besides the game's (the Analytics
    /// service lists the dashboard's <c>rpg-dashboard</c>, signed in to by staff, not players). Empty by default, so every other
    /// service refuses them. What a person may read is still decided by their roles.
    /// </summary>
    public List<string> ExtraAllowedClients { get; set; } = [];

    /// <summary>
    /// The clients whose tokens are a person's (<see cref="ServiceTokenGuard"/>): the game's <see cref="ClientId"/>, in the test
    /// realm also <see cref="TestToolsClientId"/>, and this service's <see cref="ExtraAllowedClients"/>. Every other client of the
    /// realm (a service's) is no person. The name predates the staff dashboard (spec economy-split).
    /// </summary>
    public IReadOnlyList<string> PlayerClients =>
        [ClientId, .. IsTestRealm ? [TestToolsClientId] : Array.Empty<string>(), .. ExtraAllowedClients];


    public static readonly IReadOnlyList<string> Scopes = ["openid", "offline_access"];

    /// <summary>The issuer as tokens carry it: the authority without a trailing slash.</summary>
    public string Issuer => Authority.TrimEnd('/');

    /// <summary>
    /// Startup validation (spec 3.3, A3): an absolute URL; outside Development and Testing an https one, with metadata over
    /// https, that is not the test realm. Null when valid.
    /// </summary>
    public string? Problem(IHostEnvironment environment)
    {
        if (!Uri.TryCreate(Authority, UriKind.Absolute, out var authority) || authority.Scheme is not ("http" or "https"))
        {
            return "Auth:Authority must be the absolute URL of the Keycloak realm, e.g. http://127.0.0.1:8080/realms/rpg-test.";
        }

        if (environment.IsDevelopment() || environment.IsEnvironment("Testing"))
        {
            return null;
        }

        if (authority.Scheme != "https" || !RequireHttpsMetadata)
        {
            return "Auth:Authority must use https, with Auth:RequireHttpsMetadata on, outside Development.";
        }

        return IsTestRealm
            ? "Auth:Authority names the test realm rpg-test, which is never trusted outside Development (spec player-auth A3)."
            : null;
    }
}

/// <summary>
/// Where a service counts the requests its bearer validation refused (spec player-auth 5, <c>rpg.auth_rejected</c> by reason).
/// Each service registers its own metrics class as this.
/// </summary>
public interface IAuthMetrics
{
    void AuthRejected(string reason);
}

/// <summary>A resolved caller: the Keycloak user id (<c>sub</c>) and username (<c>preferred_username</c>).</summary>
public sealed record Player(Guid Id, string Name);

public static class PlayerAuth
{
    public const string UsernameClaim = "preferred_username";
    public const string RoleClaim = "roles";
    public const string EconomyAdminRole = "economy-admin";
    /// <summary>Operations (review fix 2026-11-09): re-driving dead-lettered outbox rows and verification steps.</summary>
    public const string OpsAdminRole = "ops-admin";
    /// <summary>Spec game-analytics G13: reads the analytics aggregates and live tiles (ops-admin may too).</summary>
    public const string AnalyticsReaderRole = "analytics-reader";
    /// <summary>
    /// Spec economy-split E11: Runs' internal endpoints (<c>/internal/**</c>), held by the service accounts of other services
    /// (the verifier's <c>rpg-verifier</c>), never by a player.
    /// </summary>
    public const string RunsInternalRole = "runs-internal";
    /// <summary>
    /// Spec economy-split E8, E11 (review, 4a): Runs' run-status read (<c>GET /internal/v1/runs/{runId}</c>) only, held by
    /// Economy's <c>rpg-economy</c> for the orphan check. Not <see cref="RunsInternalRole"/>: Economy has no business reading
    /// step inputs (each read counts a verify attempt).
    /// </summary>
    public const string RunsStatusRole = "runs-status";
    /// <summary>Spec economy-split E11: Economy's internal endpoints (the run-start and fence calls), held by Runs' <c>rpg-runs</c>.</summary>
    public const string EconomyInternalRole = "economy-internal";

    /// <summary>
    /// JWT bearer validation against the realm (spec player-auth A9), with the 401 reasons counted (5) through the
    /// <see cref="IAuthMetrics"/> the service registers.
    /// </summary>
    public static void AddPlayerAuth(this IServiceCollection services)
    {
        services.AddOptions<AuthOptions>().BindConfiguration(AuthOptions.Section)
            .Validate<IHostEnvironment>((o, environment) => o.Problem(environment) is null,
                "Auth:Authority is missing or not allowed here (spec player-auth 3.3).")
            .ValidateOnStart();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthOptions>, IAuthMetrics>((jwt, auth, metrics) =>
            {
                var options = auth.Value;
                jwt.Authority = options.Issuer;
                if (!string.IsNullOrWhiteSpace(options.MetadataAddress))
                {
                    jwt.MetadataAddress = options.MetadataAddress;
                }

                jwt.Audience = options.Audience;
                jwt.RequireHttpsMetadata = options.RequireHttpsMetadata;
                jwt.MapInboundClaims = false;   // keep "sub", "preferred_username" and "roles" as issued
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = options.Issuer,
                    ValidAudience = options.Audience,
                    // RS256 only: an HS256 token signed with the public key, or alg none, is refused (algorithm confusion).
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = UsernameClaim,
                    RoleClaimType = RoleClaim,
                };
                jwt.Events = new JwtBearerEvents
                {
                    // Every table keys on a uuid player id: a token whose sub is not one is no player.
                    OnTokenValidated = context =>
                    {
                        if (!Guid.TryParse(context.Principal?.FindFirstValue(JwtRegisteredClaimNames.Sub), out _))
                        {
                            context.Fail("The token's sub is not a uuid.");
                        }

                        return Task.CompletedTask;
                    },
                    // Counted once per refused request: the challenge is the 401 (an anonymous endpoint never challenges).
                    OnChallenge = async context =>
                    {
                        var reason = Reason(context.AuthenticateFailure, context.Request.Headers.Authorization.Count > 0);
                        // The token handler swallows a failed key fetch and reports an unknown key; ask the configuration
                        // manager (it caches, and after a failure waits before fetching again) to tell the two apart.
                        if (reason == "bad_signature" && context.Options.ConfigurationManager is { } keys)
                        {
                            try
                            {
                                await keys.GetConfigurationAsync(context.HttpContext.RequestAborted);
                            }
                            catch (Exception e) when (e is not OperationCanceledException)
                            {
                                reason = "keys_unavailable";
                            }
                        }

                        metrics.AuthRejected(reason);
                    },
                };
            });
        services.AddAuthorization();
    }

    /// <summary>The <c>reason</c> label of <c>rpg.auth_rejected</c> (spec player-auth 5): a small fixed set.</summary>
    public static string Reason(Exception? failure, bool hadToken) => failure switch
    {
        null => hadToken ? "other" : "missing",
        SecurityTokenExpiredException => "expired",
        SecurityTokenInvalidIssuerException => "bad_issuer",
        SecurityTokenInvalidAudienceException => "bad_audience",
        SecurityTokenInvalidAlgorithmException => "bad_algorithm",
        SecurityTokenSignatureKeyNotFoundException or SecurityTokenInvalidSignatureException => "bad_signature",
        // The realm's discovery document or keys could not be fetched (IDX20803).
        InvalidOperationException => "keys_unavailable",
        _ => "other",
    };

    /// <summary>The caller of an endpoint that requires authorization (so the token was validated, its sub a uuid).</summary>
    public static Player Player(this ClaimsPrincipal user) =>
        new(Guid.Parse(user.FindFirstValue(JwtRegisteredClaimNames.Sub)!), user.FindFirstValue(UsernameClaim) ?? "");

    /// <summary>True when the token carries the economy-admin realm role (spec player-auth A8).</summary>
    public static bool IsEconomyAdmin(this ClaimsPrincipal user) => user.HasRealmRole(EconomyAdminRole);

    /// <summary>True when the token carries the ops-admin realm role.</summary>
    public static bool IsOpsAdmin(this ClaimsPrincipal user) => user.HasRealmRole(OpsAdminRole);

    /// <summary>Spec game-analytics G13: the analytics-reader realm role, or ops-admin (which may read too).</summary>
    public static bool IsAnalyticsReader(this ClaimsPrincipal user) =>
        user.HasRealmRole(AnalyticsReaderRole) || user.HasRealmRole(OpsAdminRole);

    /// <summary>Spec economy-split E11: the runs-internal realm role (a service account's).</summary>
    public static bool IsRunsInternal(this ClaimsPrincipal user) => user.HasRealmRole(RunsInternalRole);

    /// <summary>Spec economy-split E8, E11: the runs-status realm role (Economy's service account).</summary>
    public static bool IsRunsStatusReader(this ClaimsPrincipal user) => user.HasRealmRole(RunsStatusRole);

    /// <summary>Spec economy-split E11: the economy-internal realm role (Runs' service account).</summary>
    public static bool IsEconomyInternal(this ClaimsPrincipal user) => user.HasRealmRole(EconomyInternalRole);

    private static bool HasRealmRole(this ClaimsPrincipal user, string role) =>
        user.FindAll(RoleClaim).Any(c => c.Value == role);

    /// <summary>The caller's player id, or null for an anonymous request.</summary>
    public static Guid? PlayerIdOrNull(this ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true
        && Guid.TryParse(user.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id)
            ? id
            : null;
}
