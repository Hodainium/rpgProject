using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Rpg.Hosting.Auth;

/// <summary>A confidential client's Keycloak settings (spec economy-split E11).</summary>
/// <param name="TokenEndpoint">The realm's token endpoint (<c>…/realms/{realm}/protocol/openid-connect/token</c>). Empty = no
/// token is sent (tests with a stand-in service; the real one refuses an anonymous request).</param>
public sealed record ClientCredentials(string TokenEndpoint, string ClientId, string ClientSecret);

/// <summary>The token endpoint refused or answered nothing usable.</summary>
public sealed class TokenException(string message) : Exception(message);

/// <summary>
/// A service's own token (spec economy-split E11): Keycloak client credentials, cached until shortly before it expires. Shared
/// by every service that calls another (the verifier asks Runs, Economy asks Runs). No token endpoint configured = no token.
/// </summary>
public class ClientCredentialsTokens(IHttpClientFactory clients, Func<ClientCredentials> settings, TimeProvider clock)
{
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CachedToken? _cached;   // one reference: never read half written by another caller

    /// <summary>The named HTTP client the token requests go through.</summary>
    public const string HttpClientName = "keycloak";

    public async Task<string?> GetAsync(CancellationToken ct)
    {
        var current = settings();
        if (string.IsNullOrWhiteSpace(current.TokenEndpoint))
        {
            return null;
        }

        if (_cached is { } cached && cached.Until > clock.GetUtcNow())
        {
            return cached.Token;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } again && again.Until > clock.GetUtcNow())
            {
                return again.Token;
            }

            using var response = await clients.CreateClient(HttpClientName).PostAsync(current.TokenEndpoint,
                new FormUrlEncodedContent([
                    new("grant_type", "client_credentials"), new("client_id", current.ClientId),
                    new("client_secret", current.ClientSecret),
                ]), ct);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new TokenException($"the token endpoint answered {(int)response.StatusCode}");
            }

            var token = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
            if (string.IsNullOrEmpty(token?.AccessToken))
            {
                throw new TokenException("the token endpoint answered no token");   // never cached: a call without one would 401
            }

            var lifetime = TimeSpan.FromSeconds(Math.Max(0, token.ExpiresIn));
            _cached = new CachedToken(token.AccessToken!, clock.GetUtcNow() + (lifetime > Margin * 2 ? lifetime - Margin : lifetime / 2));
            return token.AccessToken!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Drops the cached token (the called service refused it).</summary>
    public void Forget() => _cached = null;

    private sealed record CachedToken(string Token, DateTimeOffset Until);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
