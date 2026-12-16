using System.Reflection;
using System.Text.RegularExpressions;
using Rpg.Contracts.Battle;
using Rpg.Hosting.Kafka;
using Rpg.Verification;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec apache-kafka F5: Apache Kafka refuses a topic whose name equals an existing one after '.' → '_' (their metric names
/// would be the same). No two of our topics may collide that way: neither the bare names nor the names under the prefixes the
/// tests and e2e scenarios put in front of them.
/// </summary>
public partial class TopicNameTests
{
    [Fact]
    public void NoTwoTopics_CollideAfterDotToUnderscore()
    {
        var topics = AllTopics();
        Assert.True(topics.Count >= 17, $"only {topics.Count} topics found: {string.Join(", ", topics)}");
        AssertNoCollision(topics);

        // Every e2e scenario of one run shares the broker under e2e_<stamp>_<scenario>. (tools/e2e.sh).
        var scenarios = Directory.GetFiles(Path.Combine(RepoRoot(), "client-godot", "tests", "e2e"), "*.txt")
            .Select(Path.GetFileNameWithoutExtension).ToList();
        Assert.NotEmpty(scenarios);
        AssertNoCollision([.. scenarios.SelectMany(s => topics.Select(t => $"e2e_20261215_120000_{s}.{t}"))]);
    }

    /// <summary>
    /// Every topic name the services create: the public string constants of Rpg.Contracts that look like a topic, the retry
    /// tiers, and the job and fact topic lists the API and the worker create.
    /// </summary>
    private static List<string> AllTopics()
    {
        var constants = typeof(VerifyTopics).Assembly.GetTypes()
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f is { IsLiteral: true } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Where(v => TopicName().IsMatch(v));
        return
        [
            .. constants
                .Concat(VerifyTopics.RetryTiers.Select(t => t.Topic))
                .Concat(VerifyKafka.AllTopics(new KafkaOptions()).Select(t => t.Name))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];
    }

    private static void AssertNoCollision(IReadOnlyCollection<string> topics)
    {
        var collisions = topics.GroupBy(t => t.Replace('.', '_'), StringComparer.Ordinal)
            .Where(g => g.Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(g => string.Join(" / ", g))
            .ToList();
        Assert.True(collisions.Count == 0, "collide after '.' -> '_': " + string.Join("; ", collisions));
    }

    [GeneratedRegex("^[a-z][a-z0-9-]*(\\.[a-z0-9-]+)+$")]
    private static partial Regex TopicName();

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
