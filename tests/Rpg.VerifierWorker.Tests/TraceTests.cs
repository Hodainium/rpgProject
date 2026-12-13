using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Confluent.Kafka;
using Rpg.Contracts.Battle;
using Rpg.Verification;
using Rpg.VerifierWorker.Tests.Infrastructure;
using static Rpg.VerifierWorker.Tests.Infrastructure.WorkerHarness;

namespace Rpg.VerifierWorker.Tests;

/// <summary>
/// Spec observability 6.1, 6.2: a step's trace through a real broker. A retried or dead-lettered job keeps its battle's
/// <c>traceparent</c> (O5a), <c>verify.step</c> carries its attributes and a <c>godot.replay</c> child, and the span tree of one
/// step from its upload to Runs' verdict apply matches a golden (names, kinds, parents, attribute keys; never ids or timings).
/// Regenerate the golden (only on purpose): <c>RPG_UPDATE_GOLDENS=1</c>.
/// </summary>
[Collection(StackCollection.Name)]
public class TraceTests(Stack stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ActivitySource Upload = new("Rpg.Tests.Upload");

    private static readonly string GoldenPath = Path.Combine(RepoRoot(), "tests", "Rpg.VerifierWorker.Tests", "golden",
        "step_trace.json");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found above the test output.");
    }

    /// <summary>An upload's trace context, made by hand: what Runs' outbox stores and the relay puts on the job.</summary>
    private static string NewTraceParent() =>
        $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01";

    private static Headers JobHeaders(string traceParent) =>
        VerifyKafka.With(VerifyKafka.Headers(Guid.NewGuid().ToString("D"), 0), VerifyTopics.TraceParentHeader, traceParent);

    /// <summary>
    /// O5a with no span recorded in the worker (no listener: tracing off), the case that used to start a new trace: the retry
    /// message carries the job's own <c>traceparent</c>.
    /// </summary>
    [Fact]
    public async Task Retry_keeps_the_jobs_traceparent()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        var calls = 0;
        worker.StepRunner.Handler = (request, _) => Task.FromResult(
            Interlocked.Increment(ref calls) == 1 ? FakeStepRunner.Error() : worker.StepRunner.Honest(request));
        await worker.StartStepConsumerAsync(Ct);
        var trace = NewTraceParent();

        await kafka.PublishStepAsync(StepJobOf(run, 0), headers: JobHeaders(trace));

        var held = Assert.Single(kafka.Read(VerifyTopics.RetryTiers[0].Topic, TimeSpan.FromSeconds(30)));
        Assert.Equal(trace, KafkaTools.Header(held, VerifyTopics.TraceParentHeader));
        await kafka.WaitUntilAsync(async () => await worker.ScalarAsync<string>(
            "SELECT status FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId) == "Verified", "the retried verdict");
    }

    /// <summary>O5a: a dead-lettered job keeps its <c>traceparent</c> too (no listener, as above).</summary>
    [Fact]
    public async Task Dead_letter_keeps_the_jobs_traceparent()
    {
        await using var worker = await WorkerHarness.CreateAsync(stack, new() { ["Verifier:MaxAttempts"] = "1" });
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        worker.StepRunner.Handler = (_, _) => Task.FromResult(FakeStepRunner.Error());
        var run = await worker.SeedRunAsync();
        await worker.StartStepConsumerAsync(Ct);
        var trace = NewTraceParent();

        await kafka.PublishStepAsync(StepJobOf(run, 0), headers: JobHeaders(trace));

        var dead = Assert.Single(kafka.Read(VerifyTopics.DeadLetter, TimeSpan.FromSeconds(30)));
        Assert.Equal(trace, KafkaTools.Header(dead, VerifyTopics.TraceParentHeader));
    }

    /// <summary>
    /// 6.1 and 6.2: with spans recorded, one step from its upload to the applied verdict is one trace: <c>verify.step</c> continues
    /// the job's header with its attributes, <c>godot.replay</c> is its child, a retried attempt is a second <c>verify.step</c>
    /// in the same trace, and Runs' <c>verdict.apply</c> continues the verdict's header. The tree matches the golden.
    /// </summary>
    [Fact]
    public async Task Step_trace_matches_golden()
    {
        using var spans = new SpanRecorder();
        await using var worker = await WorkerHarness.CreateAsync(stack);
        using var kafka = await KafkaTools.OpenAsync(stack, worker);
        var run = await worker.SeedRunAsync();
        var calls = 0;
        worker.StepRunner.Handler = (request, _) => Task.FromResult(
            Interlocked.Increment(ref calls) == 1 ? FakeStepRunner.Error() : worker.StepRunner.Honest(request));
        await worker.StartStepConsumerAsync(Ct);

        ActivityTraceId traceId;
        using (var upload = Upload.StartActivity("upload", ActivityKind.Producer))
        {
            Assert.NotNull(upload);
            traceId = upload.TraceId;
            await kafka.PublishStepAsync(StepJobOf(run, 0), headers: JobHeaders(upload.Id!));
        }

        await kafka.WaitUntilAsync(async () => await worker.ScalarAsync<string>(
            "SELECT status FROM run_steps WHERE run_id = $1 AND step_no = 0", run.RunId) == "Verified", "the verdict applied");
        await kafka.WaitUntilAsync(() => Task.FromResult(spans.Of(traceId).Any(s => s.OperationName == "verdict.apply")),
            "the verdict.apply span ended");

        var trace = spans.Of(traceId);
        var steps = trace.Where(s => s.OperationName == "verify.step").OrderBy(s => s.StartTimeUtc).ToList();
        Assert.Equal(2, steps.Count);   // the failed attempt and the retry: one trace
        Assert.Equal([0, 1], steps.Select(s => (int)s.GetTagItem("rpg.attempt")!));
        Assert.Equal(run.RunId.ToString("D"), steps[1].GetTagItem("rpg.run_id"));
        Assert.Equal("retry", steps[0].GetTagItem("rpg.result"));
        Assert.Equal("verified", steps[1].GetTagItem("rpg.result"));
        Assert.All(trace.Where(s => s.OperationName == "godot.replay"),
            replay => Assert.Contains(steps, step => step.SpanId == replay.ParentSpanId));
        Assert.Equal(ActivityStatusCode.Error, trace.Single(s => s.OperationName == "godot.replay"
            && s.ParentSpanId == steps[0].SpanId).Status);

        Assert.Equal(steps[1].SpanId, trace.Single(s => s.OperationName == "verdict.apply").ParentSpanId);   // the deciding attempt

        var actual = Normalise(trace);
        if (Environment.GetEnvironmentVariable("RPG_UPDATE_GOLDENS") == "1")
        {
            await File.WriteAllTextAsync(GoldenPath, actual, Ct);
        }

        Assert.Equal(File.ReadAllText(GoldenPath).ReplaceLineEndings("\n"), actual);
    }

    /// <summary>
    /// The trace as a stable text: each span's source, name, kind, parent's name and sorted attribute keys, in tree order
    /// (siblings by name, then attempt). No ids, no timings, no values but the attempt and the result.
    /// </summary>
    private static string Normalise(IReadOnlyList<Activity> trace)
    {
        var byId = trace.ToDictionary(s => s.SpanId);
        var rows = trace
            .Select(s => new
            {
                Source = s.Source.Name,
                Span = s.OperationName,
                Kind = s.Kind.ToString(),
                Parent = byId.TryGetValue(s.ParentSpanId, out var parent) ? parent.OperationName : null,
                Attempt = s.GetTagItem("rpg.attempt") ?? (byId.TryGetValue(s.ParentSpanId, out var p) ? p.GetTagItem("rpg.attempt") : null),
                Result = s.GetTagItem("rpg.result"),
                Attributes = s.TagObjects.Select(t => t.Key).Distinct().Order(StringComparer.Ordinal).ToList(),
            })
            .OrderBy(r => r.Parent is null ? 0 : 1).ThenBy(r => r.Parent, StringComparer.Ordinal)
            .ThenBy(r => r.Span, StringComparer.Ordinal).ThenBy(r => r.Attempt?.ToString(), StringComparer.Ordinal)
            .ToList();
        return JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
    }
}

/// <summary>Records every span of our own sources (<c>Rpg.*</c>) while it lives; read one trace with <see cref="Of"/>.</summary>
public sealed class SpanRecorder : IDisposable
{
    private readonly ConcurrentQueue<Activity> _ended = new();
    private readonly ActivityListener _listener;

    public SpanRecorder()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Rpg.", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _ended.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<Activity> Of(ActivityTraceId traceId) => _ended.Where(s => s.TraceId == traceId).ToList();

    public void Dispose() => _listener.Dispose();
}
