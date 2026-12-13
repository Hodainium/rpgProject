using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;

namespace Rpg.GameServerApi.Tests.Infrastructure;

/// <summary>
/// Spec player-auth 6.2: a real Keycloak (the pinned image) with the committed realm files imported, for the tests that must
/// prove the real path (PKCE, rotation and reuse, keys). Bound to a fixed free host port so the hostname, and with
/// it every token's <c>iss</c>, is known before the start (KC_HOSTNAME, as in the compose file). A Mailpit beside it (the
/// compose file's image, on a network of their own as <c>mailpit</c>, the realms' SMTP host) catches the verification and
/// reset mails (A11).
/// </summary>
public sealed class KeycloakFixture : IAsyncLifetime
{
    public const string Image = "quay.io/keycloak/keycloak:26.8.2";
    public const string MailpitImage = "axllent/mailpit:v1.34.1";
    private INetwork? _network;
    private IContainer? _mailpit;
    private IContainer? _container;

    public int Port { get; private set; }

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public string TestRealm => BaseUrl + "/realms/rpg-test";

    public IContainer Container => _container ?? throw new InvalidOperationException("Keycloak is not started.");

    /// <summary>Mailpit's web API (<c>/api/v1/...</c>).</summary>
    public string MailpitUrl { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        Port = FreePort();
        _network = new NetworkBuilder().Build();
        await _network.CreateAsync();
        _mailpit = new ContainerBuilder(MailpitImage)
            .WithNetwork(_network)
            .WithNetworkAliases("mailpit")
            .WithPortBinding(8025, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8025).ForPath("/api/v1/info")))
            .Build();
        await _mailpit.StartAsync();
        MailpitUrl = $"http://127.0.0.1:{_mailpit.GetMappedPublicPort(8025)}";
        _container = new ContainerBuilder(Image)
            .WithNetwork(_network)
            .WithCommand("start-dev", "--import-realm")
            .WithPortBinding(Port, 8080)
            .WithPortBinding(9000, assignRandomHostPort: true)
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", "admin")
            .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", "admin")
            .WithEnvironment("KC_HOSTNAME", BaseUrl)
            .WithEnvironment("KC_HOSTNAME_BACKCHANNEL_DYNAMIC", "true")
            .WithEnvironment("KC_HEALTH_ENABLED", "true")
            .WithResourceMapping(new DirectoryInfo(RealmsDirectory()), "/opt/keycloak/data/import/")
            .WithResourceMapping(new DirectoryInfo(ThemeDirectory()), "/opt/keycloak/themes/rpg/")   // spec keycloak-theme K8
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9000).ForPath("/health/ready")))
            .Build();
        await _container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        if (_mailpit is not null)
        {
            await _mailpit.DisposeAsync();
        }

        if (_network is not null)
        {
            await _network.DisposeAsync();
        }
    }

    /// <summary>
    /// The newest mail to <paramref name="to"/> whose subject contains <paramref name="subject"/>, waited for up to 30 s, and
    /// the first realm link in its text (the verification or reset action link).
    /// </summary>
    public async Task<string> MailLinkAsync(HttpClient http, string to, string subject, CancellationToken ct)
    {
        for (var tries = 0; tries < 60; tries++)
        {
            var found = await http.GetFromJsonAsync<JsonObject>(
                $"{MailpitUrl}/api/v1/search?query={Uri.EscapeDataString($"to:\"{to}\" subject:\"{subject}\"")}", ct);
            if (found?["messages"] is JsonArray { Count: > 0 } messages)
            {
                var id = (string)messages[0]!["ID"]!;
                var message = await http.GetFromJsonAsync<JsonObject>($"{MailpitUrl}/api/v1/message/{id}", ct);
                var text = (string?)message?["Text"] ?? "";
                var link = Regex.Match(text, Regex.Escape(BaseUrl) + @"/realms/[^\s""<>]+");
                return link.Success ? link.Value : throw new InvalidOperationException($"No realm link in the mail:\n{text}");
            }

            await Task.Delay(500, ct);
        }

        throw new InvalidOperationException($"No mail to {to} with \"{subject}\" arrived.");
    }

    /// <summary>A master-realm admin token (admin-cli), for the admin API calls tests make (key rotation).</summary>
    public async Task<string> AdminTokenAsync(HttpClient http, CancellationToken ct)
    {
        using var response = await http.PostAsync(BaseUrl + "/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password", ["client_id"] = "admin-cli", ["username"] = "admin", ["password"] = "admin",
            }), ct);
        response.EnsureSuccessStatusCode();
        return (string)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))!["access_token"]!;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string RealmsDirectory() => Path.Combine(RepoRoot(), "infra", "keycloak", "realms");

    /// <summary>Spec keycloak-theme K8: the committed login theme, named <c>rpg</c> by both realms.</summary>
    private static string ThemeDirectory() => Path.Combine(RepoRoot(), "infra", "keycloak", "themes", "rpg");

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Rpg.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found.");
    }
}

