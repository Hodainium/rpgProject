using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Rpg.Gateway.Tests.Infrastructure;

/// <summary>What a stand-in service received: the request as the gateway forwarded it.</summary>
public sealed record Received(string Method, string PathAndQuery, string? Authorization, string? ContentEncoding,
    string? Traceparent, byte[] Body)
{
    public string BodyText => Encoding.UTF8.GetString(Body);
}

/// <summary>
/// Spec api-gateway 6.1: a stand-in for one upstream service, a real Kestrel server on a free loopback port. It records every request
/// it receives and answers as the test tells it (<see cref="Answer"/>; by default 200 with its name and the path it got).
/// </summary>
public sealed class StandIn : IAsyncDisposable
{
    private readonly WebApplication _app;

    private StandIn(string name, WebApplication app)
    {
        Name = name;
        _app = app;
    }

    public string Name { get; }

    /// <summary>http://127.0.0.1:port.</summary>
    public string Address => _app.Urls.First();

    public ConcurrentQueue<Received> Requests { get; } = new();

    /// <summary>The test's own answer (null: 200 JSON naming this service and the path).</summary>
    public Func<HttpContext, Task>? Answer { get; set; }

    public IReadOnlyList<Received> RequestsTo(string path) =>
        Requests.Where(r => r.PathAndQuery.StartsWith(path, StringComparison.Ordinal)).ToList();

    public static async Task<StandIn> StartAsync(string name)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var standIn = new StandIn(name, app);
        app.Run(standIn.HandleAsync);
        await app.StartAsync();
        return standIn;
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);
        var request = context.Request;
        Requests.Enqueue(new Received(request.Method, request.Path + request.QueryString, request.Headers.Authorization.FirstOrDefault(),
            request.Headers.ContentEncoding.FirstOrDefault(), request.Headers["traceparent"].FirstOrDefault(), body.ToArray()));
        if (Answer is { } answer)
        {
            await answer(context);
            return;
        }

        await context.Response.WriteAsJsonAsync(new { service = Name, path = request.Path.Value }, context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// A service that is there and breaks the connection: it accepts, reads the request's first bytes and closes the socket without an
/// answer (spec api-gateway F3b). Counts the connections it accepted (T10: the gateway does not try again).
/// </summary>
public sealed class BrokenService : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private int _connections;

    public BrokenService()
    {
        _listener.Start();
        _accepting = Task.Run(AcceptAsync);
    }

    public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public int Connections => Volatile.Read(ref _connections);

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var socket = await _listener.AcceptSocketAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                var buffer = new byte[4096];
                await socket.ReceiveAsync(buffer, SocketFlags.None, _stop.Token);   // the request reached it
                socket.Close();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // stopped
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await Task.WhenAny(_accepting, Task.Delay(1000));
        _stop.Dispose();
    }
}
