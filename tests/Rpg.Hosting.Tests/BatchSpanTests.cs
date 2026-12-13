using System.Diagnostics;
using System.Text;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Facts;
using Rpg.Hosting.Outbox;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec observability O5b, F3: a consumer batch span is the child of its first message's trace and links every other
/// message's trace, so a fact batched with others stays findable from its own upload; a missing or malformed
/// <c>traceparent</c> adds no link. An outbox row written inside the span carries the span (what the next hop continues).
/// </summary>
public class BatchSpanTests
{
    private static readonly ActivitySource Source = new("Rpg.Tests.BatchSpan");

    private static string NewTraceParent() =>
        $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01";

    private static FactMessage Message(int offset, string? traceParent, string topic = "run.verified")
    {
        List<KeyValuePair<string, byte[]>> headers = [];
        if (traceParent is not null)
        {
            headers.Add(new(FactTopics.TraceParentHeader, Encoding.UTF8.GetBytes(traceParent)));
        }

        return new FactMessage("test." + topic, topic, 0, offset, null, "{}"u8.ToArray(), headers);
    }

    private static ActivityListener Listen()
    {
        // The static source must exist before the listener is added: created lazily inside ShouldListenTo, it is never attached.
        var source = Source;
        var listener = new ActivityListener
        {
            ShouldListenTo = s => s == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    [Fact]
    public void Batch_span_links_each_message_trace()
    {
        using var listener = Listen();
        var first = NewTraceParent();
        var second = NewTraceParent();
        var third = NewTraceParent();
        var firstsSibling = $"00-{first[3..35]}-{ActivitySpanId.CreateRandom().ToHexString()}-01";   // the parent's own trace
        FactMessage[] batch = [Message(0, first), Message(1, second), Message(2, null), Message(3, "garbage"), Message(4, third),
            Message(5, second), Message(6, firstsSibling)];

        using var span = FactSpans.StartBatchSpan(Source, "test.consume", batch);

        Assert.NotNull(span);
        Assert.Equal(ActivityKind.Consumer, span.Kind);
        Assert.True(ActivityContext.TryParse(first, null, out var parent));
        Assert.Equal((parent.TraceId, parent.SpanId), (span.TraceId, span.ParentSpanId));
        // F3: none for the bad two; one per other trace (second twice), none for the parent's own trace.
        Assert.Equal([TraceOf(second), TraceOf(third)], span.Links.Select(l => l.Context.TraceId));
        Assert.Equal(7, span.GetTagItem("messaging.batch.message_count"));
        Assert.Equal("run.verified", span.GetTagItem("messaging.destination.name"));
    }

    [Fact]
    public void A_batch_of_one_has_no_links_and_a_mixed_batch_no_destination()
    {
        using var listener = Listen();

        using (var single = FactSpans.StartBatchSpan(Source, "test.consume", [Message(0, NewTraceParent())]))
        {
            Assert.NotNull(single);
            Assert.Empty(single.Links);
        }

        using var mixed = FactSpans.StartBatchSpan(Source, "test.consume",
            [Message(0, null, "run.verified"), Message(1, NewTraceParent(), "economy.facts")]);
        Assert.Null(mixed!.GetTagItem("messaging.destination.name"));
        Assert.Equal(default, mixed.ParentSpanId);   // no header on the first message: a new root, as before (F3)
        Assert.Single(mixed.Links);
    }

    /// <summary>The outbox writer stores the current span: inside a batch span, the batch span (6.1).</summary>
    [Fact]
    public void Outbox_written_in_a_batch_keeps_the_batch_span()
    {
        using var listener = Listen();
        using var span = FactSpans.StartBatchSpan(Source, "test.consume", [Message(0, NewTraceParent())]);

        var message = new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka, "economy.facts", "key", "GemsCredited", "{}");

        Assert.Equal(span!.Id, OutboxWriter.TraceParentOf(message));
    }

    private static ActivityTraceId TraceOf(string traceParent) =>
        ActivityContext.TryParse(traceParent, null, out var context) ? context.TraceId : default;
}
