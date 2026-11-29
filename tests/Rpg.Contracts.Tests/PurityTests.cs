using Rpg.Client;
using Rpg.Contracts.Api.V1;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Guards the dependency rules in CLAUDE.md: Rpg.Contracts holds wire shapes only, and Rpg.Client depends on
/// nothing but Rpg.Contracts (no Godot, no server, no game logic packages).
/// </summary>
public class PurityTests
{
    [Fact]
    public void Contracts_ReferencesOnlySystemAssemblies()
    {
        var references = typeof(ServerInfoResponse).Assembly.GetReferencedAssemblies().Select(a => a.Name!);

        Assert.All(references, name => Assert.StartsWith("System", name));
    }

    [Fact]
    public void Client_ReferencesOnlySystemAssembliesAndContracts()
    {
        var references = typeof(GameServerClient).Assembly.GetReferencedAssemblies().Select(a => a.Name!);

        Assert.All(references, name => Assert.True(
            name.StartsWith("System", StringComparison.Ordinal) || name == "Rpg.Contracts",
            $"Rpg.Client must not reference {name}."));
    }

    /// <summary>Spec drop-kafka 6: Redpanda is gone; no project brings a Kafka client or container back.</summary>
    [Fact]
    public void NoProject_ReferencesKafkaOrRedpanda()
    {
        var root = RepoRoot();
        // The solution's own projects only: a worktree or a data folder under the root is not this build.
        var files = new[] { "src", "tests" }
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(root, dir), "*.csproj", SearchOption.AllDirectories))
            .Append(Path.Combine(root, "client-godot", "rpgDemo.csproj"))
            .Append(Path.Combine(root, "Directory.Packages.props"));
        Assert.All(files, path =>
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("Confluent.Kafka", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Testcontainers.Redpanda", text, StringComparison.Ordinal);
        });
    }

    /// <summary>Spec drop-kafka 3.2: the outbox carries RabbitMQ jobs only.</summary>
    [Fact]
    public void TheOutbox_HasOnlyTheRabbitDestination()
    {
        var destinations = typeof(Rpg.Verification.OutboxDestination)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!);
        Assert.Equal(["rabbit"], destinations);
        var sources = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        Assert.All(sources, path => Assert.DoesNotContain("redpanda", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase));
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
