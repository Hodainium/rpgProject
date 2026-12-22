using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Rpg.Challenges;
using Rpg.Contracts.Facts;
using Rpg.EconomyApi;
using Rpg.Hosting.Tests.Observability;
using Rpg.Verification;

namespace Rpg.Hosting.Tests.Tiered;

/// <summary>
/// Spec tiered-storage 6.2: the fact topics keep every fact, plain or tiered, and nothing in the repo can give one an end. No Docker.
/// </summary>
public sealed class FactRetentionTests
{
    private static readonly string[] Facts =
        [FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified, EconomyFactTopics.EconomyFacts, ChallengeFactTopics.ChallengeFacts];

    private static KafkaOptions Options(string? local) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Kafka:FactPartitions"] = "3", ["Kafka:FactLocalRetention"] = local })
        .Build().GetSection(KafkaOptions.Section).Get<KafkaOptions>()!;

    private static List<JobTopic> Created(KafkaOptions options) =>
        [.. VerifyKafka.AllTopics(options), .. EconomyOutbox.Topics(options), .. ChallengeOutbox.Topics(options)];

    private static string Compose { get; } = File.ReadAllText(Path.Combine(Dashboards.Root, "infra", "docker-compose.yml"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]   // compose passes an empty KAFKA_FACT_LOCAL_RETENTION
    public void WithoutTheSetting_TheFactTopicsArePlain_AndKeepEverything(string? configured)
    {
        var facts = Created(Options(configured)).Where(t => Facts.Contains(t.Name)).ToList();

        Assert.Equal(Facts.Order(), facts.Select(t => t.Name).Order());
        Assert.All(facts, t => Assert.Equal(["cleanup.policy=delete", "retention.ms=-1"], Text(t)));
        Assert.All(facts, t => Assert.Equal(3, t.Partitions));
    }

    [Fact]
    public void WithTheSetting_TheFactTopicsAreTiered_AndStillKeepEverything()
    {
        var facts = Created(Options("30.00:00:00")).Where(t => Facts.Contains(t.Name)).ToList();

        Assert.Equal(Facts.Order(), facts.Select(t => t.Name).Order());
        Assert.All(facts, t => Assert.Equal(["cleanup.policy=delete", "local.retention.ms=2592000000", "remote.storage.enable=true",
            "retention.ms=-1", "segment.ms=86400000"], Text(t)));
    }

    /// <summary>TS4: jobs, retries, verdicts and dead letters are not history; they stay on the disk for their 30 days.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("30.00:00:00")]
    public void EveryOtherTopic_IsPlain_AndKeeps30Days(string? configured)
    {
        var others = Created(Options(configured)).Where(t => !Facts.Contains(t.Name)).ToList();

        Assert.NotEmpty(others);
        Assert.All(others, t => Assert.Equal(["cleanup.policy=delete", "retention.ms=2592000000"], Text(t)));
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-1")]
    public void ALocalRetentionThatIsNotPositive_IsRefused(string configured) =>
        Assert.ThrowsAny<Exception>(() => Options(configured));

    /// <summary>F7: on a tiered topic a finite retention deletes the copy in S3 as well. No script and no compose setting gives one.</summary>
    [Fact]
    public void NoScript_SetsAFiniteRetention()
    {
        var finite = new Regex(@"(?<![\w.])retention\.(ms|bytes)\s*=\s*(?!-1\b)", RegexOptions.IgnoreCase);
        Assert.Matches(finite, "--add-config retention.ms=$2");   // the pattern finds what 7c's lake.sh did
        Assert.Matches(finite, "remote.storage.enable=true,retention.ms=2592000000");
        Assert.DoesNotMatch(finite, "local.retention.ms=2592000000,retention.ms=-1");
        string[] folders = [Path.Combine(Dashboards.Root, "tools"), Path.Combine(Dashboards.Root, "infra", "kafka"), Path.Combine(Dashboards.Root, "infra", "prometheus")];
        var files = folders.SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories)).ToList();

        Assert.Contains(files, f => f.EndsWith("dev_stack.sh", StringComparison.Ordinal));
        Assert.DoesNotContain(files, f => finite.IsMatch(File.ReadAllText(f)));
        Assert.DoesNotMatch(new Regex("FactRetention|FACT_RETENTION"), Compose);
    }

    /// <summary>TS5: the same 30 days wherever new fact topics are made.</summary>
    [Fact]
    public void TheDevStackAndCompose_KeepFacts30DaysOnTheDisk()
    {
        var stack = File.ReadAllText(Path.Combine(Dashboards.Root, "tools", "dev_stack.sh"));

        Assert.Equal(TimeSpan.Parse("30.00:00:00", System.Globalization.CultureInfo.InvariantCulture), JobTopic.Kept);
        Assert.Contains("export \"Kafka__FactLocalRetention=${Kafka__FactLocalRetention:-30.00:00:00}\"", stack);
        Assert.Equal(2, Regex.Count(Compose, Regex.Escape("Kafka__FactLocalRetention: ${KAFKA_FACT_LOCAL_RETENTION-30.00:00:00}")));
    }

    /// <summary>Kafka forgets an idle group's offsets after 7 days by default: shorter than the topics, the group would reread them.</summary>
    [Fact]
    public void TheBroker_RemembersOffsets_LongerThanAnyTopicKeepsItsMessages()
    {
        var minutes = Regex.Match(Compose, "KAFKA_OFFSETS_RETENTION_MINUTES: \"(\\d+)\"");
        Assert.True(minutes.Success);
        Assert.True(TimeSpan.FromMinutes(int.Parse(minutes.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) > JobTopic.Kept);
    }

    /// <summary>
    /// A broker that was off for longer than the jobs' retention gives their consumers time to read before it deletes (measured: 30 s
    /// by default, sooner than the stack is up).
    /// </summary>
    [Fact]
    public void TheBrokersFirstCleanup_WaitsForTheConsumers()
    {
        var delay = Regex.Match(Compose, "KAFKA_LOG_INITIAL_TASK_DELAY_MS: \"(\\d+)\"");
        Assert.True(delay.Success);
        Assert.Equal(TimeSpan.FromMinutes(15), TimeSpan.FromMilliseconds(long.Parse(delay.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static IEnumerable<string> Text(JobTopic topic) => topic.Configs().Select(c => $"{c.Key}={c.Value}").Order(StringComparer.Ordinal);
}
