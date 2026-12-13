using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Rpg.Client.Auth;

/// <summary>
/// The game's sign-in (spec player-auth A4, 2.1): OAuth 2.0 authorization code with PKCE (S256) through the system browser
/// and a loopback redirect (RFC 8252). <see cref="Begin"/> listens on 127.0.0.1 on a port the OS picks and builds the
/// authorize URL; the caller opens it in the browser and awaits <see cref="PendingSignIn.CompleteAsync"/>.
/// </summary>
public static class NativeSignIn
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    public static PendingSignIn Begin(OidcClient client, IReadOnlyList<string> scopes)
    {
        // Port 0 first, then the URL from the bound port: the port cannot be taken in between (F9).
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var redirectUri = $"http://127.0.0.1:{port}/callback";
        var verifier = Pkce.NewVerifier();
        var state = Pkce.NewRandom();
        var nonce = Pkce.NewRandom();
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = client.ClientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = string.Join(' ', scopes),
            ["code_challenge"] = Pkce.Challenge(verifier),
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["nonce"] = nonce,
            // Always the sign-in form (review fix 2026-12-05): the browser's Keycloak session cookie would otherwise sign the
            // same account straight back in after Sign out or a refused WrongAccount, with no way to pick another.
            ["prompt"] = "login",
        };

        var url = client.Endpoints.Authorization + "?" +
                  string.Join('&', query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        return new PendingSignIn(listener, client, url, redirectUri, port, verifier, state, nonce);
    }
}

/// <summary>A sign-in waiting for the browser to come back to the loopback listener.</summary>
public sealed class PendingSignIn : IDisposable
{
    private const int MaxRequestBytes = 8192;
    private readonly TcpListener _listener;
    private readonly OidcClient _client;
    private readonly string _verifier;
    private readonly string _state;
    private readonly string _nonce;
    private readonly CancellationTokenSource _cancel = new();
    private int _stopped;

    internal PendingSignIn(TcpListener listener, OidcClient client, string authorizeUrl, string redirectUri, int port,
        string verifier, string state, string nonce)
    {
        _listener = listener;
        _client = client;
        AuthorizeUrl = authorizeUrl;
        RedirectUri = redirectUri;
        Port = port;
        _verifier = verifier;
        _state = state;
        _nonce = nonce;
    }

    /// <summary>Open this in the system browser.</summary>
    public string AuthorizeUrl { get; }

    public string RedirectUri { get; }
    public int Port { get; }

