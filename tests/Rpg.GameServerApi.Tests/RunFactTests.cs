using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Outbox;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Verification;
using static Rpg.GameServerApi.Tests.RunTests;

namespace Rpg.GameServerApi.Tests;

/// <summary>
/// Spec game-analytics 6.2, the API half: the facts the run endpoints write in their own transactions (G4, G10, F10), the
/// sink's split into one Kafka message per action with the fact headers (3.3, F12), the fact topics (G3), and the schema
/// registry's BACKWARD check of the committed schemas (G11). Each factory has a database of its own.
/// </summary>
[Collection(StackCollection.Name)]
public class RunFactTests(StackFixture stack)
{
    private static readonly RunStartRequest Start = new(ApiFactory.TestRuleset, "descent", ["warrior", "cleric", "ranger"],
        Session: null);

    private static readonly Dictionary<string, string?> Paused = new()
    {
        ["Outbox:Enabled"] = "false",
        ["Monitors:Interval"] = "01:00:00",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<string>> TextsAsync(ApiFactory factory, string sql, params object[] values)
    {
        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetValue(0).ToString()!);
        }

        return rows;
    }

    /// <summary>Every envelope of <paramref name="type"/> in the outbox, rows in insert order, a row's array flattened.</summary>
    private static async Task<List<JsonElement>> FactsAsync(ApiFactory factory, string type)
    {
        var facts = new List<JsonElement>();
        foreach (var row in await TextsAsync(factory, "SELECT payload::text FROM outbox WHERE type = $1 ORDER BY seq", type))
        {
            var element = JsonDocument.Parse(row).RootElement.Clone();
            facts.AddRange(element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [element]);
        }

        return facts;
    }

    private static int Seq(JsonElement envelope) => envelope.GetProperty("payload").GetProperty("seq").GetInt32();

    private static string? Status(JsonElement envelope) => envelope.GetProperty("payload").GetProperty("status").GetString();

    private static RunActionRequest[] Rooms(int from, int to) =>
        [.. Enumerable.Range(from, to - from + 1).Select(seq => RunLog.Room(seq))];

    // ---- what the endpoints write (G4, G10) ------------------------------------------------------------------------

    [Fact]
    public async Task AnUpload_IsOneRowOfItsNewActions_ARetryNone_AnOverlapOnlyTheNewOnes()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        var player = factory.PlayerIdFor("alice");

        await client.SendActionsAsync(run.RunId, RunLog.Batch([RunLog.Start(), RunLog.Battle(run.RunId, 2), .. Rooms(3, 4)]), Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch([RunLog.Start(), RunLog.Battle(run.RunId, 2), .. Rooms(3, 4)]), Ct);   // a retry
        await client.SendActionsAsync(run.RunId, RunLog.Batch(Rooms(3, 6)), Ct);   // overlaps 3-4

        Assert.Equal([FactIds.ActionsRow(runId, 0, 1).ToString(), FactIds.ActionsRow(runId, 0, 5).ToString()],
            await TextsAsync(factory, "SELECT id::text FROM outbox WHERE type = $1 ORDER BY seq", FactTypes.RunActionAccepted));
        Assert.Equal([$"{FactTopics.RunActions}|{player:D}"], await TextsAsync(factory,
            "SELECT DISTINCT topic || '|' || key FROM outbox WHERE type = $1", FactTypes.RunActionAccepted));
        var accepted = await FactsAsync(factory, FactTypes.RunActionAccepted);
        Assert.Equal([1, 2, 3, 4, 5, 6], accepted.Select(Seq));
        Assert.Equal(accepted.Select(f => FactIds.Action(runId, 0, Seq(f)).ToString()),
            accepted.Select(f => f.GetProperty("eventId").GetString()));
        Assert.All(accepted, f =>
        {
            Assert.Equal((player, runId), (f.GetProperty("playerId").GetGuid(), f.GetProperty("runId").GetGuid()));
            Assert.False(f.GetProperty("payload").TryGetProperty("snapshot", out _));
            Assert.False(f.GetProperty("payload").TryGetProperty("stateHash", out _));
        });
        Assert.Equal(run.RunId + "/f0/c5", accepted[1].GetProperty("payload").GetProperty("action").GetProperty("battle")
            .GetProperty("battleId").GetString());   // the battle as uploaded
        // The times as stored (microseconds): what ActionVerified and the backfill read back for the same action.
        await using var stored = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand(
            $"SELECT played_at, received_at FROM run_actions WHERE run_id = '{run.RunId}' AND seq = 1");
        await using var reader = await stored.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal((reader.GetFieldValue<DateTimeOffset>(0), reader.GetFieldValue<DateTimeOffset>(1)),
            (accepted[0].GetProperty("payload").GetProperty("playedAt").GetDateTimeOffset(),
             accepted[0].GetProperty("payload").GetProperty("receivedAt").GetDateTimeOffset()));
    }

    /// <summary>F10: a fact exists exactly when its change committed. An upload refused after its first writes leaves none.</summary>
    [Fact]
    public async Task ARefusedUpload_WritesNoFact()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start()), Ct);

        // Seq 2 is stored inside the transaction, then the battle at seq 3 reuses a stored battle id: a conflict, all undone.
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Battle(run.RunId, 2, cell: 7)), Ct);
        await Assert.ThrowsAsync<GameServerApiException>(() => client.SendActionsAsync(run.RunId,
            RunLog.Batch(RunLog.Room(3), RunLog.Battle(run.RunId, 4, cell: 7)), Ct));

        Assert.Equal([1, 2], (await FactsAsync(factory, FactTypes.RunActionAccepted)).Select(Seq));
    }

    [Fact]
    public async Task AStart_IsRunStarted_AndAStartThatAbandons_AlsoEndsThePreviousRun()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var client = await ClientAsync(factory, "alice");
        var first = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(first.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2)), Ct);

        var second = await client.StartFencedRunAsync(Start, Ct);

        // The previous run's end goes out before the new run's start (one key, insert order).
        Assert.Equal([FactTypes.RunStarted, FactTypes.RunEnded, FactTypes.RunStarted], await TextsAsync(factory,
            "SELECT type FROM outbox WHERE topic = $1 ORDER BY seq", FactTopics.RunFacts));
        var started = await FactsAsync(factory, FactTypes.RunStarted);
        Assert.Equal([first.RunId, second.RunId], started.Select(f => f.GetProperty("runId").GetString()));
        Assert.Equal(["warrior", "cleric", "ranger"], started[0].GetProperty("payload").GetProperty("characterIds")
            .EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(ApiFactory.TestRuleset, started[0].GetProperty("payload").GetProperty("rulesetVersion").GetString());
        var ended = Assert.Single(await FactsAsync(factory, FactTypes.RunEnded));
        Assert.Equal((first.RunId, "Abandoned", 2), (ended.GetProperty("runId").GetString(), Status(ended),
            ended.GetProperty("payload").GetProperty("lastSeq").GetInt32()));
        Assert.Empty(await FactsAsync(factory, FactTypes.RunVerified));   // seq 2 was never verified
    }

    [Fact]
    public async Task TheAbandonEndpoint_IsRunEnded_AndAnEmptyRunWaitsForItsGenesisStep()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await client.AbandonRunAsync(run.RunId, Ct);
        await client.AbandonRunAsync(run.RunId, Ct);   // a retried cancel changes nothing

        Assert.Equal(["Abandoned"], (await FactsAsync(factory, FactTypes.RunEnded)).Select(Status));
        // No action was ever stored, but the genesis step can still be rejected: verified only once it is (I3; the worker
        // half is RunFactTests.AnEmptyAbandonedRun_*).
        Assert.Empty(await FactsAsync(factory, FactTypes.RunVerified));
    }

    [Theory]
    [InlineData(RunEndStatus.Lost)]
    [InlineData(RunEndStatus.Won)]
    public async Task TheEndEndpoint_ReportsItsEndAction_AndOnlyADeathEndsTheRunAtOnce(RunEndStatus status)
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        await client.SendActionsAsync(run.RunId, RunLog.Batch(RunLog.Start(), RunLog.Room(2), RunLog.NextFloor(3)), Ct);

        await client.EndRunAsync(run.RunId, RunLog.End(4, status), Ct);
        await client.EndRunAsync(run.RunId, RunLog.End(4, status), Ct);   // a retried end

        var accepted = await FactsAsync(factory, FactTypes.RunActionAccepted);
        Assert.Equal([1, 2, 3, 4], accepted.Select(Seq));
        Assert.Equal(RunActionTypes.End, accepted[3].GetProperty("payload").GetProperty("action").GetProperty("type").GetString());
        Assert.Equal(status == RunEndStatus.Lost ? ["Lost"] : [], (await FactsAsync(factory, FactTypes.RunEnded)).Select(Status));
        Assert.Empty(await FactsAsync(factory, FactTypes.RunVerified));   // seqs 2-4 wait for the verifier
    }

    // ---- the sink (3.3, F12) --------------------------------------------------------------------------------------

    private static async Task DrainAsync(ApiFactory factory)
    {
        var relay = factory.Services.GetRequiredService<OutboxRelay>();
        for (var pass = 0; pass < 20 && await relay.RunOnceAsync(Ct) > 0; pass++)
        {
            // A key's rows go one per pass, in order (settlement-outbox): the player's facts take a few passes.
        }
    }

    [Fact]
    public async Task AnActionsRow_IsOneMessagePerAction_InSeqOrder_OnThePlayersPartition_WithTheFactHeaders_AndARepublishKeepsTheIds()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        await client.SendActionsAsync(run.RunId, RunLog.Batch([RunLog.Start(), .. Rooms(2, 20)]), Ct);

        var restore = await OutboxTests.LoseTheDeleteAsync(factory, $"type = '{FactTypes.RunActionAccepted}'");
        await DrainAsync(factory);
        var first = probe.Read(FactTopics.RunActions, atLeast: 20);
        await restore();
        await DrainAsync(factory);   // the delete was lost (spec data-retention F3b): the whole row again (F12)
        var all = probe.Read(FactTopics.RunActions, atLeast: 40);

        Assert.Equal(20, first.Count);
        Assert.Equal(40, all.Count);
        var player = factory.PlayerIdFor("alice").ToString("D");
        Assert.All(all, m => Assert.Equal(player, m.Key));
        Assert.Single(all.Select(m => m.Partition).Distinct());
        var ids = Enumerable.Range(1, 20).Select(seq => FactIds.Action(runId, 0, seq).ToString()).ToList();
        Assert.Equal([.. ids, .. ids], all.OrderBy(m => m.Offset).Select(m => m.MessageId));   // in seq order, both times
        var headers = all[0].Headers;
        Assert.Equal((FactTypes.RunActionAccepted, "1"), (VerifyKafka.Header(headers, FactTopics.TypeHeader),
            VerifyKafka.Header(headers, FactTopics.SchemaVersionHeader)));
        Assert.True(long.TryParse(VerifyKafka.Header(headers, FactTopics.OccurredAtHeader), out var occurred)
                    && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - occurred) < 600_000);
        var started = Assert.Single(probe.Read(FactTopics.RunFacts));   // one envelope, unchanged
        Assert.Equal(FactIds.Started(runId).ToString(), started.MessageId);
    }

    /// <summary>
    /// F12 (<c>Partial_row_publish_is_republished_and_deduped</c>): the 7th of 20 deliveries fails (a delivery timeout, a
    /// transient error) while the other 19 go through. The row stays unpublished; its next pass publishes all 20 again, in seq
    /// order with the same ids, so a consumer that drops ids it has seen ends with each action once.
    /// </summary>
    [Fact]
    public async Task AnActionsRow_ThatFailsOnTheSeventhOfTwenty_IsRepublishedWhole_WithTheSameIds()
    {
        var produced = 0;
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        factory.TestServices = services => services.AddSingleton(new Rpg.GameServerApi.Infrastructure.KafkaProducerHook(
            producer => FailingProducer.Wrap(producer, topic => topic.EndsWith(FactTopics.RunActions, StringComparison.Ordinal)
                                                                && Interlocked.Increment(ref produced) == 7)));
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);
        var runId = Guid.Parse(run.RunId);
        await client.SendActionsAsync(run.RunId, RunLog.Batch([RunLog.Start(), .. Rooms(2, 20)]), Ct);

        await DrainAsync(factory);
        var ids = Enumerable.Range(1, 20).Select(seq => FactIds.Action(runId, 0, seq).ToString()).ToList();
        var partial = probe.Read(FactTopics.RunActions, atLeast: 19);
        Assert.Equal([.. ids.Where((_, i) => i != 6)], partial.OrderBy(m => m.Offset).Select(m => m.MessageId));
        Assert.Equal(["1"], await TextsAsync(factory,   // not published, not parked: tried again
            "SELECT attempts FROM outbox WHERE type = $1 AND published_at IS NULL AND dead_lettered_at IS NULL",
            FactTypes.RunActionAccepted));

        await ExecuteAsync(factory, $"UPDATE outbox SET leased_until = NULL WHERE type = '{FactTypes.RunActionAccepted}'");   // skip the backoff
        await DrainAsync(factory);

        var all = probe.Read(FactTopics.RunActions, atLeast: 39);
        Assert.Equal([.. ids.Where((_, i) => i != 6), .. ids], all.OrderBy(m => m.Offset).Select(m => m.MessageId));
        Assert.Equal(ids.Order(), all.Select(m => m.MessageId).Distinct().Order());   // deduped by id: each action once
        Assert.Empty(await TextsAsync(factory, "SELECT id::text FROM outbox WHERE type = $1 AND published_at IS NULL",
            FactTypes.RunActionAccepted));
    }

    /// <summary>
    /// The start's race with the previous run's end (review rounds 2 and 3): the start reads the previous run as Active, and
    /// before its abandon runs the run is ended (held here in an open transaction, as <c>EndAsync</c> or the verifier holds it).
    /// A win (Verifying) answers the start's existing refusal, the one it gives when it sees a Verifying run at once (409, 1101;
    /// the client shows it as a dialog): no new run, the win untouched. A Rejected run stays Rejected and the start goes on.
    /// Before the guard, the abandon overwrote either as Abandoned (a win lost, a rejected run reported verified).
    /// </summary>
    [Theory]
    [InlineData("Verifying")]
    [InlineData("Rejected")]
    public async Task AStartRacingThePreviousRunsEnd_NeverOverwritesIt(string endedAs)
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        var client = await ClientAsync(factory, "alice");
        var previous = await client.StartFencedRunAsync(Start, Ct);
        await using var ender = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);
        await using var ending = await ender.BeginTransactionAsync(Ct);
        await using (var end = new NpgsqlCommand("UPDATE runs SET status = $2, ended_at = now() WHERE run_id = $1", ender, ending))
        {
            end.Parameters.Add(new NpgsqlParameter { Value = Guid.Parse(previous.RunId) });
            end.Parameters.Add(new NpgsqlParameter { Value = endedAs });
            await end.ExecuteNonQueryAsync(Ct);
        }

        var start = client.StartFencedRunAsync(Start, Ct);
        await KafkaProbe.WaitUntilAsync(async () => await ScalarAsync(factory, """
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE 'UPDATE runs SET status = $2%'
            """) == 1, "the start's abandon to wait on the run row", TimeSpan.FromSeconds(30));
        await ending.CommitAsync(Ct);

        if (endedAs == "Verifying")
        {
            var refused = await Assert.ThrowsAsync<GameServerApiException>(() => start);
            Assert.Equal((System.Net.HttpStatusCode.Conflict, Rpg.Contracts.Api.V1.ApiErrors.RunNotActive), (refused.StatusCode, refused.ErrorCode));
            Assert.Equal(1L, await ScalarAsync(factory, "SELECT count(*) FROM runs"));
        }
        else
        {
            var next = await start;
            Assert.Equal(["Active"], await TextsAsync(factory, "SELECT status FROM runs WHERE run_id = $1", Guid.Parse(next.RunId)));
        }

        Assert.Equal([endedAs], await TextsAsync(factory, "SELECT status FROM runs WHERE run_id = $1", Guid.Parse(previous.RunId)));
        Assert.DoesNotContain(await FactsAsync(factory, FactTypes.RunEnded), f => f.GetProperty("runId").GetString() == previous.RunId);
        Assert.Empty(await FactsAsync(factory, FactTypes.RunVerified));
    }

    [Theory]
    [InlineData(FactTopics.RunActions, "[1, 2]")]
    [InlineData(FactTopics.RunFacts, """{"eventId":"not-a-guid"}""")]
    public async Task AnUnreadableFactRow_IsParked_NotRetried(string topic, string payload)
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        await factory.Services.GetRequiredService<Migrations.MigrationRunner>().EnsureMigratedAsync(Ct);
        await using (var connection = await factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await OutboxWriter.InsertAsync(connection, transaction, new OutboxMessage(Guid.NewGuid(), OutboxDestination.Kafka, topic,
                Guid.NewGuid().ToString("D"), FactTypes.RunActionAccepted, payload), Ct);
            await transaction.CommitAsync(Ct);
        }

        await factory.Services.GetRequiredService<OutboxRelay>().RunOnceAsync(Ct);

        Assert.Equal(1L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL AND dead_letter_reason LIKE 'the payload is not a fact envelope%'"));
    }

    /// <summary>F14: a fact topic deleted after startup parks its rows at once; the step jobs keep flowing (F11).</summary>
    [Fact]
    public async Task AMissingFactTopic_ParksItsRows_AndTheStepJobsStillGoOut()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);
        await probe.DeleteTopicsAsync(FactTopics.RunFacts);
        var connection = factory.Services.GetRequiredService<Rpg.GameServerApi.Infrastructure.KafkaConnection>();
        await KafkaProbe.WaitUntilAsync(() => Task.FromResult(connection.MissingFor(FactTopics.RunFacts, KafkaOutboxSink.MissingTopicGrace)),
            "the topic to be gone longer than the grace", TimeSpan.FromSeconds(45));
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await DrainAsync(factory);

        Assert.Equal(1L, await ScalarAsync(factory,
            "SELECT count(*) FROM outbox WHERE topic = 'run.facts' AND dead_lettered_at IS NOT NULL AND dead_letter_reason LIKE '%is missing%'"));
        Assert.Contains(probe.Read(), m => m.Job?.RunId.ToString("D") == run.RunId);   // the genesis job was not held up
    }

    // ---- topics (G3) and schemas (G11) ----------------------------------------------------------------------------

    [Fact]
    public async Task TheFactTopics_AreCreatedAtStartup_KeptForever_AndTheDeadLetterTopicFor30Days()
    {
        await using var factory = await ApiFactory.RunsAsync(stack, settings: Paused);
        await factory.KafkaReadyAsync();
        using var probe = KafkaProbe.For(factory);

        foreach (var (topic, partitions, retention) in new[]
                 {
                     (FactTopics.RunActions, 2, "-1"), (FactTopics.RunFacts, 2, "-1"), (FactTopics.RunVerified, 2, "-1"),
                     (FactTopics.AnalyticsDeadLetter, 1, ((long)TimeSpan.FromDays(30).TotalMilliseconds).ToString()),
                 })
        {
            Assert.Equal(partitions, probe.Partitions(topic));
            var config = await probe.Admin.DescribeConfigsAsync([new Confluent.Kafka.Admin.ConfigResource
            {
                Type = Confluent.Kafka.Admin.ResourceType.Topic, Name = probe.Topic(topic),
            }]);
            Assert.Equal(retention, config[0].Entries["retention.ms"].Value);
        }
    }

    /// <summary>Spec tiered-storage F6: the tests' broker has no tiered storage and refuses such a topic. Verification does not wait for it.</summary>
    [Fact]
    public async Task ABrokerWithoutTieredStorage_RefusesTheFactTopics_AndTheStepJobsStillGoOut()
    {
        await using var factory = await ApiFactory.RunsAsync(stack,
            settings: new Dictionary<string, string?>(Paused) { ["Kafka:FactLocalRetention"] = "30.00:00:00" });
        var connection = factory.Services.GetRequiredService<Rpg.GameServerApi.Infrastructure.KafkaConnection>();
        await KafkaProbe.WaitUntilAsync(() => Task.FromResult(connection.IsHealthy && connection.Missing.Contains(FactTopics.RunFacts)),
            "the job topics, without the fact topics", TimeSpan.FromSeconds(45));
        using var probe = KafkaProbe.For(factory);
        var client = await ClientAsync(factory, "alice");
        var run = await client.StartFencedRunAsync(Start, Ct);

        await DrainAsync(factory);

        Assert.False(connection.FactTopicsReady);
        Assert.Contains(probe.Read(), m => m.Job?.RunId.ToString("D") == run.RunId);
    }

    /// <summary>
    /// G11's Docker half: every committed version of each fact type is registered in a schema registry in order under
    /// BACKWARD compatibility, then the schema the record defines now must be compatible with the latest. The last case proves
    /// the registry really checks: a new required field is refused. Spec apache-kafka AK6: the registry is a Confluent Schema
    /// Registry of this test's own, started beside the shared broker on the fixture's network (it keeps its schemas in a topic
    /// there); none runs in compose, since producers and consumers never call it.
    /// </summary>
    [Fact]
    public async Task TheCommittedSchemas_AreBackwardCompatible_InTheSchemaRegistry()
    {
        await using var registry = new ContainerBuilder(SchemaRegistryImage)
            .WithNetwork(stack.Network)
            .WithPortBinding(SchemaRegistryPort, true)
            .WithEnvironment("SCHEMA_REGISTRY_HOST_NAME", "schema-registry")
            .WithEnvironment("SCHEMA_REGISTRY_LISTENERS", $"http://0.0.0.0:{SchemaRegistryPort}")
            .WithEnvironment("SCHEMA_REGISTRY_KAFKASTORE_BOOTSTRAP_SERVERS", $"PLAINTEXT://{StackFixture.KafkaNetworkAddress}")
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r.ForPort(SchemaRegistryPort).ForPath("/subjects")))
            .Build();
        await registry.StartAsync(Ct);
        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://{registry.Hostname}:{registry.GetMappedPublicPort(SchemaRegistryPort)}"),
        };
        var run = Guid.NewGuid().ToString("N");
        foreach (var (type, envelope) in Envelopes)
        {
            var subject = $"{run}-{type}-value";
            (await http.PutAsJsonAsync($"/config/{subject}", new { compatibility = "BACKWARD" }, Ct)).EnsureSuccessStatusCode();
            var versions = Directory.GetFiles(SchemaDirectory(), $"{type}.v*.json")
                .OrderBy(f => int.Parse(Path.GetFileNameWithoutExtension(f)[(type.Length + 2)..])).ToList();
            Assert.NotEmpty(versions);
            foreach (var file in versions)
            {
                var registered = await http.PostAsJsonAsync($"/subjects/{subject}/versions",
                    new { schemaType = "JSON", schema = await File.ReadAllTextAsync(file, Ct) }, Ct);
                Assert.True(registered.IsSuccessStatusCode, $"{file}: {await registered.Content.ReadAsStringAsync(Ct)}");
            }

            Assert.True(await CompatibleAsync(http, subject, Generate(envelope)), $"{type}: the record broke its latest schema");
        }

        var started = $"{run}-{FactTypes.RunStarted}-value";
        var breaking = JsonNode.Parse(Generate(typeof(FactEnvelope<RunStarted>)))!;
        breaking["properties"]!["payload"]!["properties"]!["region"] = new JsonObject { ["type"] = "string" };
        breaking["properties"]!["payload"]!["required"]!.AsArray().Add("region");
        Assert.False(await CompatibleAsync(http, started, breaking.ToJsonString()));
    }

    private const string SchemaRegistryImage = "confluentinc/cp-schema-registry:8.4.1";   // spec apache-kafka AK6, pinned
    private const int SchemaRegistryPort = 8081;

    private static readonly (string Type, Type Envelope)[] Envelopes =
    [
        (FactTypes.RunActionAccepted, typeof(FactEnvelope<RunActionAccepted>)),
        (FactTypes.RunStarted, typeof(FactEnvelope<RunStarted>)),
        (FactTypes.PrefixAdvanced, typeof(FactEnvelope<PrefixAdvanced>)),
        (FactTypes.FloorVerified, typeof(FactEnvelope<FloorVerified>)),
        (FactTypes.RunRolledBack, typeof(FactEnvelope<RunRolledBack>)),
        (FactTypes.RunEnded, typeof(FactEnvelope<RunEnded>)),
        (FactTypes.ActionVerified, typeof(FactEnvelope<ActionVerified>)),
        (FactTypes.RunVerified, typeof(FactEnvelope<RunVerified>)),
        (FactTypes.RunRejected, typeof(FactEnvelope<RunRejected>)),
        // Spec economy-split 3.4: Economy's facts, committed beside the run facts' schemas and checked the same way.
        // Spec challenges 3.6: Challenges' fact, committed beside them too.
        (ChallengeFactTypes.ChallengeCompleted, typeof(FactEnvelope<ChallengeCompleted>)),
        (EconomyFactTypes.GemsCredited, typeof(FactEnvelope<GemsCredited>)),
        (EconomyFactTypes.PackBought, typeof(FactEnvelope<PackBought>)),
        (EconomyFactTypes.PackOpened, typeof(FactEnvelope<PackOpened>)),
        (EconomyFactTypes.PackRefunded, typeof(FactEnvelope<PackRefunded>)),
        (EconomyFactTypes.CardDusted, typeof(FactEnvelope<CardDusted>)),
        (EconomyFactTypes.CardCrafted, typeof(FactEnvelope<CardCrafted>)),
        (EconomyFactTypes.PlayerSessionStarted, typeof(FactEnvelope<PlayerSessionStarted>)),
        (EconomyFactTypes.GiftSent, typeof(FactEnvelope<GiftSent>)),   // spec player-inbox 3.5
    ];

    private static string Generate(Type envelope) => RpgJson.Options.GetJsonSchemaAsNode(envelope).ToJsonString();

    private static async Task<bool> CompatibleAsync(HttpClient http, string subject, string schema)
    {
        var response = await http.PostAsync($"/compatibility/subjects/{subject}/versions/latest",
            new StringContent(JsonSerializer.Serialize(new { schemaType = "JSON", schema }), Encoding.UTF8, "application/json"), Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("is_compatible").GetBoolean();
    }

    private static string SchemaDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found"), "src", "Rpg.Contracts",
            "Facts", "schemas");
    }
}
