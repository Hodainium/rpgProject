using Microsoft.Extensions.Options;
using Rpg.Contracts.Auth;

namespace Rpg.GameServerApi.Auth;

public static class AuthEndpoints
{
    /// <summary>GET /api/v1/auth/config (anonymous, spec player-auth A10).</summary>
    public static void MapAuthEndpoints(this WebApplication app) =>
        app.MapGet("/api/v1/auth/config", (IOptions<AuthOptions> options) =>
        {
            var auth = options.Value;
            return new AuthConfigResponse(auth.Issuer, auth.ClientId, AuthOptions.Scopes);
        });
}
