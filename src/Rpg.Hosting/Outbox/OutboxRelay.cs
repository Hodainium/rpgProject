using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Rpg.Hosting.Outbox;

/// <summary>
/// The relay's instruments (spec settlement-outbox 5). Each service keeps its own metric names (Runs: <c>rpg_outbox_*</c>);
/// labels are the destination, the row type and the result: small fixed sets.
/// </summary>
public interface IOutboxMetrics
{
    /// <param name="result">ok | failed.</param>
    void OutboxPublished(string destination, string type, string result);

    void OutboxPublishDuration(string destination, TimeSpan duration);
}

/// <summary>
/// The outbox relay (spec settlement-outbox 2.1): leases rows, publishes each to its destination with a confirm, then deletes
/// it (spec data-retention DR4: delete on confirm, instead of marking it published). At-least-once: a crash between the confirm
/// and the delete publishes the row again, with the same message id (F3b).
/// A permanent failure dead-letters the row at once; a transient one backs off and blocks only that row's key. Shared since
/// spec economy-split E14: one relay per service, over its own table and sinks.
/// </summary>
public sealed class OutboxRelay(OutboxStore store, IEnumerable<IOutboxSink> sinks, IOptions<OutboxOptions> options,
    IOutboxMetrics metrics, TimeProvider clock, ILogger<OutboxRelay> logger) : BackgroundService
{
    public static readonly ActivitySource Source = new("Rpg.Hosting.Outbox");

    private readonly IReadOnlyDictionary<string, IOutboxSink> _sinks = sinks.ToDictionary(s => s.Destination);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = 0;
            try
            {
                if (options.Value.Enabled)
                {
                    worked = await RunOnceAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Outbox poll failed: {Message}", ex.Message);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (worked == 0)
            {
                try
                {
                    await Task.Delay(options.Value.PollInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>One lease-and-publish pass (tests call it directly). Returns how many rows it took.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var settings = options.Value;
        var rows = await store.LeaseAsync(settings.BatchSize, settings.Lease, clock.GetUtcNow(), ct);
        // Destinations run side by side (only Kafka since spec kafka-jobs). Within one destination rows go in
        // order; a transient failure backs off only its own key, and a run of failures (the destination is down) ends the
        // pass so the rest of the batch is not made to wait out a timeout each.
        await Task.WhenAll(rows.GroupBy(r => r.Destination).Select(group => PublishGroupAsync(group.ToList(), ct)));
        return rows.Count;
    }

    /// <summary>Consecutive transient failures after which the rest of a destination's batch is given back.</summary>
    private const int FailureBreaker = 3;

    private async Task PublishGroupAsync(List<OutboxRow> rows, CancellationToken ct)
    {
        var failures = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!_sinks.TryGetValue(row.Destination, out var sink))
            {
                await store.DeadLetterAsync(row, $"no sink for '{row.Destination}'", clock.GetUtcNow(), ct);
                metrics.OutboxPublished(row.Destination, row.Type, "failed");
                continue;
            }

            // Fencing: publish only while this relay still holds the lease, and give the publish a whole lease to finish.
            // A batch can take longer than one lease; a row whose lease ran out may already be with another relay, which
            // may have published it and the next row of its key. Publishing it again now would put it after that row.
            if (!await store.RenewAsync(row, clock.GetUtcNow() + options.Value.Lease, ct))
            {
                logger.LogWarning("Outbox row {Id} ({Type}): the lease ran out and another relay holds it; skipped", row.Id,
                    row.Type);
                continue;
            }

            ActivityContext.TryParse(row.TraceParent, null, out var parent);
            using var activity = Source.StartActivity("outbox.publish", ActivityKind.Producer, parent);
            activity?.SetTag("rpg.outbox.type", row.Type);
            var started = Stopwatch.GetTimestamp();
            try
            {
                await sink.PublishAsync(row, ct);
                metrics.OutboxPublished(row.Destination, row.Type, "ok");
                metrics.OutboxPublishDuration(row.Destination, Stopwatch.GetElapsedTime(started));
                failures = 0;
                try
                {
                    await store.DeleteConfirmedAsync(row, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Delivered but not deleted (F3b): not a publish failure. The lease expires and the row goes out again with
                    // the same event id (at-least-once); it must never be counted as failed or dead-lettered.
                    logger.LogWarning("Outbox row {Id} ({Type}) was published but not deleted: {Message}", row.Id, row.Type,
                        ex.Message);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await ReleaseAsync(rows.Skip(i));
                throw;
            }
            catch (OutboxPermanentException ex)
            {
                logger.LogError("Outbox row {Id} ({Type}) dead-lettered: {Reason}", row.Id, row.Type, ex.Message);
                await store.DeadLetterAsync(row, ex.Message, clock.GetUtcNow(), CancellationToken.None);
                metrics.OutboxPublished(row.Destination, row.Type, "failed");
            }
            catch (Exception ex)
            {
                metrics.OutboxPublished(row.Destination, row.Type, "failed");
                // A transient failure is never a dead letter: a verify job must not be lost to a long broker outage
                // (acceptance scenario 3). It backs off and blocks only its own key.
                logger.LogWarning("Outbox row {Id} ({Type}) not published (attempt {Attempts}): {Message}", row.Id,
                    row.Type, row.Attempts, ex.Message);
                await store.ScheduleRetryAsync(row, clock.GetUtcNow() + options.Value.Backoff(row.Attempts),
                    CancellationToken.None);

                if (++failures >= FailureBreaker)
                {
                    await ReleaseAsync(rows.Skip(i + 1));
                    return;
                }
            }
        }
    }

    private async Task ReleaseAsync(IEnumerable<OutboxRow> rest)
    {
        var rows = rest.ToArray();
        if (rows.Length > 0)
        {
            await store.ReleaseAsync(rows, CancellationToken.None);
        }
    }
}
