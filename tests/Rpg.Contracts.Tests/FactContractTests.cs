using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Verification;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec game-analytics 6.1: golden JSON for every fact type, the topic and header names, the deterministic ids, and the
/// committed JSON Schemas (G11). Goldens and schemas are written from the records with <c>RPG_WRITE_GOLDENS=1</c> when missing
/// (review the files, then commit them); after that a change to a record fails here until it is deliberate.
/// </summary>
public class FactContractTests
{
    private const string RunIdText = "019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b";
    private const string Ruleset = "4.7.2.stable.mono+0123456789abcdef";
    private static readonly Guid RunId = Guid.Parse(RunIdText);
    private static readonly Guid Player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");
    private static readonly DateTimeOffset Played = new(2026, 12, 5, 12, 3, 4, TimeSpan.Zero);
    private static readonly DateTimeOffset Received = new(2026, 12, 5, 12, 3, 5, 250, TimeSpan.Zero);
    private static readonly DateTimeOffset Verified = new(2026, 12, 5, 12, 3, 9, TimeSpan.Zero);
    private static readonly RunAction Buy = new("buy", 2, Cell: 13, Placement: 0, ItemId: "item.lucky_coin", Price: 5,
        CoinsAfter: 4);

    private static FactEnvelope<T> Envelope<T>(string type, Guid id, T payload) =>
        new(id, type, 1, Received, Player, RunId, payload);

    private static BattleSubmission Battle()
    {
        var request = JsonSerializer.Deserialize<ReplayRequest>(File.ReadAllText(Path.Combine(RepoRoot(), "client-godot", "tests",
            "fixtures", "golden", "run-v2-seed-7.json")), RpgJson.Options)!;
        return new BattleSubmission($"{RunIdText}/f0/c12", request.Snapshot with { BattleId = $"{RunIdText}/f0/c12" },
            request.ActionLog);
    }

    private static JsonElement Digest => JsonDocument.Parse(
        """{"floor":3,"rooms":[{"cell":12,"encounter":"encounter.lich"},{"cell":13,"event":"event.altar"}]}""").RootElement;