    /// <summary>
    /// Waits for the one valid callback (F8): a request with the wrong <c>state</c> is refused and the wait goes on; an
    /// <c>error=</c> ends it (<see cref="AuthFailure.Cancelled"/>); so does the timeout (<see cref="AuthFailure.TimedOut"/>)
    /// and <see cref="Cancel"/>. On a code, the listener closes and the code is exchanged with the PKCE verifier; the id
    /// token's nonce must match. Each connection is read on its own task (review fix 2026-12-05): a browser's idle
    /// preconnect socket never holds up the real callback. Cancel also stops the code exchange.
    /// </summary>
    public async Task<TokenSet> CompleteAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        cts.CancelAfter(timeout ?? NativeSignIn.DefaultTimeout);
        try
        {
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cts.Token.Register(() => answer.TrySetCanceled(cts.Token)))
            {
                _ = AcceptAsync(answer, cts.Token);
                var code = await answer.Task.ConfigureAwait(false);
                Stop();
                using var exchange = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
                var (tokens, idToken) = await _client.ExchangeCodeAsync(code, RedirectUri, _verifier, exchange.Token)
                    .ConfigureAwait(false);
                if (idToken is null || JwtPayload.Read(idToken).GetValueOrDefault("nonce") != _nonce)
                {
                    throw new AuthException(AuthFailure.Rejected, "The id token's nonce does not match this sign-in.");
                }

                return tokens;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw _cancel.IsCancellationRequested
                ? new AuthException(AuthFailure.Cancelled, "Sign-in cancelled.")
                : new AuthException(AuthFailure.TimedOut, "No answer from the browser in time.");
        }
        catch (Exception ex) when (_cancel.IsCancellationRequested && ex is SocketException or ObjectDisposedException)
        {
            throw new AuthException(AuthFailure.Cancelled, "Sign-in cancelled.");   // Cancel stopped the listener mid-accept
        }
        finally
        {
            cts.Cancel();   // ends the accept loop and any connection still being read
            Stop();
        }
    }

    /// <summary>Accepts connections until the answer is known or the wait ends; each one is handled on its own task.</summary>
    private async Task AcceptAsync(TaskCompletionSource<string> answer, CancellationToken ct)
    {
        while (!answer.Task.IsCompleted && !ct.IsCancellationRequested)
        {
            TcpClient connection;
            try
            {
                connection = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;   // stopped (answered, cancelled or timed out): the waiter learns why from its own token
            }

            _ = HandleAsync(connection, answer, ct);
        }
    }

    /// <summary>One connection: a valid callback sets the answer (its code, or Cancelled for <c>error=</c>); anything else is
    /// answered and dropped, and the wait goes on.</summary>
    private async Task HandleAsync(TcpClient connection, TaskCompletionSource<string> answer, CancellationToken ct)
    {
        using (connection)
        {
            try
            {
                var callback = await ReadCallbackAsync(connection, ct).ConfigureAwait(false);
                if (callback is null)
                {
                    return;   // not our path, or an unreadable or idle request: answered 404 / 400 or dropped
                }

                var stream = connection.GetStream();
                if (callback.GetValueOrDefault("state") != _state)
                {
                    await RespondAsync(stream, 400, "This sign-in link is not the one the game is waiting for.", ct)
                        .ConfigureAwait(false);
                    return;
                }

                if (callback.TryGetValue("error", out var error))
                {
                    await RespondAsync(stream, 200, "Sign-in cancelled. You can close this tab.", ct).ConfigureAwait(false);
                    answer.TrySetException(new AuthException(AuthFailure.Cancelled, $"Sign-in cancelled: {error}"));
                    return;
                }

                if (!callback.TryGetValue("code", out var code))
                {
                    await RespondAsync(stream, 400, "The sign-in answer had no code.", ct).ConfigureAwait(false);
                    return;
                }

                await RespondAsync(stream, 200, "Signed in. You can return to the game.", ct).ConfigureAwait(false);
                answer.TrySetResult(code);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // the wait ended or the connection broke: nothing to answer
            }
        }
    }

    /// <summary>Stops waiting (the player pressed Cancel); a browser that comes back later finds the port closed.</summary>
    public void Cancel()
    {
        _cancel.Cancel();
        Stop();
    }

    public void Dispose()
    {
        Stop();
        _cancel.Dispose();
    }

    private void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _listener.Stop();
        }
    }

    /// <summary>The query of a <c>GET /callback</c>, or null after answering anything else.</summary>
    private static async Task<Dictionary<string, string>?> ReadCallbackAsync(TcpClient connection, CancellationToken ct)
    {
        var stream = connection.GetStream();
        var buffer = new byte[MaxRequestBytes];
        var length = 0;
        using (var read = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            read.CancelAfter(TimeSpan.FromSeconds(10));   // a connection that never sends must not hold the listener
            try
            {
                while (length < buffer.Length)
                {
                    var n = await stream.ReadAsync(buffer.AsMemory(length), read.Token).ConfigureAwait(false);
                    if (n == 0)
                    {
                        break;
                    }

                    length += n;
                    if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                return null;   // a connection that was reset or aborted: skip it, keep waiting for the real answer
            }
        }

        var requestLine = Encoding.ASCII.GetString(buffer, 0, length).Split("\r\n")[0].Split(' ');
        if (requestLine.Length < 2 || requestLine[0] != "GET")
        {
            await RespondAsync(stream, 400, "Bad request.", ct).ConfigureAwait(false);
            return null;
        }

        var target = requestLine[1];
        var queryStart = target.IndexOf('?');
        var path = queryStart < 0 ? target : target[..queryStart];
        if (path != "/callback")
        {
            await RespondAsync(stream, 404, "Not found.", ct).ConfigureAwait(false);
            return null;
        }

        var result = new Dictionary<string, string>();
        foreach (var pair in (queryStart < 0 ? "" : target[(queryStart + 1)..]).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            result.TryAdd(key, value);
        }

        return result;
    }

    /// <summary>
    /// Spec keycloak-theme Q2: the page the browser shows after Keycloak, in the login theme's look (the game's window card,
    /// its colours and the "rpgDemo" header), all inline with the system font: it loads nothing, from Keycloak or anywhere.
    /// </summary>
    private static string Page(string message) =>
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
        "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"><meta name=\"color-scheme\" content=\"light\">" +
        "<title>rpgDemo</title><style>" +
        "html,body{margin:0;min-height:100%}" +
        "body{min-height:100vh;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:28px;" +
        "padding:40px;box-sizing:border-box;color:#fff;font-family:system-ui,-apple-system,'Segoe UI',sans-serif;font-weight:600;" +
        "background:#050820 radial-gradient(ellipse at 50% 30%,#1b2577 0%,#0b1040 55%,#050820 100%) fixed}" +
        "h1{margin:0;font-size:40px;font-weight:700;letter-spacing:1px;text-shadow:0 3px 0 rgba(0,0,0,.6)}" +
        ".card{width:100%;max-width:420px;box-sizing:border-box;padding:28px 32px 30px;border:2px solid #d8dbe6;border-radius:7px;" +
        "background:linear-gradient(180deg,#3a4fb8 2px,#1b2577 55%,#121a5a calc(100% - 2px));" +
        "box-shadow:inset 0 0 0 2px #4b5276,0 3px 0 rgba(0,0,0,.6),0 18px 40px rgba(0,0,0,.45);text-align:center}" +
        "p{margin:0;font-size:18px;line-height:1.5}" +
        "</style></head><body><h1>rpgDemo</h1>" +
        $"<div class=\"card\"><p>{WebUtility.HtmlEncode(message)}</p></div></body></html>";

    private static async Task RespondAsync(NetworkStream stream, int status, string message, CancellationToken ct)
    {
        var reason = status switch { 200 => "OK", 404 => "Not Found", _ => "Bad Request" };
        var body = Encoding.UTF8.GetBytes(Page(message));
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        try
        {
            await stream.WriteAsync(head, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The browser went away; nothing to tell it.
        }
    }
}
