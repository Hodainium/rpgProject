using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Migrations;
using Rpg.GameServerApi.Observability;
using Rpg.GameServerApi.Outbox;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec settlement-outbox, the relay (sections 2.1, 2.3, 3.2, 3.4) and the failure rows F9â€“F13: ordering per key, backoff,
/// permanent versus transient failures, two relays, a crash after the publish, and (against the real Kafka) acceptance
/// scenario 3 as spec kafka-jobs words it. The relay runs by hand (<c>RunOnceAsync</c>), mostly over fake sinks, so every
/// case is deterministic. Since spec kafka-jobs the only destination is <c>kafka</c>.
/// </summary>
[Collection(StackCollection.Name)]
public class OutboxTests(StackFixture stack)
{
    private static readonly Dictionary<string, string?> Paused = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Spec economy-rewards 3.8, F11 (moved from the API's reward-rule tests in economy-split PR 4b): the outbox writer's trace parent.</summary>
    [Fact]
    public async Task AnExplicitTraceParent_WinsOverTheCurrentActivity_AndNoActivityStoresNull()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.Services.GetRequiredService<MigrationRunner>().EnsureMigratedAsync(Ct);
        var data = factory.Services.GetRequiredService<NpgsqlDataSource>();
        const string explicitParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";

        await using (var connection = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka,
                VerifyTopics.Steps, "k", "explicit", "{}", explicitParent), Ct);
            await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka,
                VerifyTopics.Steps, "k", "none", "{}"), Ct);
            await transaction.CommitAsync(Ct);
        }

        await using var explicitRow = data.CreateCommand("SELECT traceparent FROM outbox WHERE type = 'explicit'");
        Assert.Equal(explicitParent, (string?)await explicitRow.ExecuteScalarAsync(Ct));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE type = 'none' AND traceparent IS NOT NULL"));
    }

    [Fact]
    public async Task Relay_PublishesInOrder_AndOnlyTheEarliestRowOfAKeyPerPass()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var sink = new FakeSink(OutboxDestination.Kafka);
        var relay = Relay(factory, sink);
        await InsertAsync(factory, "a", "a1");
        await InsertAsync(factory, "a", "a2");
        await InsertAsync(factory, "b", "b1");

        var first = await relay.RunOnceAsync(Ct);
        var second = await relay.RunOnceAsync(Ct);
        var third = await relay.RunOnceAsync(Ct);

        Assert.Equal((2, 1, 0), (first, second, third));  // a2 waits for a1: a key's rows never overtake each other
        Assert.Equal(["a1", "b1", "a2"], sink.Published.Select(r => r.Type));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));   // spec data-retention DR4: deleted on confirm
    }

    [Fact]
    public async Task Relay_ATransientFailure_BacksOff_AndBlocksOnlyThatKey()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var sink = new FakeSink(OutboxDestination.Kafka) { FailKeys = { "a" } };
        var relay = Relay(factory, sink, new OutboxOptions { BackoffBase = TimeSpan.FromMinutes(5), BackoffCap = TimeSpan.FromMinutes(5) });
        await InsertAsync(factory, "a", "a1");
        await InsertAsync(factory, "a", "a2");
        await InsertAsync(factory, "b", "b1");

        await relay.RunOnceAsync(Ct);
        await relay.RunOnceAsync(Ct);  // a1 is backing off, a2 is behind it, b1 is already out

        Assert.Equal(["b1"], sink.Published.Select(r => r.Type));
        Assert.Equal(1L, await ScalarAsync(factory, "SELECT attempts::bigint FROM outbox WHERE type = 'a1'"));  // the backoff pass leased nothing
        Assert.Equal(2L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE published_at IS NULL AND dead_lettered_at IS NULL"));

        sink.FailKeys.Clear();  // the destination heals; the backoff is cut short by hand
        await ExecuteAsync(factory, "UPDATE outbox SET leased_until = NULL WHERE type = 'a1'");
        await relay.RunOnceAsync(Ct);
        await relay.RunOnceAsync(Ct);

        Assert.Equal(["b1", "a1", "a2"], sink.Published.Select(r => r.Type));  // none lost, none reordered (scenario 3)
    }

    [Fact]
    public async Task APermanentlyBadRow_IsDeadLetteredAtOnce_AndTheKeysNextRowFlows()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var sink = new FakeSink(OutboxDestination.Kafka) { PermanentTypes = { "bad" } };
        var relay = Relay(factory, sink);
        await InsertAsync(factory, "a", "bad");
        await InsertAsync(factory, "a", "good");

        await relay.RunOnceAsync(Ct);
        await relay.RunOnceAsync(Ct);

        Assert.Equal(["good"], sink.Published.Select(r => r.Type));  // F13
        Assert.Equal(1L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE type = 'bad' AND dead_lettered_at IS NOT NULL AND attempts = 1"));
        Assert.Contains("boom", await TextAsync(factory, "SELECT dead_letter_reason FROM outbox WHERE type = 'bad'"));
    }

    /// <summary>Spec drop-kafka 3.3: a verify job is never given up on for a transient failure, however long it lasts.</summary>
    [Fact]
    public async Task Relay_KafkaRows_NeverDeadLetterForTransientFailures()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var kafka = new FakeSink(OutboxDestination.Kafka) { FailKeys = { "j" } };
        var relay = Relay(factory, kafka, new OutboxOptions { BackoffBase = TimeSpan.Zero });
        await InsertAsync(factory, "j", "job");

        for (var i = 0; i < 25; i++)
        {
            await relay.RunOnceAsync(Ct);
        }

        Assert.Equal(0L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE type = 'job' AND dead_lettered_at IS NOT NULL"));
        Assert.Equal(25L, await ScalarAsync(factory, "SELECT attempts::bigint FROM outbox WHERE type = 'job'"));

        kafka.FailKeys.Clear();
        await relay.RunOnceAsync(Ct);
        Assert.Equal(["job"], kafka.Published.Select(r => r.Type));
    }

    /// <summary>Spec drop-kafka 3.3: the outbox refuses a row for the removed destination.</summary>
    [Fact]
    public async Task TheOutbox_RefusesARedpandaRow()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var refused = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(factory, "a", "event", "redpanda"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, refused.SqlState);
    }

    [Fact]
    public async Task RelayCrashAfterPublish_PublishesAgain_WithTheSameEventId()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var sink = new FakeSink(OutboxDestination.Kafka);
        var relay = Relay(factory, sink);
        var id = await InsertAsync(factory, "a", "a1");

        // Spec data-retention F3b: the publish was confirmed but the process died before its delete; once the dead relay's lease
        // expires the row is taken as it was.
        var restore = await LoseTheDeleteAsync(factory);
        await relay.RunOnceAsync(Ct);
        await restore();
        await relay.RunOnceAsync(Ct);

        Assert.Equal([id, id], sink.Published.Select(r => r.Id));  // F11: at-least-once, same id, consumers dedupe
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));
    }

    [Fact]
    public async Task ALeaseOfACrashedRelay_ExpiresAndTheRowIsTakenAgain()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var store = factory.Services.GetRequiredService<OutboxStore>();
        await InsertAsync(factory, "a", "a1");
        var now = DateTimeOffset.UtcNow;

        var leased = await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now, Ct);
        var during = await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now.AddSeconds(5), Ct);
        var after = await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now.AddSeconds(31), Ct);

        Assert.Single(leased);
        Assert.Empty(during);
        Assert.Equal(leased[0].Id, Assert.Single(after).Id);
        Assert.Equal(2, after[0].Attempts);
    }

    /// <summary>
    /// Review fix (migration 0009): `seq` is drawn at insert, so a transaction that wrote a key's earlier row can commit after
    /// one that wrote its later row. The later row must wait until the earlier one is committed, then go out after it.
    /// </summary>
    [Fact]
    public async Task AKeysEarlierRow_CommittedAfterALaterOne_IsStillPublishedFirst()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var sink = new FakeSink(OutboxDestination.Kafka);
        var relay = Relay(factory, sink);
        await factory.Services.GetRequiredService<MigrationRunner>().EnsureMigratedAsync(Ct);
        await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);
        await using var slow = await connection.BeginTransactionAsync(Ct);
        await OutboxWriter.InsertAsync(connection, slow, new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka,
            VerifyTopics.Steps, "p1", "first", "{}"), Ct);   // seq N, not committed yet
        await InsertAsync(factory, "p1", "second");                     // seq N+1, committed at once

        Assert.Equal(0, await relay.RunOnceAsync(Ct));               // N+1 waits: N may still commit
        await slow.CommitAsync(Ct);
        await relay.RunOnceAsync(Ct);
        await relay.RunOnceAsync(Ct);

        Assert.Equal(["first", "second"], sink.Published.Select(r => r.Type));
    }

    /// <summary>
    /// Review fix (lease fencing): once a lease ran out and another relay leased the row, the first relay's renew, delete on
    /// confirm, retry, release and dead letter all touch nothing; only the current holder's do. Spec data-retention F3: the
    /// confirmed delete is fenced like the mark it replaced, and the current holder's removes the row.
    /// </summary>
    [Fact]
    public async Task ARelayWhoseLeaseRanOut_CanNeitherPublishNorUpdateTheRow()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var store = factory.Services.GetRequiredService<OutboxStore>();
        await InsertAsync(factory, "a", "a1");
        var now = DateTimeOffset.UtcNow;
        var stale = Assert.Single(await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now, Ct));
        var current = Assert.Single(await store.LeaseAsync(10, TimeSpan.FromSeconds(30), now.AddSeconds(31), Ct));

        Assert.NotEqual(stale.LeaseToken, current.LeaseToken);
        Assert.False(await store.RenewAsync(stale, now.AddMinutes(1), Ct));
        Assert.Equal(0, await store.DeleteConfirmedAsync(stale, Ct));
        Assert.Equal(0, await store.ScheduleRetryAsync(stale, now.AddMinutes(5), Ct));
        Assert.Equal(0, await store.ReleaseAsync([stale], Ct));
        Assert.Equal(0, await store.DeadLetterAsync(stale, "stale", now, Ct));
        Assert.Equal(2L, await ScalarAsync(factory, "SELECT attempts::bigint FROM outbox"));   // the stale release took nothing back

        Assert.True(await store.RenewAsync(current, now.AddMinutes(1), Ct));
        Assert.Equal(1, await store.DeleteConfirmedAsync(current, Ct));
        Assert.False(await store.RenewAsync(current, now.AddMinutes(1), Ct));                // published: nothing left to hold
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));          // DR4: deleted on confirm
    }

    /// <summary>
    /// Spec kafka-jobs 2 step 3: a step job goes to verify.steps with the key runId:stepNo, the outbox row's id as its
    /// message-id, x-attempt 0 and the publish span's traceparent. A relay crash between the delivery report and the mark
    /// produces it again with the same message-id (at-least-once; the worker's step guard makes the repeat a duplicate). Since spec
    /// data-retention DR4 the crash falls between the delivery report and the delete.
    /// </summary>
    [Fact]
    public async Task AKafkaJob_CarriesItsKeyAndOutboxId_AndARelayCrashSendsItAgainWithTheSameId()
    {
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == OutboxRelay.Source.Name,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        using var probe = KafkaProbe.For(factory);
        await factory.KafkaReadyAsync();
        var run = Guid.NewGuid();
        var id = await InsertJobAsync(factory, run, 3);
        var relay = factory.Services.GetRequiredService<OutboxRelay>();

        var restore = await LoseTheDeleteAsync(factory);
        Assert.Equal(1, await relay.RunOnceAsync(Ct));
        await restore();                                                                              // the delete never happened
        Assert.Equal(1, await relay.RunOnceAsync(Ct));

        var messages = probe.Read(atLeast: 2);
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m =>
        {
            Assert.Equal((run, 3), (m.Job!.RunId, m.Job.StepNo));
            Assert.Equal($"{run:D}:3", m.Key);
            Assert.Equal(id.ToString("D"), m.MessageId);
            Assert.Equal(0, m.Attempt);
            Assert.True(System.Diagnostics.ActivityContext.TryParse(m.TraceParent, null, out _), m.TraceParent);
        });
        Assert.Single(messages.Select(m => m.Partition).Distinct());   // same key, same partition
    }

    /// <summary>Spec kafka-jobs F16: MsgSizeTooLarge is permanent, so the row is dead-lettered at once, never retried.</summary>
    [Fact]
    public async Task AnOversizedJob_IsDeadLetteredAtOnce()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        var job = new VerifyStepJob(Guid.NewGuid(), 0, 0, new string('r', 2_000_000), DateTimeOffset.UtcNow);
        await InsertAsync(factory, $"{job.RunId:D}/0/0", nameof(VerifyStepJob), OutboxDestination.Kafka, VerifyTopics.Steps,
            System.Text.Json.JsonSerializer.Serialize(job, Rpg.Contracts.Serialization.RpgJson.Options));

        await factory.Services.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);

        Assert.Equal(1L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL AND dead_letter_reason LIKE 'the job is too large%'"));
        Assert.Equal(1L, await ScalarAsync(factory, "SELECT attempts::bigint FROM outbox"));
    }

    [Fact]
    public async Task TwoRelays_NeverPublishTheSameRowAtOnce_AndKeepKeyOrder()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var published = new ConcurrentQueue<OutboxRow>();
        var slow = new FakeSink(OutboxDestination.Kafka) { Delay = TimeSpan.FromMilliseconds(30), Shared = published };
        var relays = new[] { Relay(factory, slow), Relay(factory, slow) };
        foreach (var key in new[] { "k1", "k2", "k3", "k4" })
        {
            for (var n = 1; n <= 5; n++)
            {
                await InsertAsync(factory, key, $"{key}-{n}");
            }
        }

        await Task.WhenAll(relays.Select(async relay =>
        {
            for (var i = 0; i < 30; i++)
            {
                await relay.RunOnceAsync(Ct);
                await Task.Delay(10, Ct);
            }
        }));

        Assert.Equal(20, published.Count);
        Assert.Equal(20, published.Select(r => r.Id).Distinct().Count());  // F12: SKIP LOCKED plus the lease
        foreach (var key in new[] { "k1", "k2", "k3", "k4" })
        {
            Assert.Equal(Enumerable.Range(1, 5).Select(n => $"{key}-{n}"),
                published.Where(r => r.Key == key).Select(r => r.Type));
        }
    }

    [Fact]
    public async Task Monitor_ExportsTheOutboxLag()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await InsertAsync(factory, "a", "a1");
        await InsertAsync(factory, "b", "dead");
        await ExecuteAsync(factory, "UPDATE outbox SET created_at = now() - interval '2 minutes' WHERE type = 'a1'");
        await ExecuteAsync(factory, "UPDATE outbox SET dead_lettered_at = now(), dead_letter_reason = 'x' WHERE type = 'dead'");

        await factory.Services.GetRequiredService<OutboxMonitor>().CountOnceAsync(Ct);
        var metrics = await PollMetricsAsync(factory, text => text.Contains("rpg_outbox_pending"));

        Assert.Equal("1", Sample(metrics, "rpg_outbox_pending", "destination=\"kafka\""));
        Assert.Equal("1", Sample(metrics, "rpg_outbox_dead_lettered", "destination=\"kafka\""));
        Assert.InRange(double.Parse(Sample(metrics, "rpg_outbox_oldest_unpublished_age_seconds", "destination=\"kafka\"")!,
            System.Globalization.CultureInfo.InvariantCulture), 110, 200);
        Assert.Null(Sample(metrics, "rpg_outbox_pending", "destination=\"rabbit\""));   // spec kafka-jobs 5: no such series
    }

    // ---- against the real Kafka ----

    /// <summary>
    /// Acceptance scenario 3 (spec kafka-jobs F3): Kafka is down while steps are written. Their jobs commit and wait in the
    /// outbox (backing off, never dead-lettered); once it is back every job is published, in order. A send in flight when the
    /// broker froze may still land after it returns, so a job can arrive twice (at-least-once, the same message id: the
    /// worker's guarded step update makes the second a no-op); none is lost.
    /// </summary>
    [Fact]
    public async Task KafkaDown_EveryJobDrainsWhenItReturns()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        using var probe = KafkaProbe.For(factory);
        await factory.KafkaReadyAsync();
        var relay = new OutboxRelay(factory.Services.GetRequiredService<OutboxStore>(),
            factory.Services.GetServices<IOutboxSink>(), Options.Create(new OutboxOptions { BackoffBase = TimeSpan.Zero }),
            factory.Services.GetRequiredService<RpgMetrics>(), TimeProvider.System, NullLogger<OutboxRelay>.Instance);
        var run = Guid.NewGuid();
        var ids = new List<Guid> { await InsertJobAsync(factory, run, 0) };
        Assert.Equal(1, await relay.RunOnceAsync(Ct));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));   // DR4: deleted on confirm

        await Docker("pause", stack.Redpanda.Id);
        try
        {
            for (var step = 1; step <= 3; step++)
            {
                ids.Add(await InsertJobAsync(factory, run, step));   // the step commits: the API needs only Postgres
            }

            await relay.RunOnceAsync(Ct);   // the send times out within message.timeout.ms; the rows back off
            Assert.Equal(3L, await ScalarAsync(factory,
                "SELECT count(*) FROM outbox WHERE published_at IS NULL AND dead_lettered_at IS NULL"));
            Assert.True(await ScalarAsync(factory, "SELECT max(attempts)::bigint FROM outbox WHERE published_at IS NULL") >= 1);
        }
        finally
        {
            await Docker("unpause", stack.Redpanda.Id);
        }

        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE published_at IS NULL") > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the outbox did not drain after Kafka returned");
            await relay.RunOnceAsync(Ct);
            await Task.Delay(200, Ct);
        }

        var received = probe.Read(atLeast: 4);
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL"));
        // Every job arrived and none was lost. Each step's job has its own key (runId:stepNo), so the four land on different
        // partitions and Kafka orders them only within one: no order across steps is promised (spec kafka-jobs K2), and none
        // is needed (the aggregator joins the verdicts). The relay still published them in seq order.
        Assert.Equal(ids.Order(), received.Select(m => Guid.Parse(m.MessageId!)).Distinct().Order());
        Assert.Equal([0, 1, 2, 3], received.DistinctBy(m => m.MessageId).Select(m => m.Job!.StepNo).Order());
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));   // spec data-retention F7: it ends empty
    }

    // ---- helpers ----

    // ---- Trace continuity (spec economy-rewards 3.8, F11) ----

    [Fact]
    public async Task ThePublishSpan_IsAChildOfTheSpanThatWroteTheRow()
    {
        var started = new ConcurrentQueue<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == OutboxRelay.Source.Name,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = started.Enqueue,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var sink = new FakeSink(OutboxDestination.Kafka);
        var traceparent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        await InsertAsync(factory, "a", "traced", traceParent: traceparent);

        await Relay(factory, sink).RunOnceAsync(Ct);

        var publish = Assert.Single(started, a => a.OperationName == "outbox.publish");
        Assert.Equal(System.Diagnostics.ActivityTraceId.CreateFromString("0af7651916cd43dd8448eb211c80319c"), publish.TraceId);
        Assert.Equal("b7ad6b7169203331", publish.ParentSpanId.ToString());
        Assert.Equal(traceparent, Assert.Single(sink.Published).TraceParent);  // the sinks send this as the traceparent header
    }

    /// <summary>Spec economy-rewards 3.8 (moved here by spec drop-kafka): a job row stores the request's trace parent.</summary>
    [Fact]
    public async Task ARunStart_StoresTheRequestsTraceParent_OnItsJobRow()
    {
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var traceId = System.Diagnostics.ActivityTraceId.CreateRandom();
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("traceparent", $"00-{traceId}-{System.Diagnostics.ActivitySpanId.CreateRandom()}-01");
        var client = new Rpg.Client.GameServerClient(http) { AccessToken = Token(factory, "alice") };

        var run = await client.StartFencedRunAsync(
            new RunStartRequest(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"], Session: null), Ct);

        var stored = await TextAsync(factory, $"SELECT traceparent FROM outbox WHERE key = '{run.RunId}/0/0'");
        Assert.True(System.Diagnostics.ActivityContext.TryParse(stored, null, out var context), stored);
        Assert.Equal(traceId, context.TraceId);   // the job says which request wrote it
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-traceparent")]
    [InlineData("00-zzzz-yyyy-01")]
    public async Task ARowWithNoOrAMalformedTraceParent_StillPublishes(string? traceparent)
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var sink = new FakeSink(OutboxDestination.Kafka);
        await InsertAsync(factory, "a", "plain", traceParent: traceparent ?? "", clearTrace: traceparent is null);

        var published = await Relay(factory, sink).RunOnceAsync(Ct);

        Assert.Equal(1, published);  // F11: no parent span, no failure, no retry
        Assert.Equal(["plain"], sink.Published.Select(r => r.Type));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM outbox"));   // published and deleted (DR4)
    }

    private static OutboxRelay Relay(ApiFactory factory, FakeSink sink, OutboxOptions? options = null) =>
        new(factory.Services.GetRequiredService<OutboxStore>(), [sink],
            Options.Create(options ?? new OutboxOptions { BackoffBase = TimeSpan.Zero }),
            factory.Services.GetRequiredService<RpgMetrics>(), TimeProvider.System, NullLogger<OutboxRelay>.Instance);

    /// <summary>A step's job, written the way the upload writes one (key <c>{run}/{epoch}/{step}</c>).</summary>
    private static Task<Guid> InsertJobAsync(ApiFactory factory, Guid run, int step) =>
        InsertAsync(factory, $"{run:D}/0/{step}", nameof(VerifyStepJob), topic: VerifyTopics.Steps,
            payload: System.Text.Json.JsonSerializer.Serialize(new VerifyStepJob(run, 0, step, "test-ruleset", DateTimeOffset.UtcNow),
                Rpg.Contracts.Serialization.RpgJson.Options));

    /// <summary>A row written the way the API writes one; the payload is a stand-in.</summary>
    private static async Task<Guid> InsertAsync(ApiFactory factory, string key, string type,
        string destination = OutboxDestination.Kafka, string? topic = null, string payload = "{}",
        string? traceParent = null, bool clearTrace = false)
    {
        var id = Guid.NewGuid();
        await factory.Services.GetRequiredService<MigrationRunner>().EnsureMigratedAsync(Ct);
        await using var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(id, destination,
            topic ?? VerifyTopics.Steps, key, type,
            payload, traceParent), Ct);
        await transaction.CommitAsync(Ct);
        if (clearTrace)
        {
            await ExecuteAsync(factory, $"UPDATE outbox SET traceparent = NULL WHERE id = '{id}'");
        }

        return id;
    }

    /// <summary>
    /// Spec data-retention F3b: the next pass's deletes are lost, as when the relay dies between the broker's confirm and its delete.
    /// Copies the outbox as it is now (the rows <paramref name="where"/> names); the returned call puts the copied rows back (unleased,
    /// as once the dead relay's lease ran out).
    /// </summary>
    internal static async Task<Func<Task>> LoseTheDeleteAsync(ApiFactory factory, string where = "true")
    {
        await ExecuteAsync(factory, $"DROP TABLE IF EXISTS outbox_lost; CREATE TABLE outbox_lost AS SELECT * FROM outbox WHERE {where}");
        return () => ExecuteAsync(factory,
            "INSERT INTO outbox OVERRIDING SYSTEM VALUE SELECT * FROM outbox_lost ON CONFLICT DO NOTHING; DROP TABLE outbox_lost");
    }

    private static async Task ExecuteAsync(ApiFactory factory, string sql)
    {
        await factory.Services.GetRequiredService<MigrationRunner>().EnsureMigratedAsync(Ct);
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<string> TextAsync(ApiFactory factory, string sql)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static string? Sample(string metrics, string name, params string[] labels) =>
        metrics.Split('\n')
            .Where(line => (line.StartsWith(name + "{", StringComparison.Ordinal) || line.StartsWith(name + " ", StringComparison.Ordinal))
                           && labels.All(line.Contains))
            .Select(line => line[(Math.Max(line.LastIndexOf('}'), name.Length - 1) + 1)..].Trim().Split(' ')[0])
            .FirstOrDefault();

    private static async Task Docker(string verb, string container)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("docker", $"{verb} {container}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        await process.WaitForExitAsync(Ct);
        Assert.Equal(0, process.ExitCode);
    }

    private sealed class FakeSink(string destination) : IOutboxSink
    {
        private readonly object _gate = new();
        private readonly List<OutboxRow> _published = [];

        public string Destination => destination;

        public HashSet<string> FailKeys { get; } = [];

        public HashSet<string> PermanentTypes { get; } = [];

        public TimeSpan Delay { get; init; }

        public ConcurrentQueue<OutboxRow>? Shared { get; init; }

        public IReadOnlyList<OutboxRow> Published
        {
            get
            {
                lock (_gate)
                {
                    return [.. _published];
                }
            }
        }

        public async Task PublishAsync(OutboxRow row, CancellationToken ct)
        {
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, ct);
            }

            if (PermanentTypes.Contains(row.Type))
            {
                throw new OutboxPermanentException("boom: cannot serialise");
            }

            if (FailKeys.Contains(row.Key))
            {
                throw new InvalidOperationException("the destination is down");
            }

            lock (_gate)
            {
                _published.Add(row);
            }

            Shared?.Enqueue(row);
        }
    }
}