    /// <summary>One envelope per fact type at v1 (the battle action twice: as accepted and as verified).</summary>
    public static TheoryData<string, object> Goldens() => new()
    {
        {
            "fact-run-action-accepted.v1.json",
            Envelope(FactTypes.RunActionAccepted, FactIds.Action(RunId, 0, 12), new RunActionAccepted(0, 12, 2, Buy, Played, Received))
        },
        {
            "fact-run-action-accepted-battle.v1.json",
            Envelope(FactTypes.RunActionAccepted, FactIds.Action(RunId, 1, 9),
                new RunActionAccepted(1, 9, 0, new RunAction(RunActionTypes.Battle, 0, Cell: 12, Battle: Battle()), Played, Received))
        },
        {
            "fact-run-started.v1.json",
            Envelope(FactTypes.RunStarted, FactIds.Started(RunId),
                new RunStarted(Ruleset, "run.the_descent", ["warrior", "cleric", "rogue", "mage"], Played))
        },
        { "fact-prefix-advanced.v1.json", Envelope(FactTypes.PrefixAdvanced, FactIds.Prefix(RunId, 0, 40), new PrefixAdvanced(0, 40)) },
        {
            "fact-floor-verified.v1.json",
            Envelope(FactTypes.FloorVerified, FactIds.Floor(RunId, 3), new FloorVerified(0, 3, 57, Verified, Digest))
        },
        {
            "fact-run-rolled-back.v1.json",
            Envelope(FactTypes.RunRolledBack, FactIds.Rollback(RunId, 1),
                new RunRolledBack(1, 40, 6, nameof(StepMismatchReason.StateHashMismatch), 12, 2, false, Verified))
        },
        {
            "fact-run-ended.v1.json",
            Envelope(FactTypes.RunEnded, FactIds.Ended(RunId, nameof(RunStatus.Lost)),
                new RunEnded(RunStatus.Lost, 1, 88, 60, 5, Received))
        },
        {
            "fact-action-verified.v1.json",
            Envelope(FactTypes.ActionVerified, FactIds.Verified(RunId, 9),
                new ActionVerified(1, 9, 0, new RunAction(RunActionTypes.Battle, 0, Cell: 12, Battle: Battle()), Played, Received,
                    Verified))
        },
        {
            // Spec economy-split E3: a battle's ActionVerified carries the stored verdict's facts and outcome (additive, v1).
            "fact-action-verified-battle-facts.v1.json",
            Envelope(FactTypes.ActionVerified, FactIds.Verified(RunId, 9),
                new ActionVerified(1, 9, 0, new RunAction(RunActionTypes.Battle, 0, Cell: 12, Battle: Battle()), Played, Received,
                    Verified, new BattleFacts("encounter.lich", ["boss.lich"], ["warrior", "cleric"],
                        [new CompletionFact("event.flawless")]), BattleOutcome.Victory))
        },
        {
            "fact-run-rejected.v1.json",
            Envelope(FactTypes.RunRejected, FactIds.RunRejected(RunId),
                new RunRejected(RunRejectedReasons.Replay, 40, Played, Verified))
        },
        {
            "fact-run-verified.v1.json",
            Envelope(FactTypes.RunVerified, FactIds.RunVerified(RunId),
                new RunVerified(RunStatus.Won, Ruleset, ["warrior", "cleric", "rogue", "mage"], 412, 9, 1873, Played, Verified))
        },
    };

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Envelope_MatchesGoldenVector_ByteForByte(string file, object record) =>
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));

    [Theory]
    [MemberData(nameof(Goldens))]
    public void Envelope_RoundTrips(string file, object record)
    {
        var parsed = JsonSerializer.Deserialize(ReadGolden(file, record), record.GetType(), RpgJson.Options)!;
        Assert.Equal(ReadGolden(file, record), JsonSerializer.Serialize(parsed, record.GetType(), RpgJson.Options));
    }

    [Fact]
    public void EveryFactType_HasAGolden()
    {
        var covered = Goldens()
            .Select(row => JsonSerializer.SerializeToElement(row.Data.Item2, row.Data.Item2.GetType(), RpgJson.Options))
            .Select(json => json.GetProperty("type").GetString()!).Distinct().Order();
        Assert.Equal(FactTypes.All.Order(), covered);
    }

    [Fact]
    public void TheTopicsAndHeaders_ArePinned()
    {
        Assert.Equal(("run.actions", "run.facts", "run.verified", "analytics.dlq"),
            (FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified, FactTopics.AnalyticsDeadLetter));
        Assert.Equal(("message-id", "fact-type", "schema-version", "occurred-at", "x-reason", "traceparent"),
            (FactTopics.MessageIdHeader, FactTopics.TypeHeader, FactTopics.SchemaVersionHeader, FactTopics.OccurredAtHeader,
             FactTopics.ReasonHeader, FactTopics.TraceParentHeader));
        Assert.Equal(["RunActionAccepted", "RunStarted", "PrefixAdvanced", "FloorVerified", "RunRolledBack", "RunEnded",
            "ActionVerified", "RunVerified", "RunRejected"], FactTypes.All);
        Assert.Equal(("Replay", "Operator"), (RunRejectedReasons.Replay, RunRejectedReasons.Operator));
        Assert.Equal(("rpg-economy-runs", "economy-runs.dlq"), (EconomyRunFacts.Group, EconomyRunFacts.DeadLetter));
    }

    /// <summary>Spec economy-split 3.1: the new fields are left out when null, so an ActionVerified without them is byte-identical to before.</summary>
    [Fact]
    public void ActionVerified_WithoutFacts_LeavesTheNewFieldsOut()
    {
        var json = JsonSerializer.Serialize(new ActionVerified(0, 12, 2, Buy, Played, Received, Verified), RpgJson.Options);
        Assert.DoesNotContain("\"facts\"", json);
        Assert.DoesNotContain("\"outcome\"", json);
    }

    [Fact]
    public void EachType_GoesToItsTopic()
    {
        Assert.Equal(FactTopics.RunActions, FactTypes.TopicOf(FactTypes.RunActionAccepted));
        Assert.Equal(FactTopics.RunVerified, FactTypes.TopicOf(FactTypes.ActionVerified));
        Assert.Equal(FactTopics.RunVerified, FactTypes.TopicOf(FactTypes.RunVerified));
        Assert.Equal(FactTopics.RunVerified, FactTypes.TopicOf(FactTypes.RunRejected));
        Assert.All([FactTypes.RunStarted, FactTypes.PrefixAdvanced, FactTypes.FloorVerified, FactTypes.RunRolledBack,
            FactTypes.RunEnded], t => Assert.Equal(FactTopics.RunFacts, FactTypes.TopicOf(t)));
    }

    // ---- ids (G5, 3.2) ---------------------------------------------------------------------------------------------

    /// <summary>Expected values from Python's <c>uuid.uuid5</c>, an implementation independent of ours.</summary>
    [Fact]
    public void FactIds_MatchUuid5Vectors()
    {
        Assert.Equal(Guid.Parse("3b0f6c3e-4b1d-4a63-9e1c-6a2f0c4b8d10"), FactIds.Namespace);
        Assert.Equal(Guid.Parse("fb49204e-7e3a-5b04-842c-d81bad617c31"), FactIds.Action(RunId, 0, 12));
        Assert.Equal(Guid.Parse("469bdf8c-7b94-504e-98f9-a11af8d6e79a"), FactIds.ActionsRow(RunId, 1, 5));
        Assert.Equal(Guid.Parse("d0e6c920-4aab-58d6-8223-bb2bb5c196bb"), FactIds.Started(RunId));
        Assert.Equal(Guid.Parse("88b381f1-db68-5867-beb7-478dd3cc3d38"), FactIds.Prefix(RunId, 0, 40));
        Assert.Equal(Guid.Parse("54460d54-3ba2-5a0d-883c-2483e5e3a004"), FactIds.Floor(RunId, 3));
        Assert.Equal(Guid.Parse("60276356-a21a-5b4e-ac39-16abd333d090"), FactIds.Rollback(RunId, 1));
        Assert.Equal(Guid.Parse("7b664629-3fc1-5d24-857d-ecd682b6c716"), FactIds.Ended(RunId, "Lost"));
        Assert.Equal(Guid.Parse("39b9c387-1c4e-581b-89b3-be44a2035920"), FactIds.Ended(RunId, "Rejected"));
        Assert.Equal(Guid.Parse("1821bba2-8028-5d96-9115-a281a74e06e4"), FactIds.Verified(RunId, 41));
        Assert.Equal(Guid.Parse("81640dee-aed5-52b1-891a-d4525f459126"), FactIds.VerifiedRow(RunId, 41, 60));
        Assert.Equal(Guid.Parse("1c0c829a-29ed-5a8e-890b-393e3f434b9d"), FactIds.RunVerified(RunId));
        Assert.Equal(Guid.Parse("0f977a03-fe48-503c-a583-076f16f22448"), FactIds.RunRejected(RunId));
        Assert.Equal(Guid.Parse("48bd5dd8-585d-5848-b1a7-3335185e9bc9"), FactIds.Of("café"));   // UTF-8, not UTF-16
    }

    [Fact]
    public void FactIds_AreStable_AndDistinctPerName()
    {
        Assert.Equal(FactIds.Action(RunId, 0, 12), FactIds.Action(RunId, 0, 12));
        Assert.NotEqual(FactIds.Action(RunId, 0, 12), FactIds.Action(RunId, 1, 12));   // a replayed seq in a new epoch
        Assert.NotEqual(FactIds.Ended(RunId, "Lost"), FactIds.Ended(RunId, "Rejected"));   // G19
    }

    // ---- schemas (G11) ---------------------------------------------------------------------------------------------

    public static TheoryData<string, Type> SchemaTypes() => new()
    {
        { FactTypes.RunActionAccepted, typeof(FactEnvelope<RunActionAccepted>) },
        { FactTypes.RunStarted, typeof(FactEnvelope<RunStarted>) },
        { FactTypes.PrefixAdvanced, typeof(FactEnvelope<PrefixAdvanced>) },
        { FactTypes.FloorVerified, typeof(FactEnvelope<FloorVerified>) },
        { FactTypes.RunRolledBack, typeof(FactEnvelope<RunRolledBack>) },
        { FactTypes.RunEnded, typeof(FactEnvelope<RunEnded>) },
        { FactTypes.ActionVerified, typeof(FactEnvelope<ActionVerified>) },
        { FactTypes.RunVerified, typeof(FactEnvelope<RunVerified>) },
        { FactTypes.RunRejected, typeof(FactEnvelope<RunRejected>) },
    };

    /// <summary>The schema of a fact type as the record defines it now (the CI check's "current" version).</summary>
    public static string GenerateSchema(Type envelope) =>
        RpgJson.Options.GetJsonSchemaAsNode(envelope).ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n";

    [Theory]
    [MemberData(nameof(SchemaTypes))]
    public void TheGeneratedSchema_IsTheCommittedOne(string type, Type envelope)
    {
        var path = Path.Combine(SchemaDirectory(), $"{type}.v1.json");
        var generated = GenerateSchema(envelope);
        if (!File.Exists(path) && Environment.GetEnvironmentVariable("RPG_WRITE_GOLDENS") == "1")
        {
            File.WriteAllText(path, generated);
        }

        Assert.True(File.Exists(path), $"{path} is missing: generate it with RPG_WRITE_GOLDENS=1, review it, commit it");
        // A difference means the record changed: additive optional fields may update v1; anything else is a v2 file (G11).
        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), generated);
    }

    [Fact]
    public void EveryCommittedSchema_IsAKnownTypeAndVersion()
    {
        var known = FactTypes.All.Concat(EconomyFactTypes.All).Concat(ChallengeFactTypes.All).ToHashSet();   // one schema folder (economy-split 3.4, challenges 3.6)
        foreach (var file in Directory.GetFiles(SchemaDirectory(), "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);   // <type>.v<n>
            var dot = name.LastIndexOf(".v", StringComparison.Ordinal);
            Assert.True(dot > 0 && known.Contains(name[..dot]) && int.TryParse(name[(dot + 2)..], out _), $"unexpected {file}");
            Assert.NotNull(JsonNode.Parse(File.ReadAllText(file)));
        }
    }

    /// <summary>G11: every committed golden of every version still deserializes into the current record (consumers read them all).</summary>
    [Fact]
    public void EveryCommittedGolden_StillDeserializes()
    {
        var byType = SchemaTypes().ToDictionary(row => (string)row.Data.Item1, row => (Type)row.Data.Item2);
        var goldens = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "golden"), "fact-*.json");
        Assert.NotEmpty(goldens);
        foreach (var file in goldens)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var type = document.RootElement.GetProperty("type").GetString()!;
            var parsed = JsonSerializer.Deserialize(document.RootElement, byType[type], RpgJson.Options);
            Assert.NotNull(parsed);
        }
    }

    public static string SchemaDirectory() => Path.Combine(RepoRoot(), "src", "Rpg.Contracts", "Facts", "schemas");

    internal static string ReadGolden(string name, object record)
    {
        var built = Path.Combine(AppContext.BaseDirectory, "golden", name);
        if (!File.Exists(built) && Environment.GetEnvironmentVariable("RPG_WRITE_GOLDENS") == "1")
        {
            var source = Path.Combine(RepoRoot(), "tests", "Rpg.Contracts.Tests", "golden", name);
            if (!File.Exists(source))
            {
                File.WriteAllText(source, JsonSerializer.Serialize(record, record.GetType(), RpgJson.Options));
            }

            return File.ReadAllText(source);
        }

        return File.ReadAllText(built);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found above the test output.");
    }
}
