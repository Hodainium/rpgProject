using System.Reflection;
using System.Text.Json;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec run-verify 6, contract tests: the exact JSON of every new record, that the members added to existing records are
/// optional (old JSON still reads, defaults stay off the wire), and the names the Godot side must emit (pinned).
/// </summary>
public class RunVerifyContractTests
{
    private const string RunId = "019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a3b";
    private const string Ruleset = "4.7.2.stable.mono+0123456789abcdef";
    private static readonly DateTimeOffset At = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

    private static string Json(object value) => JsonSerializer.Serialize(value, value.GetType(), RpgJson.Options);

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, RpgJson.Options)!;

    // ---- members added to existing records are optional -------------------------------------------------------------

    [Fact]
    public void TheNewMembers_StayOffTheWire_WhenDefault_SoOldJsonIsUnchanged()
    {
        Assert.Equal("""{"lastSeq":3}""", Json(new RunActionAck(3)));
        Assert.Equal("""{"actions":[]}""", Json(new RunActionBatch([])));
        Assert.Equal("""{"afterSeq":4}""", Json(new FloorSeedRequest(4)));
        Assert.DoesNotContain("epoch", Json(new RunSummaryResponse(RunId, RunStatus.Active, 0, 0, Ruleset, At, null)));
        Assert.DoesNotContain("verifiedSeq", Json(new RunSummaryResponse(RunId, RunStatus.Active, 0, 0, Ruleset, At, null)));
        Assert.DoesNotContain("final", Json(new RunSummaryResponse(RunId, RunStatus.Active, 0, 0, Ruleset, At, null)));
        // Spec run-completion 3.1: an older server's summary (no "final") reads as None.
        Assert.Equal(RunFinal.None, Read<RunSummaryResponse>(Json(new RunSummaryResponse(RunId, RunStatus.Lost, 4, 9, Ruleset, At, At))).Final);
    }

    [Fact]
    public void TheNewMembers_AreWritten_WhenSet_AndOldJsonReadsAsZero()
    {
        Assert.Equal("""{"lastSeq":9,"epoch":2,"verifiedSeq":7}""", Json(new RunActionAck(9, 2, 7)));
        Assert.Equal("""{"afterSeq":4,"epoch":1}""", Json(new FloorSeedRequest(4, 1)));
        Assert.Equal((0, 0), (Read<RunActionAck>("""{"lastSeq":3}""").Epoch, Read<RunActionAck>("""{"lastSeq":3}""").VerifiedSeq));
        Assert.Equal(0, Read<RunActionBatch>("""{"actions":[]}""").Epoch);
        Assert.Equal(0, Read<FloorSeedRequest>("{}").Epoch);
        Assert.Equal(3, Read<RunActionBatch>("""{"actions":[],"epoch":3}""").Epoch);
    }

    [Fact]
    public void ALedgerRow_ShowsItsStatus_OnlyWhenNotReleased()
    {
        var released = new Rpg.Contracts.Economy.LedgerEntryDto("gems", 10, "completion_mark", "b1", At);
        var pending = released with { Status = "pending" };

        Assert.DoesNotContain("status", Json(released));
        Assert.Contains("\"status\":\"pending\"", Json(pending));
    }

    // ---- the new records, byte for byte -----------------------------------------------------------------------------

    [Fact]
    public void VerifyStepJob_Json_IsPinned()
    {
        var job = new VerifyStepJob(Guid.Parse(RunId), 2, 7, Ruleset, At);

        var json = Json(job);

        Assert.Equal($$"""{"runId":"{{RunId}}","epoch":2,"stepNo":7,"rulesetVersion":"{{Ruleset}}","createdAt":"2026-11-08T12:00:00+00:00"}""", json);
        Assert.Equal(job, Read<VerifyStepJob>(json));
        // Spec economy-split 2.1: a redriven job carries its requeue generation (left out at 0, so the line above is unchanged).
        var redriven = job with { RequeueGen = 3 };
        Assert.EndsWith(""","requeueGen":3}""", Json(redriven));
        Assert.Equal(redriven, Read<VerifyStepJob>(Json(redriven)));
    }

    /// <summary>Spec economy-split E5: what a worker publishes on verify.verdicts (a dead letter carries no verdict).</summary>
    [Fact]
    public void VerifyStepResult_Json_IsPinned()
    {
        var dead = new VerifyStepResult(Guid.Parse(RunId), 2, 7, 5, StepResultKind.DeadLettered, null, "attempts", "worker-1", At);

        var json = Json(dead);

        Assert.Equal($$"""{"runId":"{{RunId}}","epoch":2,"stepNo":7,"attempt":5,"kind":"DeadLettered","verdict":null,"deadLetterReason":"attempts","workerId":"worker-1","at":"2026-11-08T12:00:00+00:00"}""", json);
        Assert.Equal(dead, Read<VerifyStepResult>(json));
        var verdict = new StepVerdict(ReplayVerdict.Verified, null, null, null, "", "h", null, [], null, Ruleset, "4.7.2", At);
        var verified = Read<VerifyStepResult>(Json(dead with { Kind = StepResultKind.Verdict, Verdict = verdict, DeadLetterReason = null }));
        Assert.Equal((StepResultKind.Verdict, "h"), (verified.Kind, verified.Verdict!.EndHash));
        Assert.Equal(2, Read<VerifyStepResult>(Json(dead with { RequeueGen = 2 })).RequeueGen);
    }

    /// <summary>
    /// Review (user 2026-12-06): a verdict Kafka refuses (larger than the producer's <c>message.max.bytes</c>, 1,000,000 by
    /// default; the broker's batch limit is 1 MiB) is dead-lettered as <c>verdict_too_large</c>, so a legitimate one must stay
    /// far below it. The fixture is the largest measured on 2026-12-06 over 14,838 stored verdicts (the dev and load-test
    /// databases): the segment step with the largest verified snapshot (29.7 KB), as its verdict with that snapshot as
    /// <c>endSnapshot</c>, which the worker's result carries. Re-measure when content grows (spec economy-split, build record).
    /// </summary>
    [Fact]
    public void TheLargestMeasuredResult_IsFarUnderTheMessageLimit()
    {
        const int producerMessageMaxBytes = 1_000_000;
        var verdict = Read<StepVerdict>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "step_verdict_largest_measured.json")));
        var result = new VerifyStepResult(Guid.Parse(RunId), 0, 218, 1, StepResultKind.Verdict, verdict, null, "worker-1", At);

        var bytes = Rpg.Verification.VerifyKafka.ResultBody(result).Length;

        Assert.NotNull(verdict.EndSnapshot);
        Assert.InRange(bytes, 30_000, producerMessageMaxBytes / 8);   // the real size, and at least 8x headroom
    }

    /// <summary>
    /// Spec economy-split 3.2: a result's message-id is the UUIDv5 of <c>runId:epoch:stepNo:kind:gen</c>: two copies of one
    /// result share it (whatever their attempt or time), a redriven job's result gets a new one.
    /// </summary>
    [Fact]
    public void ResultId_NamesTheStepKindAndGeneration()
    {
        var dead = new VerifyStepResult(Guid.Parse(RunId), 2, 7, 5, StepResultKind.DeadLettered, null, "attempts", "worker-1", At);

        Assert.Equal(Rpg.Hosting.Facts.DeterministicIds.Of($"{RunId}:2:7:DeadLettered:0"), Rpg.Verification.VerifyKafka.ResultId(dead));
        Assert.Equal(Rpg.Verification.VerifyKafka.ResultId(dead),
            Rpg.Verification.VerifyKafka.ResultId(dead with { Attempt = 1, WorkerId = "worker-2", At = At.AddMinutes(1) }));
        Assert.NotEqual(Rpg.Verification.VerifyKafka.ResultId(dead), Rpg.Verification.VerifyKafka.ResultId(dead with { RequeueGen = 1 }));
        // The shared host's delay histogram reads occurred-at: the result's time in unix ms.
        Assert.Equal(At.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            Rpg.Verification.VerifyKafka.Header(Rpg.Verification.VerifyKafka.ResultHeaders(dead, null), Rpg.Contracts.Facts.FactTopics.OccurredAtHeader));
    }

    /// <summary>Spec economy-split 2.1: the 409 body of the input endpoint.</summary>
    [Fact]
    public void StepInputConflict_Json_IsPinned()
    {
        Assert.Equal("""{"status":"Voided","reason":"superseded"}""",
            Json(new Rpg.Contracts.Internal.StepInputConflict("Voided", Rpg.Contracts.Internal.StepInputReasons.Superseded)));
        Assert.Equal(["duplicate", "superseded", "run_gone", "genesis_missing"],
            new[] { Rpg.Contracts.Internal.StepInputReasons.Duplicate, Rpg.Contracts.Internal.StepInputReasons.Superseded,
                Rpg.Contracts.Internal.StepInputReasons.RunGone, Rpg.Contracts.Internal.StepInputReasons.GenesisMissing });
    }

    /// <summary>Spec economy-split 3.3: the calls between Runs and Economy are wire shapes; their JSON is pinned.</summary>
    [Fact]
    public void TheEconomyCalls_Json_IsPinned()
    {
        var id = Guid.Parse(RunId);
        var player = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var run = $"\"runId\":\"{RunId}\"";
        Assert.Equal("{" + run + ""","session":3,"characterIds":["warrior"],"displayName":"Ann"}""",
            Json(new Rpg.Contracts.Internal.RunStartCheckRequest(id, 3, ["warrior"], "Ann")));
        Assert.Equal("{" + run + ""","unlockedCharacterIds":["warrior"],"cardPool":["axe"],"lockedAt":"2026-11-08T12:00:00+00:00"}""",
            Json(new Rpg.Contracts.Internal.RunStartCheckResponse(id, ["warrior"], ["axe"], At)));
        Assert.Equal("{" + run + ""","unlockedCharacterIds":null,"cardPool":null,"lockedAt":"2026-11-08T12:00:00+00:00"}""",
            Json(new Rpg.Contracts.Internal.RunStartCheckResponse(id, null, null, At)));   // no catalog yet: no pool
        Assert.Equal("""{"session":3}""", Json(new Rpg.Contracts.Internal.SessionFenceRequest(3)));
        Assert.Equal("{" + run + ""","playerId":"11111111-2222-3333-4444-555555555555","status":"Active","startedAt":"2026-11-08T12:00:00+00:00","endedAt":null}""",
            Json(new Rpg.Contracts.Internal.RunStatusResponse(id, player, RunStatus.Active, At, null)));
    }

    [Fact]
    public void AGenesisStepRequest_HasNoSnapshotNoHashAndNoActions()
    {
        var request = new StepRequest(1, RunId, "descent", ["warrior"], new Dictionary<int, string> { [0] = "11" }, 0, 1,
            StepKind.Genesis, null, null, [], null);

        var json = Json(request);

        Assert.Equal($$"""{"schemaVersion":1,"runId":"{{RunId}}","runStructureId":"descent","characterIds":["warrior"],"floorSeeds":{"0":"11"},"fromSeq":0,"toSeq":1,"kind":"Genesis","startSnapshot":null,"startStateHash":null,"actions":[],"endRunHash":null}""", json);
        var parsed = Read<StepRequest>(json);
        Assert.Equal((StepKind.Genesis, null, null), (parsed.Kind, parsed.StartSnapshot, parsed.StartStateHash));
        Assert.Equal("11", parsed.FloorSeeds[0]);
    }

    [Fact]
    public void ARejectedStepVerdict_Json_IsPinned_AndRoundTrips()
    {
        var verdict = new StepVerdict(ReplayVerdict.Rejected, ReplayErrors.ReplayMismatchCode, ReplayErrors.ReplayMismatchName,
            new StepMismatch(StepMismatchReason.StateHashMismatch, 12, "claimed a, replayed b"), "s", "", null, [], null, Ruleset,
            "4.7.2.stable.mono.official", At);

        var json = Json(verdict);

        Assert.Equal($$"""{"status":"Rejected","errorCode":2002,"error":"ReplayMismatch","mismatch":{"reason":"StateHashMismatch","seq":12,"detail":"claimed a, replayed b"},"startHash":"s","endHash":"","battles":[],"verifierRulesetVersion":"{{Ruleset}}","engineVersion":"4.7.2.stable.mono.official","verifiedAt":"2026-11-08T12:00:00+00:00"}""", json);
        Assert.Equal(json, Json(Read<StepVerdict>(json)));   // records holding lists compare by reference, so compare the JSON
    }

    [Fact]
    public void AGenesisVerdict_CarriesTheRebuiltSnapshot_AndAFloorDigestIsOpaque()
    {
        var snapshot = JsonDocument.Parse("""{"schemaVersion":1,"party":[]}""").RootElement.Clone();
        var digest = JsonDocument.Parse("""{"floor":3,"floorHash":"abc","anything":[1,2]}""").RootElement.Clone();
        var verdict = new StepVerdict(ReplayVerdict.Verified, null, null, null, "", "g", snapshot, [], digest, Ruleset, "e", At);

        var parsed = Read<StepVerdict>(Json(verdict));

        Assert.Equal("""{"schemaVersion":1,"party":[]}""", parsed.EndSnapshot!.Value.GetRawText());
        Assert.Equal(3, parsed.FloorDigest!.Value.GetProperty("floor").GetInt32());   // the server reads "floor" and nothing else
    }

    [Fact]
    public void FloorDigestResponse_AndTheStepListing_ArePinned()
    {
        Assert.Equal($$$"""{"runId":"{{{RunId}}}","floor":2,"verifiedAt":"2026-11-08T12:00:00+00:00","digest":{"floorHash":"abc"}}""",
            Json(new FloorDigestResponse(RunId, 2, At, JsonDocument.Parse("""{"floorHash":"abc"}""").RootElement.Clone())));
        Assert.Equal("""{"epoch":0,"stepNo":3,"fromSeq":5,"toSeq":9,"kind":"Battle","status":"Rejected","reason":"ActionRefused"}""",
            Json(new RunStepDto(0, 3, 5, 9, StepKind.Battle, StepStatus.Rejected, "ActionRefused")));
    }

    // ---- names the Godot side must emit, and the codes clients switch on --------------------------------------------

    [Fact]
    public void StepMismatchReasons_StepKinds_AndStatuses_ArePinned()
    {
        Assert.Equal(
            ["MalformedRequest", "SnapshotHashMismatch", "ForeignSeed", "WrongSetup", "ActionRefused", "ConditionsMismatch",
             "BattleMismatch", "StateHashMismatch", "NotWon", "GenesisMismatch", "LinkBroken"],
            Enum.GetNames<StepMismatchReason>());
        Assert.Equal(["Genesis", "Segment", "Battle", "End"], Enum.GetNames<StepKind>());
        Assert.Equal(["Pending", "Verified", "Rejected", "Voided"], Enum.GetNames<StepStatus>());
    }

    [Fact]
    public void TheNewApiErrors_AreThe1107And1108ClientsSwitchOn()
    {
        Assert.Equal((1107, 1108), (ApiErrors.PreviousFloorUnverified, ApiErrors.RunRolledBack));
        var codes = typeof(ApiErrors).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral).Select(field => (int)field.GetRawConstantValue()!).ToList();
        Assert.DoesNotContain(ReplayErrors.ReplayMismatchCode, codes);
    }

}
