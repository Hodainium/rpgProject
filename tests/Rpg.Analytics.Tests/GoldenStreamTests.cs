using System.Text;
using System.Text.Json;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec game-analytics 6.3, the golden stream: <c>tests/fixtures/analytics/stream-1.jsonl</c> holds the facts of the e2e
/// scenario <c>analytics</c> as Runs really wrote them (a Won run rolled back once, a Lost run, an abandoned run), captured
/// as JSON lines (first with Redpanda's own CLI; since spec apache-kafka AK8 with kcat through <c>tools/kafka_capture.py</c>, the
/// same line shape; <c>tools/e2e.sh analytics</c> writes facts.jsonl). Projected, its views equal
/// <c>stream-1.expected.json</c> (written with <c>RPG_WRITE_GOLDENS=1</c> when missing: review it, then commit); in shuffled
/// orders too (F8), and the derivation agrees with its verified stream (F21).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class GoldenStreamTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found"), "tests", "fixtures",
            "analytics", name);
    }

    /// <summary>The capture in its order (topic by topic, offsets ascending), as the consumer would read it.</summary>
    internal static List<FactMessage> Load()
    {
        var names = new[] { FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified };
        var messages = new List<FactMessage>();
        foreach (var line in File.ReadLines(Fixture("stream-1.jsonl")).Where(l => l.Trim().Length > 0))
        {
            using var record = JsonDocument.Parse(line);
            var root = record.RootElement;
            var topic = root.GetProperty("topic").GetString()!;
            var name = names.Single(n => topic == n || topic.EndsWith("." + n, StringComparison.Ordinal));
            var headers = root.TryGetProperty("headers", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(h => new KeyValuePair<string, byte[]>(h.GetProperty("key").GetString()!,
                    Encoding.UTF8.GetBytes(h.GetProperty("value").GetString() ?? ""))).ToList()
                : [];
            messages.Add(new FactMessage(topic, name, root.GetProperty("partition").GetInt32(), root.GetProperty("offset").GetInt64(),
                Encoding.UTF8.GetBytes(root.GetProperty("key").GetString()!), Encoding.UTF8.GetBytes(root.GetProperty("value").GetString()!),
                headers));
        }

        return messages;
    }

    /// <summary>
    /// The capture's clock: its latest fact. The live tiles are taken as of then (<see cref="ViewSnapshot.TakeAsync"/>), so the
    /// golden does not fall out of the 48-hour window as the days pass.
    /// </summary>
    internal static DateTimeOffset CapturedAt(IReadOnlyList<FactMessage> messages) => messages
        .Select(m => JsonDocument.Parse(m.Value).RootElement.GetProperty("occurredAt").GetDateTimeOffset()).Max();

    private async Task<AnalyticsFactory> ProjectedAsync(IReadOnlyList<FactMessage> messages)
    {
        var factory = await AnalyticsFactory.CreateAsync(stack,
            settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" }, kafkaTopics: false);
        await factory.MigrateAsync();
        await factory.Projector.ProjectBatchAsync(messages, Ct);
        Assert.True(await factory.RefreshAsync());
        return factory;
    }

    [Fact]
    public async Task TheGoldenStream_GivesTheExpectedViews()
    {
        var messages = Load();
        Assert.Contains(messages, m => m.Type == FactTypes.RunRolledBack);
        await using var factory = await ProjectedAsync(messages);
        var views = await ViewSnapshot.TakeAsync(factory.Data, liveNow: CapturedAt(messages));
        Assert.NotEmpty(views[ViewSnapshot.LiveView]);   // the capture's hour is in its own window

        var expectedPath = Fixture("stream-1.expected.json");
        if (!File.Exists(expectedPath) && Environment.GetEnvironmentVariable("RPG_WRITE_GOLDENS") == "1")
        {
            File.WriteAllText(expectedPath, JsonSerializer.Serialize(views, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }

        var expected = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(expectedPath))!;
        ViewSnapshot.Equal(expected, views);
        Assert.Equal(0, await ViewSnapshot.CountAsync(factory.Data, "SELECT count(*) FROM parked_events"));
    }

    /// <summary>F8 on the real stream: any order of delivery gives the same views.</summary>
    [Fact]
    public async Task TheGoldenStream_Shuffled_GivesTheSameViews()
    {
        var messages = Load();
        await using var inOrder = await ProjectedAsync(messages);
        var capturedAt = CapturedAt(messages);
        var views = await ViewSnapshot.TakeAsync(inOrder.Data, liveNow: capturedAt);
        foreach (var seed in new[] { 1, 2, 3 })
        {
            var shuffled = messages.OrderBy(_ => 0).ToArray();
            new Random(seed).Shuffle(shuffled);
            await using var other = await ProjectedAsync(shuffled);
            ViewSnapshot.Equal(views, await ViewSnapshot.TakeAsync(other.Data, liveNow: capturedAt));
        }
    }

    /// <summary>F21 on the real stream: what the derivation calls verified is exactly what run.verified carries.</summary>
    [Fact]
    public async Task TheGoldenStream_DerivedVerified_EqualsItsVerifiedStream()
    {
        var messages = Load();
        await using var factory = await ProjectedAsync(messages);
        var actions = messages.Where(m => m.Type == FactTypes.ActionVerified)
            .Select(m => JsonSerializer.Deserialize<FactEnvelope<ActionVerified>>(m.Value, RpgJson.Options)!)
            .Select(e => $"{e.RunId}|{e.Payload.Seq}").Distinct().Order(StringComparer.Ordinal).ToList();
        var runs = messages.Where(m => m.Type == FactTypes.RunVerified)
            .Select(m => JsonSerializer.Deserialize<FactEnvelope<RunVerified>>(m.Value, RpgJson.Options)!.RunId.ToString())
            .Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.NotEmpty(actions);
        Assert.Equal(actions, await ViewSnapshot.RowsAsync(factory.Data,
            "SELECT concat_ws('|', run_id, seq) FROM action_facts WHERE verified"));
        Assert.Equal(runs, await ViewSnapshot.RowsAsync(factory.Data, "SELECT run_id::text FROM run_facts WHERE verified"));
    }
}