/// <summary>
/// A minimal browser for Keycloak's login pages: keeps cookies, follows redirects by hand, fills the page's one form. Stops at
/// a redirect to <c>stopAt</c> (the game's loopback callback) and delivers it to the listener like the real browser would.
/// Cookies are kept by hand: Keycloak marks them Secure, which browsers still send to http://127.0.0.1 (a secure context)
/// and <see cref="CookieContainer"/> does not.
/// </summary>
public sealed partial class TestBrowser : IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly Dictionary<(string Name, string Path), string> _cookies = [];

    public string Url { get; private set; } = "";

    public string Page { get; private set; } = "";

    /// <summary>True once a redirect reached the callback (it was delivered to the listener).</summary>
    public bool ReachedCallback { get; private set; }

    public Task OpenAsync(string url, string stopAt, CancellationToken ct) => GoAsync(HttpMethod.Get, url, null, stopAt, ct);

    /// <summary>Submits the page's form with its own inputs, overridden by <paramref name="fields"/>.</summary>
    public Task SubmitAsync(Dictionary<string, string> fields, string stopAt, CancellationToken ct)
    {
        var action = WebUtility.HtmlDecode(FormAction().Match(Page) is { Success: true } m
            ? m.Groups[1].Value
            : throw new InvalidOperationException($"No form on {Url}:\n{Page[..Math.Min(Page.Length, 2000)]}"));
        var values = Inputs();
        foreach (var (key, value) in fields)
        {
            values[key] = value;
        }

        return GoAsync(HttpMethod.Post, new Uri(new Uri(Url), action).ToString(), values, stopAt, ct);
    }

    /// <summary>Follows the page's first link whose href contains <paramref name="hrefPart"/> (Register, Forgot password).</summary>
    public Task FollowAsync(string hrefPart, string stopAt, CancellationToken ct)
    {
        foreach (Match link in HrefAttribute().Matches(Page))
        {
            var href = WebUtility.HtmlDecode(link.Groups[1].Value);
            if (href.Contains(hrefPart, StringComparison.Ordinal))
            {
                return GoAsync(HttpMethod.Get, new Uri(new Uri(Url), href).ToString(), null, stopAt, ct);
            }
        }

        throw new InvalidOperationException($"No link with '{hrefPart}' on {Url}:\n{Page[..Math.Min(Page.Length, 2000)]}");
    }

    /// <summary>Whether the page has a form to submit.</summary>
    public bool HasForm => FormAction().IsMatch(Page);

    /// <summary>The page form's named inputs and their values.</summary>
    public Dictionary<string, string> Inputs()
    {
        var values = new Dictionary<string, string>();
        foreach (Match input in InputTag().Matches(Page))
        {
            var tag = input.Value;
            var name = NameAttribute().Match(tag);
            if (name.Success)
            {
                var value = ValueAttribute().Match(tag);
                values[WebUtility.HtmlDecode(name.Groups[1].Value)] = value.Success ? WebUtility.HtmlDecode(value.Groups[1].Value) : "";
            }
        }

        return values;
    }

    private async Task GoAsync(HttpMethod method, string url, Dictionary<string, string>? form, string stopAt, CancellationToken ct)
    {
        for (var hop = 0; hop < 20; hop++)
        {
            if (url.StartsWith(stopAt, StringComparison.Ordinal))
            {
                using var plain = new HttpClient();
                using var delivered = await plain.GetAsync(url, ct);
                Url = url;
                Page = await delivered.Content.ReadAsStringAsync(ct);
                ReachedCallback = true;
                return;
            }

            using var request = new HttpRequestMessage(method, url);
            if (form is not null)
            {
                request.Content = new FormUrlEncodedContent(form);
            }

            var path = new Uri(url).AbsolutePath;
            var sent = _cookies.Where(c => path.StartsWith(c.Key.Path, StringComparison.Ordinal))
                .Select(c => $"{c.Key.Name}={c.Value}").ToList();
            if (sent.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", sent));
            }

            using var response = await _http.SendAsync(request, ct);
            Remember(response);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307)
            {
                url = new Uri(new Uri(url), response.Headers.Location!).ToString();
                method = HttpMethod.Get;
                form = null;
                continue;
            }

            Url = url;
            Page = await response.Content.ReadAsStringAsync(ct);
            return;
        }

        throw new InvalidOperationException("Too many redirects.");
    }

    private void Remember(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var headers))
        {
            return;
        }

        foreach (var header in headers)
        {
            var parts = header.Split(';');
            var pair = parts[0].Split('=', 2);
            var attributes = parts.Skip(1).Select(a => a.Trim()).ToList();
            var path = attributes.FirstOrDefault(a => a.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))?[5..] ?? "/";
            var key = (pair[0].Trim(), path);
            var value = pair.Length > 1 ? pair[1] : "";
            if (value.Length == 0 || attributes.Any(a => a.Equals("Max-Age=0", StringComparison.OrdinalIgnoreCase)))
            {
                _cookies.Remove(key);
            }
            else
            {
                _cookies[key] = value;
            }
        }
    }

    public void Dispose() => _http.Dispose();

    [GeneratedRegex("<form[^>]*action=\"([^\"]+)\"")]
    private static partial Regex FormAction();

    [GeneratedRegex("href=\"([^\"]+)\"")]
    private static partial Regex HrefAttribute();

    [GeneratedRegex("<input[^>]*>")]
    private static partial Regex InputTag();

    [GeneratedRegex("name=\"([^\"]+)\"")]
    private static partial Regex NameAttribute();

    [GeneratedRegex("value=\"([^\"]*)\"")]
    private static partial Regex ValueAttribute();
}
