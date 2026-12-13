using System.Text.Json;

namespace Rpg.Hosting.Tests.Observability;

/// <summary>
/// Spec observability 6.1, 6.2 (O7, O14, F6): the dashboards and alerts as code. They parse, every <c>rpg_*</c> metric they read
/// is one a service publishes, every published instrument is on a panel or an alert or listed with a reason in
/// <c>infra/grafana/not_graphed.md</c>, every query parses in the pinned Prometheus, and the Overview's queries return series for
/// a synthetic load spike. A dashboard that reads a metric that no longer exists fails here, not in an outage.
/// </summary>
public sealed class DashboardTests(PrometheusFixture prometheus) : IClassFixture<PrometheusFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Every_dashboard_parses_and_has_a_unique_uid()
    {
        var uids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Dashboards.Files())
        {
            var name = Path.GetFileName(file);
            using var document = Dashboards.Read(file);
            var root = document.RootElement;
            var uid = root.GetProperty("uid").GetString();
            Assert.False(string.IsNullOrWhiteSpace(uid), $"{name} has no uid");
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("title").GetString()), $"{name} has no title");
            Assert.True(uids.TryAdd(uid!, name), $"{name} and {uids.GetValueOrDefault(uid!)} share the uid {uid}");

            var ids = Dashboards.Panels(root).Select(p => p.GetProperty("id").GetInt32()).ToList();
            var repeated = ids.GroupBy(i => i).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.True(repeated.Count == 0, $"{name} repeats the panel ids {string.Join(", ", repeated)}");
        }

        Assert.Contains("rpg-overview", uids.Keys);   // O7: Grafana's home (GF_DASHBOARDS_DEFAULT_HOME_DASHBOARD_PATH)
    }

    /// <summary>O7: every tile's link opens a dashboard that is provisioned.</summary>
    [Fact]
    public void Every_panel_link_opens_a_provisioned_dashboard()
    {
        var uids = Dashboards.Files().Select(f =>
        {
            using var document = Dashboards.Read(f);
            return document.RootElement.GetProperty("uid").GetString();
        }).ToHashSet(StringComparer.Ordinal);
        var broken = new List<string>();
        foreach (var file in Dashboards.Files())
        {
            using var document = Dashboards.Read(file);
            foreach (var panel in Dashboards.Panels(document.RootElement))
            {
                if (!panel.TryGetProperty("links", out var links))
                {
                    continue;
                }

                foreach (var url in links.EnumerateArray().Select(l => l.GetProperty("url").GetString() ?? ""))
                {
                    if (!url.StartsWith("/d/", StringComparison.Ordinal) || !uids.Contains(url[3..]))
                    {
                        broken.Add($"{Path.GetFileName(file)} '{panel.GetProperty("title").GetString()}': {url}");
                    }
                }
            }
        }

        Assert.True(broken.Count == 0, "Links to no provisioned dashboard:\n" + string.Join("\n", broken));
    }

    [Fact]
    public void Every_dashboard_metric_exists()
    {
        var published = Instruments.All().SelectMany(i => i.SeriesNames).ToHashSet(StringComparer.Ordinal);
        var unknown = Dashboards.AllQueries()
            .SelectMany(q => Dashboards.MetricNames(q.Expr).Where(n => !published.Contains(n)).Select(n => $"{q.Source} '{q.Where}': {n}"))
            .ToList();

        Assert.True(unknown.Count == 0, "Read but published by no service:\n" + string.Join("\n", unknown));
    }

    [Fact]
    public void Every_instrument_is_graphed_or_listed()
    {
        var read = Dashboards.AllQueries().SelectMany(q => Dashboards.MetricNames(q.Expr)).ToHashSet(StringComparer.Ordinal);
        var listed = Dashboards.NotGraphed();
        var instruments = Instruments.All();

        var missing = instruments.Where(i => !i.SeriesNames.Any(read.Contains) && !listed.Contains(i.BaseName))
            .Select(i => $"{i.BaseName} ({i.Meter} {i.Instrument})").ToList();
        Assert.True(missing.Count == 0,
            "On no panel or alert, and not in infra/grafana/not_graphed.md:\n" + string.Join("\n", missing));

        // The list stays honest: only instruments that exist, and none that a panel or alert already reads.
        var byBase = instruments.ToDictionary(i => i.BaseName, StringComparer.Ordinal);
        var stale = listed.Where(n => !byBase.TryGetValue(n, out var i) || i.SeriesNames.Any(read.Contains)).ToList();
        Assert.True(stale.Count == 0, "not_graphed.md lists instruments that are gone or graphed: " + string.Join(", ", stale));
    }

    [Fact]
    public async Task Every_query_parses()
    {
        var failed = new List<string>();
        foreach (var query in Dashboards.AllQueries())
        {
            var (ok, error, _) = await prometheus.QueryAsync(query.Expr, SpikeScrape.QueryTime, Ct);
            if (!ok)
            {
                failed.Add($"{query.Source} '{query.Where}': {error}\n  {query.Expr}");
            }
        }

        Assert.True(failed.Count == 0, "Prometheus refused:\n" + string.Join("\n", failed));
    }

    /// <summary>Acceptance scenario 7's screen: the spike and its recovery reach every Overview query (6.2).</summary>
    [Fact]
    public async Task Overview_queries_return_series()
    {
        var empty = new List<string>();
        var queries = Dashboards.QueriesOf(Path.Combine(Dashboards.Folder, "overview.json")).ToList();
        Assert.NotEmpty(queries);
        foreach (var query in queries)
        {
            var (ok, error, series) = await prometheus.QueryAsync(query.Expr, SpikeScrape.QueryTime, Ct);
            if (!ok || series == 0)
            {
                empty.Add($"'{query.Where}': {(ok ? "no series" : error)}\n  {query.Expr}");
            }
        }

        Assert.True(empty.Count == 0, "Overview queries with nothing for the spike:\n" + string.Join("\n", empty));
    }
}
