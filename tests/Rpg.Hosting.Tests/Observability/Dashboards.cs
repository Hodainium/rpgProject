using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rpg.Hosting.Tests.Observability;

/// <summary>One PromQL expression and where it is written (a dashboard panel or an alert rule).</summary>
public sealed record Query(string Source, string Where, string Expr);

/// <summary>
/// Spec observability 6.1: the provisioned dashboards (<c>infra/grafana/provisioning/dashboards/*.json</c>) and the alert rules
/// (<c>infra/prometheus/alerts.yml</c>) as data: their PromQL and the <c>rpg_*</c> metric names it reads.
/// </summary>
public static partial class Dashboards
{
    public static string Root { get; } = FindRoot();

    public static string Folder => Path.Combine(Root, "infra", "grafana", "provisioning", "dashboards");

    public static IReadOnlyList<string> Files() =>
        [.. Directory.GetFiles(Folder, "*.json").OrderBy(f => f, StringComparer.Ordinal)];

    public static JsonDocument Read(string file) => JsonDocument.Parse(File.ReadAllText(file));

    /// <summary>Every panel of a dashboard, the panels inside rows included.</summary>
    public static IEnumerable<JsonElement> Panels(JsonElement dashboard)
    {
        foreach (var panel in dashboard.GetProperty("panels").EnumerateArray())
        {
            yield return panel;
            if (panel.TryGetProperty("panels", out var inner))
            {
                foreach (var nested in inner.EnumerateArray())
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>The PromQL of one dashboard: every target with an <c>expr</c> (a Tempo target has none).</summary>
    public static IEnumerable<Query> QueriesOf(string file)
    {
        using var document = Read(file);
        var name = Path.GetFileName(file);
        var queries = new List<Query>();
        foreach (var panel in Panels(document.RootElement))
        {
            if (!panel.TryGetProperty("targets", out var targets))
            {
                continue;
            }

            foreach (var target in targets.EnumerateArray())
            {
                if (target.TryGetProperty("expr", out var expr) && expr.GetString() is { Length: > 0 } text)
                {
                    queries.Add(new Query(name, panel.GetProperty("title").GetString() ?? "", text));
                }
            }
        }

        return queries;
    }

    /// <summary>Every rule's <c>expr</c> in alerts.yml (each is written on one line).</summary>
    public static IEnumerable<Query> AlertQueries()
    {
        var lines = File.ReadAllLines(Path.Combine(Root, "infra", "prometheus", "alerts.yml"));
        string alert = "";
        foreach (var line in lines)
        {
            if (AlertLine().Match(line) is { Success: true } a)
            {
                alert = a.Groups[1].Value;
            }
            else if (ExprLine().Match(line) is { Success: true } e)
            {
                yield return new Query("alerts.yml", alert, e.Groups[1].Value.Trim());
            }
        }
    }

    public static IEnumerable<Query> AllQueries() => Files().SelectMany(QueriesOf).Concat(AlertQueries());

    /// <summary>The <c>rpg_*</c> names a PromQL expression reads.</summary>
    public static IEnumerable<string> MetricNames(string expr) => RpgName().Matches(expr).Select(m => m.Value).Distinct();

    /// <summary>The base names listed in <c>infra/grafana/not_graphed.md</c>: lines "- `rpg_…`: why".</summary>
    public static IReadOnlyList<string> NotGraphed() =>
        [.. File.ReadAllLines(Path.Combine(Root, "infra", "grafana", "not_graphed.md"))
            .Select(l => NotGraphedLine().Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value)];

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Rpg.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Rpg.slnx not found");
    }

    [GeneratedRegex(@"\brpg_[a-z0-9_]+\b")]
    private static partial Regex RpgName();

    [GeneratedRegex(@"^\s*- alert:\s*(\S+)")]
    private static partial Regex AlertLine();

    [GeneratedRegex(@"^\s*expr:\s*(.+)$")]
    private static partial Regex ExprLine();

    [GeneratedRegex(@"^- `(rpg_[a-z0-9_]+)`")]
    private static partial Regex NotGraphedLine();
}
