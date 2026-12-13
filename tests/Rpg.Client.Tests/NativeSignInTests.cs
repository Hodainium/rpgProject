using System.Net;
using System.Net.Sockets;
using System.Text;
using Rpg.Client.Auth;

namespace Rpg.Client.Tests;

/// <summary>Spec player-auth 2.1, F8, F9: the loopback listener that receives the browser's answer.</summary>
public sealed class NativeSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> Query(string url) =>
        new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    /// <summary>Sends a raw GET to the listener and returns the status line's code.</summary>
    private static async Task<int> GetAsync(int port, string target)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"), Ct);
        using var reader = new StreamReader(stream);
        var status = await reader.ReadLineAsync(Ct);
        return int.Parse(status!.Split(' ')[1]);
    }

    /// <summary>Sends a raw GET to the listener and returns the whole answer (status line, headers and page).</summary>
    private static async Task<string> GetPageAsync(int port, string target)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"), Ct);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(Ct);   // Connection: close
    }

    /// <summary>
    /// Spec keycloak-theme Q2: every page the listener answers is the themed card with the "rpgDemo" header and its message,
    /// HTML-encoded and unchanged, and loads nothing: no stylesheet, script or URL, so the browser asks no other origin.
    /// </summary>
    [Fact]
    public async Task Pages_AreThemedInline_AndLoadNothing()
    {
        var idp = new FakeIdentity();
        using var pending = NativeSignIn.Begin(idp.Client(), ["openid"]);
        var query = Query(pending.AuthorizeUrl);
        idp.Answer = (_, _) => Task.FromResult(FakeIdentity.Tokens("rt-1", nonce: query["nonce"]));
        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(20), Ct);
        var state = Uri.EscapeDataString(query["state"]);

        var pages = new Dictionary<string, string>
        {
            ["Not found."] = await GetPageAsync(pending.Port, "/favicon.ico"),
            ["This sign-in link is not the one the game is waiting for."] = await GetPageAsync(pending.Port, "/callback?code=x&state=wrong"),
            ["The sign-in answer had no code."] = await GetPageAsync(pending.Port, $"/callback?state={state}"),
            ["Signed in. You can return to the game."] = await GetPageAsync(pending.Port, $"/callback?code=c&state={state}"),
        };
        await completing;

        foreach (var (message, answer) in pages)
        {
            var html = answer[(answer.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
            Assert.Contains($"<p>{WebUtility.HtmlEncode(message)}</p>", html);
            Assert.Contains("<h1>rpgDemo</h1>", html);
            Assert.Contains("class=\"card\"", html);
            Assert.Contains("#3a4fb8", html);   // the window gradient's top stop
            Assert.DoesNotContain("http", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("//", html);
            Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("url(", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("@import", html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Begin_BuildsAPkceRequestOnABoundLoopbackPort()
    {
        var idp = new FakeIdentity();
        using var pending = NativeSignIn.Begin(idp.Client(), ["openid", "offline_access"]);

        var query = Query(pending.AuthorizeUrl);
        Assert.StartsWith(FakeIdentity.Endpoints.Authorization + "?", pending.AuthorizeUrl);
        Assert.Equal($"http://127.0.0.1:{pending.Port}/callback", query["redirect_uri"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("openid offline_access", query["scope"]);
        Assert.False(query.ContainsKey("kc_idp_hint"));
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("login", query["prompt"]);   // never the browser's remembered account (review fix 2026-12-05)
        Assert.NotEqual(query["state"], query["nonce"]);
        Assert.True(pending.Port > 0);
    }

    /// <summary>F8: a request with the wrong state is refused and the real answer still completes the sign-in; the code is
    /// exchanged with the verifier whose challenge was sent.</summary>
    [Fact]
    public async Task Complete_IgnoresForeignCallbacks_ThenExchangesTheCode()
    {
        var idp = new FakeIdentity();
        using var pending = NativeSignIn.Begin(idp.Client(), ["openid"]);
        var query = Query(pending.AuthorizeUrl);
        idp.Answer = (_, _) => Task.FromResult(FakeIdentity.Tokens("rt-1", nonce: query["nonce"]));

        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(404, await GetAsync(pending.Port, "/favicon.ico"));
        Assert.Equal(400, await GetAsync(pending.Port, "/callback?code=evil&state=wrong"));
        Assert.Equal(400, await GetAsync(pending.Port, $"/callback?state={Uri.EscapeDataString(query["state"])}"));
        Assert.False(completing.IsCompleted);
        Assert.Equal(200, await GetAsync(pending.Port, $"/callback?code=good-code&state={Uri.EscapeDataString(query["state"])}"));

        var tokens = await completing;
        Assert.Equal("rt-1", tokens.RefreshToken);
        var exchange = Assert.Single(idp.Requests);
        Assert.Equal("good-code", exchange["code"]);
        Assert.Equal("authorization_code", exchange["grant_type"]);
        Assert.Equal(query["code_challenge"], Pkce.Challenge(exchange["code_verifier"]));
        Assert.Equal(pending.RedirectUri, exchange["redirect_uri"]);
    }

    [Fact]
    public async Task Complete_WrongNonce_IsRejected()
    {
        var idp = new FakeIdentity { Answer = (_, _) => Task.FromResult(FakeIdentity.Tokens("rt-1", nonce: "someone-else")) };
        using var pending = NativeSignIn.Begin(idp.Client(), ["openid"]);
        var state = Query(pending.AuthorizeUrl)["state"];

        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(20), Ct);
        await GetAsync(pending.Port, $"/callback?code=c&state={Uri.EscapeDataString(state)}");

        var error = await Assert.ThrowsAsync<AuthException>(() => completing);
        Assert.Equal(AuthFailure.Rejected, error.Failure);
    }

    [Fact]
    public async Task Complete_ErrorAnswer_IsCancelled()
    {
        using var pending = NativeSignIn.Begin(new FakeIdentity().Client(), ["openid"]);
        var state = Query(pending.AuthorizeUrl)["state"];

        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(20), Ct);
        await GetAsync(pending.Port, $"/callback?error=access_denied&state={Uri.EscapeDataString(state)}");

        Assert.Equal(AuthFailure.Cancelled, (await Assert.ThrowsAsync<AuthException>(() => completing)).Failure);
    }

    [Fact]
    public async Task Complete_NoAnswer_TimesOut_AndClosesThePort()
    {
        using var pending = NativeSignIn.Begin(new FakeIdentity().Client(), ["openid"]);

        var error = await Assert.ThrowsAsync<AuthException>(() => pending.CompleteAsync(TimeSpan.FromMilliseconds(300), Ct));

        Assert.Equal(AuthFailure.TimedOut, error.Failure);
        await Assert.ThrowsAnyAsync<SocketException>(() => GetAsync(pending.Port, "/callback"));
    }

    [Fact]
    public async Task Cancel_EndsTheWait()
    {
        using var pending = NativeSignIn.Begin(new FakeIdentity().Client(), ["openid"]);
        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(20), Ct);

        pending.Cancel();

        Assert.Equal(AuthFailure.Cancelled, (await Assert.ThrowsAsync<AuthException>(() => completing)).Failure);
    }

    /// <summary>A connection that is reset mid-request is skipped; the real answer still completes (review fix 2026-12-04).</summary>
    [Fact]
    public async Task Complete_ResetConnection_IsSkipped()
    {
        var idp = new FakeIdentity();
        using var pending = NativeSignIn.Begin(idp.Client(), ["openid"]);
        var query = Query(pending.AuthorizeUrl);
        idp.Answer = (_, _) => Task.FromResult(FakeIdentity.Tokens("rt-1", nonce: query["nonce"]));
        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(20), Ct);

        using (var reset = new TcpClient())
        {
            await reset.ConnectAsync(IPAddress.Loopback, pending.Port, Ct);
            await reset.GetStream().WriteAsync("GET /call"u8.ToArray(), Ct);
            reset.Client.LingerState = new LingerOption(true, 0);   // close with RST
        }

        Assert.Equal(200, await GetAsync(pending.Port, $"/callback?code=c&state={Uri.EscapeDataString(query["state"])}"));
        Assert.Equal("rt-1", (await completing).RefreshToken);
    }

    /// <summary>A connection that never sends a request (a browser's preconnect) does not hold up the real answer: each
    /// connection is read on its own (review fix 2026-12-05; before, the answer waited out the idle one's 10 s).</summary>
    [Fact]
    public async Task Complete_SilentConnection_DoesNotDelayTheRealAnswer()
    {
        var idp = new FakeIdentity();
        using var pending = NativeSignIn.Begin(idp.Client(), ["openid"]);
        var query = Query(pending.AuthorizeUrl);
        idp.Answer = (_, _) => Task.FromResult(FakeIdentity.Tokens("rt-1", nonce: query["nonce"]));
        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(40), Ct);

        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, pending.Port, Ct);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var answer = GetAsync(pending.Port, $"/callback?code=c&state={Uri.EscapeDataString(query["state"])}");

        Assert.Equal(200, await answer);
        Assert.Equal("rt-1", (await completing).RefreshToken);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the answer took {clock.Elapsed}");
    }

    /// <summary>Cancel while the code is being exchanged ends the sign-in as Cancelled (review fix 2026-12-05).</summary>
    [Fact]
    public async Task Cancel_DuringTheExchange_IsCancelled()
    {
        var idp = new FakeIdentity();
        using var pending = NativeSignIn.Begin(idp.Client(), ["openid"]);
        var query = Query(pending.AuthorizeUrl);
        var exchanging = new TaskCompletionSource();
        idp.Answer = async (_, ct) =>
        {
            exchanging.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };
        var completing = pending.CompleteAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Equal(200, await GetAsync(pending.Port, $"/callback?code=c&state={Uri.EscapeDataString(query["state"])}"));
        await exchanging.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        pending.Cancel();
        Assert.Equal(AuthFailure.Cancelled, (await Assert.ThrowsAsync<AuthException>(() => completing)).Failure);
    }
}
