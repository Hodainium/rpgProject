using Rpg.Contracts.Facts;

namespace Rpg.Hosting.Lake;

/// <summary>Configuration section <c>Lake</c> (spec data-lake 3): where the fact archive lies. Any S3 store: the endpoint decides.</summary>
public sealed class LakeOptions
{
    public const string Section = "Lake";

    /// <summary>The store's S3 endpoint (locally SeaweedFS, infra/docker-compose.yml profile lake).</summary>
    public string ServiceUrl { get; set; } = "http://127.0.0.1:8333";

    public string Region { get; set; } = "us-east-1";

    public string Bucket { get; set; } = "rpg-lake";

    /// <summary>The directory of the first life of every topic (DL5, DL8); later lives continue in <c>facts-2</c>, <c>facts-3</c>, ….</summary>
    public string Prefix { get; set; } = "facts";

    /// <summary>From infra/.env (LAKE_ACCESS_KEY), never logged.</summary>
    public string AccessKey { get; set; } = "";

    /// <summary>From infra/.env (LAKE_SECRET_KEY), never logged.</summary>
    public string SecretKey { get; set; } = "";

    /// <summary>Records per handler transaction of a restore (DL9), as the live consumers' batch.</summary>
    public int RestoreBatchSize { get; set; } = 500;
}

/// <summary>The sink as <c>infra/kafka-connect/lake-sink.json</c> configures it (spec data-lake DL7; <c>LakeSinkConfigTests</c> compares them).</summary>
public static class LakeSink
{
    /// <summary>Connect's consumer group of the connector <c>lake-sink</c>: its committed offsets say what was uploaded.</summary>
    public const string ConsumerGroup = "connect-lake-sink";

    /// <summary>A file is closed at this many records at the latest.</summary>
    public const int FlushSize = 10000;

    /// <summary>A file is closed after this long at the latest, whether or not more records come.</summary>
    public static readonly TimeSpan Rotation = TimeSpan.FromSeconds(60);

    /// <summary>The five archived topics, unprefixed.</summary>
    public static readonly IReadOnlyList<string> Topics =
        [FactTopics.RunActions, FactTopics.RunFacts, FactTopics.RunVerified, EconomyFactTopics.EconomyFacts, ChallengeFactTopics.ChallengeFacts];
}
