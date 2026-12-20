using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Rpg.Challenges;
using Rpg.Contracts.Facts;
using Rpg.EconomyApi;
using Rpg.Hosting.Kafka;
using Rpg.Hosting.Lake;
using Rpg.Hosting.Tests.Observability;
using Rpg.Verification;

namespace Rpg.Hosting.Tests.Lake;

/// <summary>
/// Spec data-lake DL14: the fact topics keep everything unless <c>Kafka:FactRetention</c> is set, which only a stack with the lake
/// does. What <c>tools/lake.sh</c> refuses is checked by <c>tools/e2e.sh --check</c>. No Docker.
/// </summary>
public sealed class FactRetentionTests
{
    private static KafkaOptions Options(string? retention) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Kafka:FactPartitions"] = "3", ["Kafka:FactRetention"] = retention })
        .Build().GetSection(KafkaOptions.Section).Get<KafkaOptions>()!;

    private static List<JobTopic> Created(KafkaOptions options) =>
        [.. VerifyKafka.FactTopicList(options), .. EconomyOutbox.Topics(options), .. ChallengeOutbox.Topics(options)];

    [Theory]
    [InlineData(null, -1)]
    [InlineData("", -1)]   // compose passes an empty KAFKA_FACT_RETENTION
    [InlineData("30.00:00:00", 2592000000)]
    public void TheFiveFactTopics_AreCreatedWithIt_AndNoOtherTopic(string? configured, long milliseconds)
    {
        var topics = Created(Options(configured));
        var facts = topics.Where(t => LakeSink.Topics.Contains(t.Name)).ToList();

        Assert.Equal(LakeSink.Topics.Order(), facts.Select(t => t.Name).Order());
        Assert.All(facts, t => Assert.Equal((3, milliseconds), (t.Partitions, (long)t.Retention.TotalMilliseconds)));
        Assert.All(topics.Except(facts), t => Assert.Equal(TimeSpan.FromDays(30), t.Retention));   // the dead letters
    }

    /// <summary>Kafka would take 0 and delete every fact at the next cleanup.</summary>
    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-1")]
    public void ARetentionThatIsNotPositive_IsRefused(string configured) =>
        Assert.ThrowsAny<Exception>(() => Options(configured));

    /// <summary>lake.sh expire gives 30 days to the five topics the sink archives; dev_stack.sh never creates one with them (DL13's checks come first).</summary>
    [Fact]
    public void TheScripts_AgreeOnTheRetention_AndTheTopics()
    {
        var lake = File.ReadAllText(Path.Combine(Dashboards.Root, "tools", "lake.sh"));
        var stack = File.ReadAllText(Path.Combine(Dashboards.Root, "tools", "dev_stack.sh"));
        var expired = TimeSpan.FromMilliseconds(long.Parse(Regex.Match(lake, "(?m)^keep_ms=(\\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(JobTopic.Kept, expired);
        Assert.DoesNotContain("Kafka__FactRetention=", stack);
        Assert.Contains("unset Kafka__FactRetention", stack);
        Assert.Equal(LakeSink.Topics, Regex.Match(lake, "(?m)^facts=\\((.+)\\)").Groups[1].Value.Split(' '));
    }

    /// <summary>
    /// <c>lake.sh expire</c> waits for every service's group that reads a fact topic.
    /// </summary>
    [Fact]
    public void Expire_AsksEveryReader()
    {
        var lake = File.ReadAllText(Path.Combine(Dashboards.Root, "tools", "lake.sh"));
        string[] expected =
        [
            $"{RunFactsHandler.Group}:{FactTopics.RunVerified}", $"{RunFactsHandler.LockGroup}:{FactTopics.RunFacts}",
            $"{ChallengeConsumers.GrantsGroup}:{ChallengeFactTopics.ChallengeFacts}", $"{ChallengeConsumers.Group}:{FactTopics.RunVerified}",
            $"{InboxConsumers.EconomyGroup}:{EconomyFactTopics.EconomyFacts}", $"{InboxConsumers.ChallengesGroup}:{ChallengeFactTopics.ChallengeFacts}",
            $"rpg-analytics:{FactTopics.RunActions}", $"rpg-analytics:{FactTopics.RunFacts}", $"rpg-analytics:{FactTopics.RunVerified}",   // AnalyticsOptions' default
            $"{AnalyticsConsumers.EconomyGroup}:{EconomyFactTopics.EconomyFacts}", $"{AnalyticsConsumers.ChallengesGroup}:{ChallengeFactTopics.ChallengeFacts}",
        ];

        Assert.Equal(expected.Order(), Regex.Match(lake, @"(?s)\nreaders=\((.+?)\)").Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Order());
    }

    /// <summary>Kafka forgets an idle group's offsets after 7 days by default: shorter than the topics, the group would reread them.</summary>
    [Fact]
    public void TheBroker_RemembersOffsets_LongerThanAnyTopicKeepsItsMessages()
    {
        var compose = File.ReadAllText(Path.Combine(Dashboards.Root, "infra", "docker-compose.yml"));
        var minutes = Regex.Match(compose, "KAFKA_OFFSETS_RETENTION_MINUTES: \"(\\d+)\"");
        Assert.True(minutes.Success);
        Assert.True(TimeSpan.FromMinutes(int.Parse(minutes.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) > JobTopic.Kept);
    }

    /// <summary>
    /// A broker that was off for longer than the retention gives its consumers time to read before it deletes (measured: 30 s by
    /// default, sooner than the stack is up).
    /// </summary>
    [Fact]
    public void TheBrokersFirstCleanup_WaitsForTheConsumers()
    {
        var compose = File.ReadAllText(Path.Combine(Dashboards.Root, "infra", "docker-compose.yml"));
        var delay = Regex.Match(compose, "KAFKA_LOG_INITIAL_TASK_DELAY_MS: \"(\\d+)\"");
        Assert.True(delay.Success);
        Assert.Equal(TimeSpan.FromMinutes(15), TimeSpan.FromMilliseconds(long.Parse(delay.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
    }
}
