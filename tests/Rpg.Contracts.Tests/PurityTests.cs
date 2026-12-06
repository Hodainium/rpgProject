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

    /// <summary>
    /// Spec kafka-jobs 6: Kafka is the one messaging platform. No project brings RabbitMQ back, and only Rpg.Verification, the
    /// API and the worker (and their tests) reference the Kafka client: never Rpg.Contracts or Rpg.Client.
    /// </summary>
    [Fact]
    public void NoProject_ReferencesRabbitMq_AndOnlyTheServicesReferenceKafka()
    {
        var root = RepoRoot();
        var files = new[] { "src", "tests" }
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(root, dir), "*.csproj", SearchOption.AllDirectories))
            .Append(Path.Combine(root, "client-godot", "rpgDemo.csproj"))
            .Append(Path.Combine(root, "Directory.Packages.props"));
        Assert.All(files, path =>
        {
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("RabbitMQ", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Testcontainers.RabbitMq", text, StringComparison.Ordinal);
        });
        foreach (var project in new[] { "src/Rpg.Contracts/Rpg.Contracts.csproj", "src/Rpg.Client/Rpg.Client.csproj", "client-godot/rpgDemo.csproj" })
        {
            Assert.DoesNotContain("Confluent", File.ReadAllText(Path.Combine(root, project)), StringComparison.Ordinal);
        }
    }

    /// <summary>Spec kafka-jobs 3: the outbox carries Kafka jobs only.</summary>
    [Fact]
    public void TheOutbox_HasOnlyTheKafkaDestination()
    {
        var destinations = typeof(Rpg.Hosting.Outbox.OutboxDestination)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!);
        Assert.Equal(["kafka"], destinations);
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
