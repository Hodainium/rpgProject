namespace Rpg.Contracts.Auth;

/// <summary>
/// GET /api/v1/auth/config (anonymous, spec player-auth A10): where and how the game signs in. The game knows only the
/// server's URL; the server names the identity provider its players use.
/// </summary>
/// <param name="Issuer">The Keycloak realm URL, e.g. <c>http://127.0.0.1:8080/realms/rpg</c>; the client reads its
/// <c>/.well-known/openid-configuration</c> for the authorize, token and revoke endpoints.</param>
/// <param name="ClientId">The public client the game signs in as, <c>rpg-game</c>.</param>
/// <param name="Scopes">The scopes to request: <c>openid</c> and <c>offline_access</c>.</param>
public sealed record AuthConfigResponse(string Issuer, string ClientId, IReadOnlyList<string> Scopes);
