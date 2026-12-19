using System.Text.Json;
using Amazon.Runtime;
using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Rpg.Hosting.Kafka;

namespace Rpg.Hosting.Lake;

/// <summary>
/// Spec data-lake DL13: the one-shot command behind <c>tools/lake.sh check</c>, run by a service binary (Rpg.Analytics
/// <c>--lake-check</c>) with that service's <c>Kafka</c> settings and the section <c>Lake</c>. Reads only.
/// </summary>
public static class LakeCheckCommand
{
    public const string Option = "--lake-check";

    /// <returns>0: the lake is complete; 1: it is not (the reasons are printed); 2: Kafka or the store could not be asked.</returns>
    public static async Task<int> RunAsync(IConfiguration configuration, TextWriter output, CancellationToken ct)
    {
        var kafka = configuration.GetSection(KafkaOptions.Section).Get<KafkaOptions>() ?? new KafkaOptions();
        var lake = configuration.GetSection(LakeOptions.Section).Get<LakeOptions>() ?? new LakeOptions();
        if (lake.AccessKey.Length == 0 || lake.SecretKey.Length == 0)
        {
            await output.WriteLineAsync("lake check: Lake:AccessKey and Lake:SecretKey are not set (LAKE_ACCESS_KEY and LAKE_SECRET_KEY in infra/.env)");
            return 2;
        }

        LakeReport report;
        try
        {
            using var store = new S3LakeStore(lake);
            report = await new LakeCheck(new LakeReader(store, lake), kafka, TimeProvider.System)
                .RunAsync([.. LakeSink.Topics.Select(kafka.Topic)], ct);
        }
        catch (Exception e) when (e is KafkaException or AmazonServiceException or AmazonClientException or HttpRequestException or IOException
            or InvalidDataException or JsonException or TimeoutException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            await output.WriteLineAsync($"lake check: could not check: {e.Message}");
            return 2;
        }

        foreach (var topic in report.Partitions.GroupBy(p => p.State.Topic))
        {
            await output.WriteLineAsync($"{topic.Key}: {topic.Count()} partitions, {topic.Sum(p => p.LakeEnd)} facts in the lake, "
                + $"{topic.Sum(p => p.State.End)} written to the topic, {topic.Sum(p => Math.Max(0, p.State.End - p.LakeEnd))} still to come");
        }

        foreach (var note in report.Notes)
        {
            await output.WriteLineAsync($"note: {note}");
        }

        foreach (var problem in report.Problems)
        {
            await output.WriteLineAsync($"PROBLEM {problem}");
        }

        await output.WriteLineAsync(report.Complete ? "lake check: complete" : $"lake check: NOT complete ({report.Problems.Count} problems)");
        return report.Complete ? 0 : 1;
    }
}
