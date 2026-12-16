namespace Rpg.Hosting.Tests;

/// <summary>
/// Spec observability (PR 1 review, user 2026-12-12): every service sets its telemetry up through <c>RpgTelemetry.AddRpgTelemetry</c>,
/// so the API's "no trace backend" test (<c>TraceExportTests</c>, F1) covers the code all six run. A service that builds its own
/// OpenTelemetry pipeline again would drift from it unnoticed.
/// </summary>
public class TelemetrySetupTests
{
    private static readonly string[] Services =
        ["Rpg.GameServerApi", "Rpg.VerifierWorker", "Rpg.EconomyApi", "Rpg.Inbox", "Rpg.Challenges", "Rpg.Analytics", "Rpg.Gateway"];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found above the test output.");
    }

    [Fact]
    public void Every_service_uses_the_shared_telemetry_setup()
    {
        var root = RepoRoot();
        // Every service project under src/ that has a Program.cs is one of the seven (a new service must join the list).
        var found = Directory.GetDirectories(Path.Combine(root, "src"))
            .Where(d => File.Exists(Path.Combine(d, "Program.cs")))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal);
        Assert.Equal(Services.Order(StringComparer.Ordinal), found);

        foreach (var service in Services)
        {
            var program = File.ReadAllText(Path.Combine(root, "src", service, "Program.cs"));
            Assert.True(program.Contains(".AddRpgTelemetry(", StringComparison.Ordinal), $"{service} does not call AddRpgTelemetry");
            Assert.False(program.Contains("AddOpenTelemetry()", StringComparison.Ordinal),
                $"{service} builds its own OpenTelemetry pipeline; add what it needs through AddRpgTelemetry's callbacks");
        }
    }
}
