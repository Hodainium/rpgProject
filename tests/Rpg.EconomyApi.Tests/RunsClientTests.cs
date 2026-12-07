using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rpg.EconomyApi;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split E8: what the orphan check hears from Runs. Only Runs' own 404 (a problem naming the run asked about) means
/// "no such run"; anything else (a bare 404 from a wrong address, another run's id, a 5xx, a timeout) keeps the lock.
/// </summary>
public class RunsClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static (RunsClient Client, Answering Handler) Make(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var handler = new Answering(answer);
        var options = Options.Create(new RunsOptions { BaseUrl = "http://runs.test/base", TokenEndpoint = "" });
        var clients = new Clients(handler);
        return (new RunsClient(clients, new RunsTokens(clients, options, TimeProvider.System), options, NullLogger<RunsClient>.Instance),
            handler);
    }

    private static HttpResponseMessage Problem(Guid runId) => new(HttpStatusCode.NotFound)
    {
        Content = new StringContent($$"""{"status":404,"title":"Run not found","runId":"{{runId:D}}"}""", Encoding.UTF8,
            "application/problem+json"),
    };

    private static HttpResponseMessage Status(Guid runId, string status) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $$"""{"runId":"{{runId:D}}","playerId":"{{Guid.NewGuid():D}}","status":"{{status}}","startedAt":"2026-12-07T10:00:00+00:00","endedAt":null}""",
            Encoding.UTF8, "application/json"),
    };

    [Fact]
    public async Task A200_IsExists_OrEnded_ByItsStatus_AtRunsInternalPath()
    {
        var run = Guid.NewGuid();
        var (client, handler) = Make(_ => Status(run, "Verifying"));

        Assert.Equal(RunLookup.Exists, await client.LookUpAsync(run, Ct));
        Assert.Equal($"http://runs.test/base/internal/v1/runs/{run:D}", handler.Requests.Single().RequestUri!.ToString());
        foreach (var ended in new[] { "Won", "Lost", "Abandoned", "Rejected" })
        {
            Assert.Equal(RunLookup.Ended, await Make(_ => Status(run, ended)).Client.LookUpAsync(run, Ct));
        }

        Assert.Equal(RunLookup.Unavailable, await Make(_ => Status(Guid.NewGuid(), "Active")).Client.LookUpAsync(run, Ct));   // not the run asked
    }

    [Fact]
    public async Task RunsOwn404_IsNotFound()
    {
        var run = Guid.NewGuid();
        var (client, _) = Make(_ => Problem(run));

        Assert.Equal(RunLookup.NotFound, await client.LookUpAsync(run, Ct));
    }

    [Fact]
    public async Task ABare404_Another_RunsId_Or_A5xx_IsUnavailable()
    {
        var run = Guid.NewGuid();
        foreach (var answer in new Func<HttpRequestMessage, HttpResponseMessage>[]
                 {
                     _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                     _ => Problem(Guid.NewGuid()),
                     _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("not json", Encoding.UTF8, "application/problem+json") },
                     _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("[]", Encoding.UTF8, "application/problem+json") },
                     _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") },
                     _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                     _ => new HttpResponseMessage(HttpStatusCode.Forbidden),
                     _ => throw new HttpRequestException("connection refused"),
                 })
        {
            var (client, _) = Make(answer);
            Assert.Equal(RunLookup.Unavailable, await client.LookUpAsync(run, Ct));
        }
    }
}
