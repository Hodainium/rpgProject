using System.Text.RegularExpressions;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec apache-kafka 6.2: the broker is pinned once and the same everywhere. Pure file checks: compose's broker image and the
/// tests' are the same Apache Kafka, nothing still calls Redpanda's tool or runs its broker image, and the broker's JVM flags
/// are never set container-wide (F6).
/// </summary>
public partial class KafkaPinTests
{
    [Fact]
    public void TheComposeImage_AndTheTestImage_AreTheSameKafka()
    {
        var root = RepoRoot();
        var from = File.ReadAllLines(Path.Combine(root, "infra", "kafka", "Dockerfile"))
            .Select(l => FromLine().Match(l)).Single(m => m.Success).Groups[1].Value;
        var test = TestImage().Match(File.ReadAllText(Path.Combine(root, "tests", "Rpg.GameServerApi.Tests", "Infrastructure",
            "TestKafka.cs")));
        Assert.True(test.Success, "TestKafka.Image not found");
        Assert.StartsWith("apache/kafka:4.", from, StringComparison.Ordinal);
        Assert.Equal(from, test.Groups[1].Value);
    }

    /// <summary>
    /// No file under tools/, infra/, tests/ or src/ names Redpanda's CLI or its broker image (Redpanda Console, a Kafka client
    /// UI, stays: AK7). Build output and this file are skipped.
    /// </summary>
    [Fact]
    public void NoScriptOrTest_CallsRpk_OrRunsRedpanda()
    {
        var root = RepoRoot();
        var self = Path.Combine(root, "tests", "Rpg.Contracts.Tests", "KafkaPinTests.cs");
        var found = new List<string>();
        foreach (var folder in new[] { "tools", "infra", "tests", "src" })
        {
            foreach (var file in SourceFiles(Path.Combine(root, folder)))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (file == self || !TextFile().IsMatch(Path.GetFileName(file)))
                {
                    continue;
                }

                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (Rpk().IsMatch(lines[i]) || lines[i].Contains("redpandadata/redpanda", StringComparison.Ordinal))
                    {
                        found.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
                    }
                }
            }
        }

        Assert.True(found.Count == 0, "Redpanda's tool or broker image is still named:\n" + string.Join("\n", found));
    }

    /// <summary>
    /// F6 (AK2, review fix 1): compose's kafka service sets neither KAFKA_OPTS nor KAFKA_HEAP_OPTS (every kafka-*.sh in the
    /// container would inherit them: a 1 GB heap and the agent's port per CLI call), and its healthcheck clears both.
    /// </summary>
    [Fact]
    public void TheComposeFile_SetsNoContainerWideKafkaOpts()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), "infra", "docker-compose.yml"));
        var start = Array.IndexOf(lines, "  kafka:");
        Assert.True(start >= 0, "no kafka service in infra/docker-compose.yml");
        var service = lines.Skip(start + 1).TakeWhile(l => !ServiceStart().IsMatch(l)).ToList();

        Assert.DoesNotContain(service, l => ContainerWideOpts().IsMatch(l));
        Assert.Contains(service, l => l.Contains("RPG_BROKER_HEAP:", StringComparison.Ordinal));
        Assert.Contains(service, l => l.Contains("RPG_BROKER_AGENT:", StringComparison.Ordinal));
        var health = Assert.Single(service, l => l.TrimStart().StartsWith("test:", StringComparison.Ordinal));
        Assert.Contains("KAFKA_OPTS= ", health, StringComparison.Ordinal);
        Assert.Matches("KAFKA_HEAP_OPTS=-Xmx[0-9]+m ", health);
    }

    [GeneratedRegex(@"^FROM\s+(\S+)\s*$")]
    private static partial Regex FromLine();

    [GeneratedRegex("""public const string Image = "([^"]+)";""")]
    private static partial Regex TestImage();

    [GeneratedRegex(@"(^|[^A-Za-z0-9_])rpk([^A-Za-z0-9_]|$)")]
    private static partial Regex Rpk();

    /// <summary>The files under a folder, never descending into build output, packages or Docker data.</summary>
    private static IEnumerable<string> SourceFiles(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            yield return file;
        }

        foreach (var child in Directory.EnumerateDirectories(folder).Where(d => !SkippedFolders.Contains(Path.GetFileName(d))))
        {
            foreach (var file in SourceFiles(child))
            {
                yield return file;
            }
        }
    }

    private static readonly HashSet<string> SkippedFolders =
        ["bin", "obj", "node_modules", "TestResults", "dist", "data", ".godot", ".vs"];

    [GeneratedRegex(@"(\.(cs|csproj|props|sh|py|yml|yaml|json|sql|md|txt|ps1|toml|conf|properties)|^Dockerfile.*)$")]
    private static partial Regex TextFile();

    [GeneratedRegex(@"^  [A-Za-z0-9_-]+:\s*$|^[A-Za-z]")]
    private static partial Regex ServiceStart();

    [GeneratedRegex(@"^\s+-?\s*KAFKA_(HEAP_)?OPTS\s*[:=]")]
    private static partial Regex ContainerWideOpts();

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
