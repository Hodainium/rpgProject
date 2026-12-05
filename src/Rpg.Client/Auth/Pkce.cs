using System.Security.Cryptography;
using System.Text;

namespace Rpg.Client.Auth;

/// <summary>Proof Key for Code Exchange (RFC 7636) with the S256 method (spec player-auth A4).</summary>
public static class Pkce
{
    /// <summary>A code verifier: 32 random bytes, base64url without padding (43 characters).</summary>
    public static string NewVerifier() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>The S256 challenge of <paramref name="verifier"/>: base64url(SHA-256(ASCII(verifier))).</summary>
    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>A random value for <c>state</c> or <c>nonce</c>.</summary>
    public static string NewRandom() => Base64Url(RandomNumberGenerator.GetBytes(24));

    public static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
