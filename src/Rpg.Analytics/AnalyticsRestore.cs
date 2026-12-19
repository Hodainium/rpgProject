using Microsoft.Extensions.Options;
using Rpg.Hosting.Lake;

namespace Rpg.Analytics;

/// <summary>
/// Spec data-lake DL9: <c>Rpg.Analytics --restore-from-lake</c>, the three groups' data from the fact archive into an empty
/// database. The leaderboards are not written (Redis is never connected here): the service's first refresh rebuilds them (G17).
/// </summary>
public static class AnalyticsRestore
{
    /// <summary>Migration 0002 seeds its one row: no sign of consumed facts.</summary>
    private static readonly string[] SeededTables = ["view_refreshes"];

    public static Task<int> RunAsync(IServiceProvider services, TextWriter output, CancellationToken ct) => LakeRestoreCommand.RunAsync(
        [.. services.GetServices<ILakeRestore>()], services.GetRequiredService<AnalyticsMigrations>(), SeededTables,
        services.GetRequiredService<IOptions<LakeOptions>>().Value, services.GetRequiredService<IOptions<KafkaOptions>>().Value, output, ct);
}
