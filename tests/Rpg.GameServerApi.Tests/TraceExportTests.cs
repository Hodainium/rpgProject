using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec observability F1: with an OTLP endpoint configured whose backend is broken (a socket that accepts and hangs up at once),
/// the API exports (it does try: the endpoint sees connections) and still serves its requests normally. Export is off the
/// request path, so Tempo down never costs a player anything.
/// </summary>
[Collection(StackCollection.Name)]
public class TraceExportTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Services_run_without_a_trace_backend()
    {
        using var broken = new TcpListener(IPAddress.Loopback, 0);
        broken.Start();
        var port = ((IPEndPoint)broken.LocalEndpoint).Port;
        var connections = 0;
        var accepting = Task.Run(async () =>
        {
            while (!Ct.IsCancellationRequested)
            {
                using var socket = await broken.AcceptSocketAsync(Ct);
                Interlocked.Increment(ref connections);
                socket.Close();   // a backend that is there and answers nothing
            }
        }, Ct);
        await using var factory = new ApiFactory(stack.PostgresConnectionString, stack.RedisConnectionString, stack.KafkaBootstrap,
            settings: new Dictionary<string, string?>
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{port}",
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
            });
        var http = factory.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/v1/auth/config", Ct)).StatusCode);
        }

        // Push the batch out now instead of waiting for the exporter's schedule; the export fails, the API does not care.
        factory.Services.GetRequiredService<TracerProvider>().ForceFlush(10_000);
        Assert.True(Volatile.Read(ref connections) > 0, "the API did not try to export: the OTLP endpoint was not configured");
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/v1/auth/config", Ct)).StatusCode);
        broken.Stop();
        await Task.WhenAny(accepting, Task.Delay(1000, Ct));
    }
}
