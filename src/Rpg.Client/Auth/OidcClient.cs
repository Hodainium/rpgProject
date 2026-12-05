using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rpg.Client.Auth;

/// <summary>The realm's endpoints, from its discovery document (OpenID Connect Discovery).</summary>
public sealed record OidcEndpoints(string Issuer, string Authorization, string Token, string Revocation);

/// <summary>
/// What the game keeps after signing in (spec player-auth 3.2). <see cref="Subject"/> and <see cref="Username"/> are read
/// from the access token's payload for display only; the server never trusts them from the client.
/// </summary>
public sealed record TokenSet(string AccessToken, string RefreshToken, DateTimeOffset AccessExpiresAt, string Subject,
    string Username);

/// <summary>
/// The OAuth calls of a client against one realm (RFC 6749, RFC 7009): code exchange, refresh, password and client
/// credentials grants (test realm only, <c>Rpg.Client.Testing</c>), revoke. Every call has one <b>total</b> timeout, from
/// connecting to the last byte of the body (spec player-auth A5: it bounds how long the token file's lock is held).
/// </summary>
public sealed class OidcClient(HttpClient http, OidcEndpoints endpoints, string clientId, string? clientSecret = null,
    TimeSpan? timeout = null, TimeProvider? clock = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    public OidcEndpoints Endpoints { get; } = endpoints;
    public string ClientId { get; } = clientId;

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Reads <c>{issuer}/.well-known/openid-configuration</c>.</summary>
    public static async Task<OidcEndpoints> DiscoverAsync(HttpClient http, string issuer, CancellationToken ct = default,
        TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            using var response = await http.GetAsync(issuer.TrimEnd('/') + "/.well-known/openid-configuration", cts.Token)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is >= 400 and < 500)
            {
                // A wrong realm or path is a configuration error, not an outage (review fix 2026-12-05): refuse, don't retry.
                throw new AuthException(AuthFailure.Rejected, $"The realm {issuer} has no discovery document (HTTP {status}).");
            }

            response.EnsureSuccessStatusCode();   // 5xx: unreachable, retried
            DiscoveryDocument? document;
            try
            {
                document = await response.Content.ReadFromJsonAsync<DiscoveryDocument>(cts.Token).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                throw new AuthException(AuthFailure.Rejected, $"The realm {issuer} answered with something other than JSON.", ex);
            }

            if (document?.AuthorizationEndpoint is null || document.TokenEndpoint is null || document.Issuer is null)
            {
                throw new AuthException(AuthFailure.Rejected, "The realm's discovery document is incomplete.");
            }

            if (document.Issuer != issuer.TrimEnd('/'))
            {
                // OpenID Connect Discovery 4.3: the document must name the issuer it was fetched for.
                throw new AuthException(AuthFailure.Rejected, $"The discovery document names another issuer ({document.Issuer}).");
            }

            var endpoints = new OidcEndpoints(document.Issuer, document.AuthorizationEndpoint, document.TokenEndpoint,
                document.RevocationEndpoint ?? document.TokenEndpoint.Replace("/token", "/revoke", StringComparison.Ordinal));
            foreach (var endpoint in new[] { endpoints.Issuer, endpoints.Authorization, endpoints.Token, endpoints.Revocation })
            {
                // The authorize URL goes to the system browser and the token endpoints get refresh tokens: https only, or http on
                // the loopback (the local Keycloak). Security review 2026-12-05.
                if (!SafeEndpoint(endpoint))
                {
                    throw new AuthException(AuthFailure.Rejected, $"The realm's endpoint {endpoint} is neither https nor loopback http.");
                }
            }

            return endpoints;
        }
        catch (Exception ex) when (Unreachable(ex, ct))
        {
            throw new AuthException(AuthFailure.IdentityUnreachable, "The identity provider did not answer.", ex);
        }
    }

    /// <summary>An absolute https URL, or http on a loopback host.</summary>
    public static bool SafeEndpoint(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>Exchanges an authorization code (with its PKCE verifier) for tokens; returns the id token too, for the nonce.</summary>
    public async Task<(TokenSet Tokens, string? IdToken)> ExchangeCodeAsync(string code, string redirectUri, string verifier,
        CancellationToken ct = default)
    {
        var response = await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri, ["code_verifier"] = verifier,
        }, refreshing: false, ct).ConfigureAwait(false);
        return (ToTokenSet(response), response.IdToken);
    }

    /// <summary>A refresh. <c>invalid_grant</c> is <see cref="AuthFailure.SignInExpired"/>; no answer is
    /// <see cref="AuthFailure.IdentityUnreachable"/>.</summary>
    public async Task<TokenSet> RefreshAsync(string refreshToken, CancellationToken ct = default) =>
        ToTokenSet(await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken,
        }, refreshing: true, ct).ConfigureAwait(false));

    /// <summary>The password grant (only the test realm's <c>rpg-dev-tools</c> client allows it, spec player-auth A6).</summary>
    public async Task<TokenSet> PasswordAsync(string username, string password, string scope, CancellationToken ct = default) =>
        ToTokenSet(await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "password", ["username"] = username, ["password"] = password, ["scope"] = scope,
        }, refreshing: false, ct).ConfigureAwait(false));

    /// <summary>The client credentials grant: the client's service-account access token and when it expires.</summary>
    public async Task<(string AccessToken, DateTimeOffset ExpiresAt)> ClientCredentialsAsync(string scope, CancellationToken ct = default)
    {
        var response = await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["scope"] = scope,
        }, refreshing: false, ct).ConfigureAwait(false);
        return (response.AccessToken!, _clock.GetUtcNow().AddSeconds(response.ExpiresIn));
    }

    /// <summary>Revokes a refresh token (RFC 7009, best effort): true when the provider confirmed it.</summary>
    public async Task<bool> RevokeAsync(string refreshToken, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        try
        {
            using var response = await http.PostAsync(Endpoints.Revocation, Form(new Dictionary<string, string>
            {
                ["token"] = refreshToken, ["token_type_hint"] = "refresh_token",
            }), cts.Token).ConfigureAwait(false);
            await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (Unreachable(ex, ct))
        {
            return false;
        }
    }

    private async Task<TokenResponse> PostTokenAsync(Dictionary<string, string> form, bool refreshing, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_timeout);
        string body;
        HttpStatusCode status;
        try
        {
            using var response = await http.PostAsync(Endpoints.Token, Form(form), cts.Token).ConfigureAwait(false);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);   // inside the same deadline
        }
        catch (Exception ex) when (Unreachable(ex, ct))
        {
            throw new AuthException(AuthFailure.IdentityUnreachable, "The identity provider did not answer.", ex);
        }

        if ((int)status >= 500)
        {
            throw new AuthException(AuthFailure.IdentityUnreachable, $"The identity provider answered {(int)status}.");
        }

        TokenResponse? parsed = null;
        try
        {
            parsed = JsonSerializer.Deserialize<TokenResponse>(body);
        }
        catch (JsonException)
        {
            // Not JSON: handled below as a refusal.
        }

        if (status == HttpStatusCode.OK && parsed?.AccessToken is not null)
        {
            return parsed;
        }

        var error = parsed?.Error ?? "unexpected_response";
        var kind = refreshing && error == "invalid_grant" ? AuthFailure.SignInExpired : AuthFailure.Rejected;
        throw new AuthException(kind, $"The identity provider refused: {error} {parsed?.ErrorDescription}".TrimEnd());
    }

    private FormUrlEncodedContent Form(Dictionary<string, string> form)
    {
        form["client_id"] = ClientId;
        if (clientSecret is not null)
        {
            form["client_secret"] = clientSecret;
        }

        return new FormUrlEncodedContent(form);
    }

    private TokenSet ToTokenSet(TokenResponse response)
    {
        var claims = JwtPayload.Read(response.AccessToken!);
        return new TokenSet(response.AccessToken!, response.RefreshToken ?? "", _clock.GetUtcNow().AddSeconds(response.ExpiresIn),
            claims.GetValueOrDefault("sub") ?? "", claims.GetValueOrDefault("preferred_username") ?? "");
    }

    /// <summary>No answer: a network error, or our own deadline (not the caller's cancellation).</summary>
    private static bool Unreachable(Exception ex, CancellationToken caller) =>
        ex is HttpRequestException or IOException || (ex is OperationCanceledException && !caller.IsCancellationRequested);

    private sealed record DiscoveryDocument(
        [property: JsonPropertyName("issuer")] string? Issuer,
        [property: JsonPropertyName("authorization_endpoint")] string? AuthorizationEndpoint,
        [property: JsonPropertyName("token_endpoint")] string? TokenEndpoint,
        [property: JsonPropertyName("revocation_endpoint")] string? RevocationEndpoint);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("id_token")] string? IdToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? ErrorDescription);
}

/// <summary>Reads a JWT's payload without checking it (display values and the id token's nonce; the server validates).</summary>
public static class JwtPayload
{
    public static Dictionary<string, string> Read(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return [];
        }

        try
        {
            var segment = parts[1].Replace('-', '+').Replace('_', '/');
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(segment.PadRight(segment.Length + (4 - segment.Length % 4) % 4, '=')));
            using var document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateObject()
                .Where(p => p.Value.ValueKind is JsonValueKind.String)
                .ToDictionary(p => p.Name, p => p.Value.GetString()!);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            return [];
        }
    }
}
