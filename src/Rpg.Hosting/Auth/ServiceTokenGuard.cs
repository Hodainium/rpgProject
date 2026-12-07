using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;

namespace Rpg.Hosting.Auth;

/// <summary>
/// Spec player-auth A6 (economy-split PR 2, user 2026-12-06): the player realm also holds service clients (the verifier's
/// <c>rpg-verifier</c>), whose client-credentials tokens pass every bearer check a player's does (issuer, audience, a uuid
/// <c>sub</c>). Only a token issued to a player client (<see cref="AuthOptions.PlayerClients"/>, read from <c>azp</c>) is a
/// player's: any other token is refused 403 (code 1304) everywhere but <c>/internal/**</c>, whose endpoints check their own
/// role. An allowlist, not a list of service roles: a new service client is refused by default.
/// </summary>
public static class ServiceTokenGuard
{
    /// <summary>The client a Keycloak access token was issued to.</summary>
    public const string AuthorizedPartyClaim = "azp";

    /// <summary>Service-to-service endpoints: their own role check, never a player's.</summary>
    public static readonly PathString InternalPath = new("/internal");

    /// <summary>A token issued to one of the player clients.</summary>
    public static bool IsPlayerToken(this ClaimsPrincipal user, AuthOptions options) =>
        user.FindFirst(AuthorizedPartyClaim)?.Value is { } client && options.PlayerClients.Contains(client, StringComparer.Ordinal);

    /// <summary>
    /// Refused: an authenticated caller whose token is no player's, outside <c>/internal/**</c> (matched by path segments:
    /// <c>/internalx</c> is not under it). An anonymous request passes on (the endpoint's own authorization answers 401).
    /// </summary>
    public static bool Refuses(HttpContext context, AuthOptions options) =>
        context.User.Identity?.IsAuthenticated == true
        && !context.Request.Path.StartsWithSegments(InternalPath)
        && !context.User.IsPlayerToken(options);

    /// <summary>After <c>UseAuthorization</c>, before any endpoint runs.</summary>
    public static IApplicationBuilder UseServiceTokenGuard(this IApplicationBuilder app)
    {
        var options = app.ApplicationServices.GetRequiredService<IOptions<AuthOptions>>();
        return app.Use((context, next) => Refuses(context, options.Value)
            ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Service account",
                detail: "Only a token issued to a player client is a player's.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ServiceAccountNotAPlayer }).ExecuteAsync(context)
            : next(context));
    }
}
