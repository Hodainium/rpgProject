using System.Text.Json;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Serialization;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Cross-language check (spec combat-replay-core, "C#"): the golden request and result files written by the Godot
/// replay runner deserialize into the Rpg.Contracts.Battle records and re-serialize byte for byte, so GDScript and C#
/// agree on every field name, field order, enum spelling and null.
/// </summary>
public class BattleGoldenTests
{
    private static readonly string GoldenDir = Path.Combine(RepoRoot(), "client-godot", "tests", "fixtures", "golden");

    public static TheoryData<string> Requests() =>
        Files(name => !name.EndsWith(".result.json") && !name.EndsWith(".trace.json"));

    public static TheoryData<string> Results() => Files(name => name.EndsWith(".result.json"));

    [Theory]
    [MemberData(nameof(Requests))]
    public void GoldenRequest_RoundTripsByteForByte(string file)
    {
        var text = File.ReadAllText(Path.Combine(GoldenDir, file));

        var request = JsonSerializer.Deserialize<ReplayRequest>(text, RpgJson.Options)!;

        Assert.Equal(text, JsonSerializer.Serialize(request, RpgJson.Options));
        Assert.Equal(2, request.ActionLog.SchemaVersion);
        Assert.True(long.TryParse(request.Snapshot.Seed, out _), "seed is an int64 decimal string");
    }

    [Theory]
    [MemberData(nameof(Results))]
    public void GoldenResult_RoundTripsByteForByte_AndRejectionsCarry2002(string file)
    {
        var text = File.ReadAllText(Path.Combine(GoldenDir, file));

        var result = JsonSerializer.Deserialize<ReplayResult>(text, RpgJson.Options)!;

        Assert.Equal(text, JsonSerializer.Serialize(result, RpgJson.Options));
        if (result.Verdict == ReplayVerdict.Rejected)
        {
            Assert.Equal(ReplayErrors.ReplayMismatchCode, result.ErrorCode);
            Assert.Equal(ReplayErrors.ReplayMismatchName, result.Error);
            Assert.NotNull(result.Mismatch);
        }
        else
        {
            Assert.Null(result.ErrorCode);
            Assert.Null(result.Mismatch);
        }
    }

    [Fact]
    public void GoldenSet_IsComplete()
    {
        // duel, squad, squad tampered, run v2, break (item-pass: One More entries carry "extra": true),
        // ult and ult tampered (ult-interrupts: out-of-turn ults carry "interrupt": true), and the atomic-battles
        // tampered pair that reach the end of the battle (FinalHashMismatch, OutcomeMismatch), and content-pass's status
        // and boss battles (statuses, affinities, skipped party turns, phases) with the tampered skip (TurnMismatch),
        // and playable-demo's mirror boss (a v2 snapshot whose boss copies the party's items), and auto-battle's battle
        // played by the player's Auto with its tampered copy (an entry dropped: TurnMismatch), and skill-points' battle
        // (SP gained on basics, scaled costs, level skills) with two tampered copies (an unaffordable and an unlearned
        // ability: IllegalAbility), and item-power's four kernel-hook battles (procs, dying, echo, copies), each with a tampered copy,
        // and second-pack's five (meter, bleed, hpcost, health, crit: HP costs, heal events, meters, low-HP states, Bleed,
        // lifesteal, Focus and Silvered), each with a tampered copy, and descent-lifebinder's row aims (a hit with an aimed
        // heal, a meter follow-up striking a random enemy and healing the party) with its tampered copy, and overtime-all's
        // stalemate the battle rules' clock ends (a verified Defeat) with its copy claiming the turn cap (OutcomeMismatch).
        Assert.Equal(40, Requests().Count);
        Assert.Equal(40, Results().Count);
    }

    private static TheoryData<string> Files(Func<string, bool> filter)
    {
        var data = new TheoryData<string>();
        foreach (var path in Directory.GetFiles(GoldenDir, "*.json").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (filter(name))
            {
                data.Add(name);
            }
        }

        return data;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Rpg.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found above the test output.");
    }
}
