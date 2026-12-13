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
        Assert.Equal("1", ExportEnabled(await http.GetStringAsync("/metrics", Ct)));
        broken.Stop();
        await Task.WhenAny(accepting, Task.Delay(1000, Ct));
    }

    /// <summary>
    /// Spec observability PR 3: <c>rpg_trace_export_enabled</c> (from the shared setup, so every service has it) says whether the
    /// service exports; <c>TracesNotExported</c> judges only those that do. Exported, it is 1 (above); with the endpoint blank, 0.
    /// </summary>
    [Fact]
    public async Task Trace_export_gauge_is_zero_without_an_endpoint()
    {
        await using var factory = new ApiFactory(stack.PostgresConnectionString, stack.RedisConnectionString, stack.KafkaBootstrap,
            settings: new Dictionary<string, string?> { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "" });
        Assert.Equal("0", ExportEnabled(await factory.CreateClient().GetStringAsync("/metrics", Ct)));
    }

    /// <summary>The gauge's one value in a scrape (the exporter may add labels and a timestamp).</summary>
    private static string ExportEnabled(string scrape)
    {
        var lines = scrape.Split('\n')
            .Where(l => l.StartsWith("rpg_trace_export_enabled", StringComparison.Ordinal)
                        && !l.StartsWith("rpg_trace_export_enabled_", StringComparison.Ordinal))
            .ToList();
        var line = Assert.Single(lines);
        var labelsEnd = line.LastIndexOf('}');
        var rest = labelsEnd >= 0 ? line[(labelsEnd + 1)..] : line["rpg_trace_export_enabled".Length..];
        return rest.Trim().Split(' ')[0];
    }
}
