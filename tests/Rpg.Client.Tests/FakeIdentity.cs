using System.Net;
using System.Text;
using System.Text.Json;
using Rpg.Client.Auth;

namespace Rpg.Client.Tests;

/// <summary>A token endpoint in a handler: each test says what it answers.</summary>
internal sealed class FakeIdentity : HttpMessageHandler
{
    public static readonly OidcEndpoints Endpoints = new("https://id.test/realms/rpg",
        "https://id.test/realms/rpg/protocol/openid-connect/auth", "https://id.test/realms/rpg/protocol/openid-connect/token",
        "https://id.test/realms/rpg/protocol/openid-connect/revoke");

    public Func<Dictionary<string, string>, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } =
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

    public List<Dictionary<string, string>> Requests { get; } = [];

    public OidcClient Client(TimeSpan? timeout = null) => new(new HttpClient(this), Endpoints, "rpg-game", timeout: timeout);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = request.Content is null
            ? []
            : (await request.Content.ReadAsStringAsync(ct)).Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p.ElementAtOrDefault(1) ?? ""));
        form["_url"] = request.RequestUri!.ToString();
        lock (Requests)
        {
            Requests.Add(form);
        }

        return await Answer(form, ct);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    /// <summary>An unsigned JWT with the given claims (the client never checks signatures; the server does).</summary>
    public static string Jwt(Dictionary<string, object> claims) =>
        "e30." + Pkce.Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims)) + ".sig";

    public static HttpResponseMessage Tokens(string refreshToken, string subject = "11111111-2222-3333-4444-555555555555",
        string username = "alice", string? nonce = null)
    {
        var body = new Dictionary<string, object>
        {
            ["access_token"] = Jwt(new() { ["sub"] = subject, ["preferred_username"] = username }),
            ["refresh_token"] = refreshToken,
            ["expires_in"] = 300,
        };
        if (nonce is not null)
        {
            body["id_token"] = Jwt(new() { ["sub"] = subject, ["nonce"] = nonce });
        }

        return Json(HttpStatusCode.OK, body);
    }
}
