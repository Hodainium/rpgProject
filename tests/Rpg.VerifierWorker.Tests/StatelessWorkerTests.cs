using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Verification;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec economy-split E4-E6: the worker keeps no state. It asks Runs for a step's input over HTTP with a service token, publishes
/// its verdict on <c>verify.verdicts</c>, and moves retries in Kafka transactions; Runs applies each verdict once.
/// </summary>
[Collection(StackCollection.Name)]
public class StatelessWorkerTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- the worker owns no database (E4) --------------------------------------------------------------------------

    [Fact]
    public void TheWorker_ReferencesNoDatabase_NoRedis_AndNoEconomy()
    {
        var references = typeof(StepProcessor).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();

        Assert.DoesNotContain("Npgsql", references);
        Assert.DoesNotContain("StackExchange.Redis", references);
        Assert.DoesNotContain("Rpg.Economy", references);
        Assert.DoesNotContain("Rpg.GameServerApi", references);
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "worker-appsettings.json"), optional: false).Build();
        Assert.Empty(settings.GetSection("ConnectionStrings").GetChildren());
        Assert.False(string.IsNullOrEmpty(settings["Runs:BaseUrl"]));
    }

    // ---- the HTTP claim check (E4, E11) ----------------------------------------------------------------------------

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static (HttpStepInputSource Source, ServiceProvider Services) Source(Stub runs, Stub? keycloak = null)
    {
        var values = new Dictionary<string, string?> { ["Runs:BaseUrl"] = "http://runs.test" };
        if (keycloak is not null)
        {
            values["Runs:TokenEndpoint"] = "http://keycloak.test/token";
            values["Runs:ClientSecret"] = "secret";
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddVerifierWorker();
        services.AddHttpClient(HttpStepInputSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => runs);
        services.AddHttpClient(ServiceTokens.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => keycloak ?? new Stub(_ => new(HttpStatusCode.NotFound)));
        var provider = services.BuildServiceProvider();
        return ((HttpStepInputSource)provider.GetRequiredService<IStepInputSource>(), provider);
    }

    private static readonly VerifyStepJob Job = new(Guid.Parse("8d6e3a52-0a1b-4c3d-9e8f-0123456789ab"), 2, 5, "v", DateTimeOffset.UnixEpoch);

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task TheInputSource_MapsEachAnswer_AndAsksTheRightPath()
    {
        const string request = """{"kind":"battle","runId":"x"}""";
        var answers = new Queue<HttpResponseMessage>([
            Json(HttpStatusCode.OK, request), new((HttpStatusCode)425), Json(HttpStatusCode.Conflict, """{"status":"Verified","reason":"duplicate"}"""),
            Json(HttpStatusCode.NotFound, """{"status":"Unknown","reason":"unknown_step"}"""), new(HttpStatusCode.NotFound),
            new(HttpStatusCode.InternalServerError), Json(HttpStatusCode.OK, """{"runId":"x"}"""),
        ]);
        var runs = new Stub(_ => answers.Dequeue());
        var (source, services) = Source(runs);
        await using var _ = services;

        var ready = Assert.IsType<StepInputAnswer.Ready>(await source.GetAsync(Job, Ct));
        Assert.Equal((request, StepKind.Battle), (ready.RequestJson, ready.Kind));   // passed on unchanged
        Assert.IsType<StepInputAnswer.NotReady>(await source.GetAsync(Job, Ct));
        Assert.Equal("duplicate", Assert.IsType<StepInputAnswer.Gone>(await source.GetAsync(Job, Ct)).Conflict.Reason);
        Assert.IsType<StepInputAnswer.NotFound>(await source.GetAsync(Job, Ct));
        // A bare 404 is not Runs' answer about the step (a wrong base address, an API without the route): never drop the job on it.
        Assert.IsType<StepInputAnswer.Unavailable>(await source.GetAsync(Job, Ct));
        Assert.IsType<StepInputAnswer.Unavailable>(await source.GetAsync(Job with { RequeueGen = 2 }, Ct));
        Assert.Equal("http://runs.test/internal/v1/runs/8d6e3a52-0a1b-4c3d-9e8f-0123456789ab/steps/2/5/input",
            runs.Requests[0].RequestUri!.ToString());
        Assert.EndsWith("/steps/2/5/input?gen=2", runs.Requests[5].RequestUri!.ToString());
        // A 200 the worker cannot read is not Runs being down: the same body would come again (dead-lettered, input_error).
        Assert.IsType<StepInputAnswer.Unreadable>(await source.GetAsync(Job, Ct));   // a redriven job names its generation
        Assert.Null(runs.Requests[0].Headers.Authorization);   // no token endpoint configured: no token
    }

    [Fact]
    public async Task TheServiceToken_IsCached_AndFetchedAgainAfterA401()
    {
        var issued = 0;
        var keycloak = new Stub(_ => Json(HttpStatusCode.OK, $$"""{"access_token":"t{{++issued}}","expires_in":300}"""));
        var statuses = new Queue<HttpStatusCode>([HttpStatusCode.NotFound, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound]);
        var runs = new Stub(_ => new(statuses.Dequeue()));
        var (source, services) = Source(runs, keycloak);
        await using var _ = services;

        await source.GetAsync(Job, Ct);
        Assert.IsType<StepInputAnswer.Unavailable>(await source.GetAsync(Job, Ct));   // refused: the cached token is dropped
        await source.GetAsync(Job, Ct);

        Assert.Equal(["Bearer t1", "Bearer t1", "Bearer t2"], runs.Requests.Select(r => r.Headers.Authorization!.ToString()));
        Assert.Equal(2, keycloak.Requests.Count);
        var form = await keycloak.Requests[0].Content!.ReadAsStringAsync(Ct);
        Assert.Contains("grant_type=client_credentials", form);
        Assert.Contains("client_id=rpg-verifier", form);
    }

    /// <summary>F17: Runs is down: the job waits on a retry tier without spending an attempt, and Godot never runs.</summary>
    [Fact]
    public async Task Worker_RunsDown_Retries()
    {
        await using var worker = await CreateAsync(stack, new() { ["Runs:BaseUrl"] = "http://127.0.0.1:1", ["Runs:Timeout"] = "00:00:02" });
        var run = await worker.SeedRunAsync();
        var processor = ActivatorUtilities.CreateInstance<StepProcessor>(worker.Services,
            ActivatorUtilities.CreateInstance<HttpStepInputSource>(worker.Services));

        var decision = await processor.ProcessAsync(StepJobOf(run, 0), Ct, attempt: 2);

        Assert.Equal((JobAction.Retry, "postponed", 2), (decision.Action, decision.Result, decision.Attempt));
        Assert.Equal(VerifyTopics.RetryTiers[1], decision.Tier);
        Assert.Null(decision.Publish);
        Assert.Equal(0, worker.StepRunner.Calls);
        Assert.Single(worker.Metrics.Values("rpg.step_input"));   // the worker's input histogram, outcome=unavailable
        Assert.Equal(0, await worker.ScalarAsync<int>("SELECT attempts FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId));
    }

    // ---- Runs applies a verdict once (E5) --------------------------------------------------------------------------

    /// <summary>F1 (scenario 1, the fallback of E6): the same verdict twice: the second is a counted no-op.</summary>
    [Fact]
    public async Task Verdicts_DuplicateIsNoOp()
    {
        await using var worker = await CreateAsync(stack);
        var run = await worker.SeedRunAsync();
        var decision = await worker.Services.GetRequiredService<StepProcessor>().ProcessAsync(StepJobOf(run, 0), Ct);
        var result = decision.Publish!;

        Assert.NotEqual("duplicate", await worker.Applier.ApplyAsync(result, Ct));
        var genesis = await worker.ScalarAsync<string>("SELECT genesis_hash FROM runs WHERE run_id = $1", run.RunId);
        Assert.Equal("duplicate", await worker.Applier.ApplyAsync(result with { WorkerId = "another" }, Ct));

        Assert.Equal(1L, worker.Metrics.Count("rpg.verdict_duplicates"));
        Assert.Equal("Verified", await worker.ScalarAsync<string>("SELECT status FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId));
        Assert.Equal(genesis, await worker.ScalarAsync<string>("SELECT genesis_hash FROM runs WHERE run_id = $1", run.RunId));
    }

    // ---- the retry relay moves a job in a transaction (E6) ---------------------------------------------------------

    [Fact]
    public async Task TheRetryRelay_MovesADueJob_InATransaction()
    {
        await using var worker = await CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        await worker.StartStepConsumerAsync(Ct);
        var job = StepJobOf(run, 0);

        await kafka.ProduceAsync(VerifyTopics.RetryTiers[0].Topic, VerifyKafka.Key(job), VerifyKafka.Body(job),
            VerifyKafka.Headers(Guid.NewGuid().ToString("D"), 1, notBefore: DateTimeOffset.UtcNow.AddSeconds(-1)));

        await kafka.WaitUntilAsync(async () => await worker.ScalarAsync<string>(
            "SELECT status FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId) == "Verified", "the moved job verified");
        Assert.True(worker.Metrics.Count("rpg.worker_transactions", "outcome=committed") >= 2, "the move and the job, each a transaction");
        Assert.Equal(0L, worker.Metrics.Count("rpg.worker_transactions", "outcome=aborted"));
        var moved = Assert.Single(kafka.Read(VerifyTopics.Steps, TimeSpan.FromSeconds(5)));
        Assert.Equal("1", KafkaTools.Header(moved, VerifyTopics.AttemptHeader));
    }
}
