using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>A token for a test player: send <c>AccessToken</c>; <c>PlayerId</c> is its <c>sub</c>.</summary>
public sealed record TestToken(string AccessToken, DateTimeOffset ExpiresAt, string PlayerId);

/// <summary>
/// Spec player-auth A13: most API tests sign Keycloak-shaped tokens (RS256, <c>iss</c>, <c>aud rpg-api</c>, <c>sub</c>,
/// <c>preferred_username</c>, <c>roles</c>) with an in-process RSA key that <see cref="ApiFactory"/> gives the API in place
/// of the realm's JWKS. Validation is otherwise the real path; <c>KeycloakAuthTests</c> proves it against a real Keycloak.
/// </summary>
public static class TestTokens
{
    /// <summary>An https issuer outside the test realm, so the same tokens work in a Production-environment factory.</summary>
    public const string Issuer = "https://keycloak.test/realms/rpg";
    public const string Audience = "rpg-api";

    /// <summary>The key the API trusts in tests.</summary>
    public static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "test-key-1" };

    /// <summary>A key the API does not trust (same kid shape, different key).</summary>
    public static readonly RsaSecurityKey OtherKey = new(RSA.Create(2048)) { KeyId = "test-key-other" };

    /// <summary>A stable test player id per name (a name-based uuid, as the old dev tokens had; Keycloak ids are random).</summary>
    public static Guid IdOf(string name)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes("rpg-test-player|" + name), hash);
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);  // version 8
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);  // RFC 9562 variant
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>A token for <paramref name="name"/>: its id is <paramref name="playerId"/> when given (an API factory's own), else <see cref="IdOf"/>.</summary>
    public static TestToken Issue(string name, IReadOnlyList<string>? roles = null, TimeSpan? lifetime = null,
        string client = "rpg-game", Guid? playerId = null)
    {
        var expires = DateTimeOffset.UtcNow + (lifetime ?? TimeSpan.FromMinutes(30));
        var id = (playerId ?? IdOf(name)).ToString("D");
        var token = Create(id, name.ToLowerInvariant(), roles ?? [], expires: expires.UtcDateTime, client: client);
        return new TestToken(token, expires, id);
    }

    /// <summary>A token with any of its parts changed (for the validation tests).</summary>
    public static string Create(string? subject, string username, IEnumerable<string> roles, DateTime? expires = null,
        DateTime? notBefore = null, string issuer = Issuer, string? audience = Audience, SigningCredentials? signing = null,
        string? client = "rpg-game")
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object> { ["preferred_username"] = username, ["typ"] = "Bearer" };
        if (client is not null)
        {
            claims["azp"] = client;   // the client the token was issued to (spec player-auth A6: only player clients' are players)
        }
        if (subject is not null)
        {
            claims["sub"] = subject;
        }

        var roleList = roles.ToArray();
        if (roleList.Length > 0)
        {
            claims["roles"] = roleList;
        }

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Claims = claims,
            IssuedAt = (notBefore ?? now).AddSeconds(-1),
            NotBefore = notBefore ?? now.AddSeconds(-1),
            Expires = expires ?? now.AddMinutes(30),
            SigningCredentials = signing ?? new SigningCredentials(Key, SecurityAlgorithms.RsaSha256),
        });
    }
}
