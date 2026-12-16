using System.Text;
using Rpg.Contracts.Facts;
using Rpg.Hosting.Tests.Infrastructure;

namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec topic-ids 6.1: the watermark gate with topic ids. Each row names the life of its topic its offset belongs to (TI1); a
/// different id is a recreated topic (TI4), a row without one adopts the message's (TI6), a message without one is a bug (TI7).
/// Postgres only: the handler is called directly, as the host would with stamped messages.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class FactWatermarkTests(StackFixture stack)
{
    private const string OldId = "b2xkLXRvcGljLWlkLTAwMA";
    private const string NewId = "bmV3LXRvcGljLWlkLTAwMA";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<LedgerService> NewServiceAsync()
    {
        var service = new LedgerService(stack, await stack.NewDatabaseAsync(), $"w{Guid.NewGuid():N}.", consumerEnabled: false,
            watermark: true);
        await service.MigrateAsync();
        return service;
    }

    private static FactMessage Fact(LedgerService service, int partition, long offset, string? topicId, long? end = 1_000) =>
        new(service.Prefix + LedgerService.Facts, LedgerService.Facts, partition, offset, null, Encoding.UTF8.GetBytes($"v{offset}"),
            [new(FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("D")))])
        {
            HighWatermark = end,
            TopicId = topicId,
        };

    private static Task StoreAsync(LedgerService service, int partition, long offset, string? topicId) =>
        service.CountAsync(
            $"""
             WITH w AS (INSERT INTO ledger_consumer_offsets (group_name, topic, partition, applied_offset, updated_at, topic_id)
                        VALUES ('ledger', '{service.Prefix}{LedgerService.Facts}', {partition}, {offset}, now(),
                                {(topicId is null ? "NULL" : $"'{topicId}'")})
                        RETURNING 1)
             SELECT count(*) FROM w
             """);

    private static async Task<(long Offset, string? TopicId)> RowAsync(LedgerService service, int partition)
    {
        await using var command = service.Data.CreateCommand(
            $"SELECT applied_offset, topic_id FROM ledger_consumer_offsets WHERE group_name = 'ledger' AND partition = {partition}");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct), $"no watermark row for partition {partition}");
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    /// <summary>The same id: today's results (processed, duplicate, gap, unknown) are unchanged, and the id is written.</summary>
    [Fact]
    public async Task TheSameId_KeepsTodaysResults_AndIsWritten()
    {
        await using var service = await NewServiceAsync();
        Assert.Equal([FactResults.Processed, FactResults.Processed],
            await service.Handler.HandleBatchAsync([Fact(service, 0, 0, OldId), Fact(service, 0, 1, OldId)], service.Watermark, Ct));
        Assert.Equal((1L, OldId), await RowAsync(service, 0));

        // At or below: a duplicate; its end unknown: processed unchecked; above: processed.
        Assert.Equal([FactResults.Duplicate, FactResults.Processed, FactResults.Processed],
            await service.Handler.HandleBatchAsync(
                [Fact(service, 0, 1, OldId), Fact(service, 0, 0, OldId, end: null), Fact(service, 0, 2, OldId)], service.Watermark, Ct));
        Assert.Equal(1, service.Metrics.Count(FactResults.WatermarkUnknown));
        Assert.Equal((2L, OldId), await RowAsync(service, 0));

        // A gap on the same topic (a stale table) is still a gap, not a recreate.
        await StoreAsync(service, 1, 5000, OldId);
        Assert.Equal([FactResults.Processed],
            await service.Handler.HandleBatchAsync([Fact(service, 1, 0, OldId, end: 3)], service.Watermark, Ct));
        Assert.Equal(1, service.Metrics.Count(FactResults.WatermarkGap));
        Assert.Equal(0, service.Metrics.Count(FactResults.TopicRecreated));
        Assert.Equal((0L, OldId), await RowAsync(service, 1));
    }

    /// <summary>
    /// TI4: a row of another id is a recreated topic: every message processed (even one at or below the old watermark), the row reset
    /// to the batch's offset with the new id, <c>topic_recreated</c> once per partition, no <c>watermark_gap</c>.
    /// </summary>
    [Fact]
    public async Task ADifferentId_IsARecreate_ProcessedAndReset_CountedOncePerPartition()
    {
        await using var service = await NewServiceAsync();
        await StoreAsync(service, 0, 9, OldId);
        await StoreAsync(service, 1, 9, OldId);

        // The new topic is refilled past the old offset (its end 15): no gap would be seen.
        var results = await service.Handler.HandleBatchAsync(
            [Fact(service, 0, 0, NewId, end: 15), Fact(service, 0, 1, NewId, end: 15), Fact(service, 1, 3, NewId, end: 15)],
            service.Watermark, Ct);

        Assert.Equal([FactResults.Processed, FactResults.Processed, FactResults.Processed], results);
        Assert.Equal(2, service.Metrics.Count(FactResults.TopicRecreated));   // two partitions, three messages
        Assert.Equal(0, service.Metrics.Count(FactResults.WatermarkGap));
        Assert.Equal((1L, NewId), await RowAsync(service, 0));   // reset, not kept at 9
        Assert.Equal((3L, NewId), await RowAsync(service, 1));

        // From now on the new life's watermark applies as usual.
        Assert.Equal([FactResults.Duplicate], await service.Handler.HandleBatchAsync([Fact(service, 0, 1, NewId)], service.Watermark, Ct));
        Assert.Equal(2, service.Metrics.Count(FactResults.TopicRecreated));
    }

    /// <summary>T4 (TI6): a row written before the slice (no id) adopts the message's id and skips as before: no reset, no gap.</summary>
    [Fact]
    public async Task ARowWithoutAnId_AdoptsTheMessagesId_AndSkipsAsBefore()
    {
        await using var service = await NewServiceAsync();
        await StoreAsync(service, 0, 4, null);

        var results = await service.Handler.HandleBatchAsync([Fact(service, 0, 3, OldId), Fact(service, 0, 5, OldId)], service.Watermark, Ct);

        Assert.Equal([FactResults.Duplicate, FactResults.Processed], results);
        Assert.Equal(0, service.Metrics.Count(FactResults.TopicRecreated));
        Assert.Equal(0, service.Metrics.Count(FactResults.WatermarkGap));
        Assert.Equal((5L, OldId), await RowAsync(service, 0));
    }

    /// <summary>T5 (TI7, the gate's half): a message without its topic's id cannot be judged; the gate throws, it never guesses.</summary>
    [Fact]
    public async Task AMessageWithoutAnId_Throws()
    {
        await using var service = await NewServiceAsync();
        await StoreAsync(service, 0, 4, OldId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.Handler.HandleBatchAsync([Fact(service, 0, 3, topicId: null)], service.Watermark, Ct));
        Assert.Equal((4L, OldId), await RowAsync(service, 0));
        Assert.Equal(0L, await service.CountAsync("SELECT count(*) FROM ledger"));

        // Without a watermark (TI8) a message without an id is handled as before.
        Assert.Equal([FactResults.Processed], await service.Handler.HandleBatchAsync([Fact(service, 0, 3, topicId: null)], Ct));
    }

    /// <summary>
    /// T6: the reset is written in the handler's transaction: a batch that throws leaves the old id and offset; the retry resets
    /// again (and counts the recreate again).
    /// </summary>
    [Fact]
    public async Task AResetIsWrittenInTheHandlersTransaction()
    {
        await using var service = await NewServiceAsync();
        await StoreAsync(service, 0, 9, OldId);
        service.Handler.FailureHook = m => m.Offset == 1 ? new InvalidOperationException("the handler failed") : null;
        List<FactMessage> batch = [Fact(service, 0, 0, NewId, end: 15), Fact(service, 0, 1, NewId, end: 15)];

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Handler.HandleBatchAsync(batch, service.Watermark, Ct));
        Assert.Equal((9L, OldId), await RowAsync(service, 0));
        Assert.Equal(0L, await service.CountAsync("SELECT count(*) FROM ledger"));

        service.Handler.FailureHook = null;
        Assert.Equal([FactResults.Processed, FactResults.Processed], await service.Handler.HandleBatchAsync(batch, service.Watermark, Ct));
        Assert.Equal((1L, NewId), await RowAsync(service, 0));
        Assert.Equal(2, service.Metrics.Count(FactResults.TopicRecreated));
    }
}
