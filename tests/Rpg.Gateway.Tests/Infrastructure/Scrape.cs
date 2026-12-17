using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Rpg.Gateway.Tests.Infrastructure;

/// <summary>Reads the gateway's Prometheus scrape.</summary>
public static partial class Scrape
{
    /// <summary>Gauges appear after their first observation, counters after the first scrape; poll briefly.</summary>
    public static async Task<string> UntilAsync(GatewayFactory factory, Func<string, bool> ready, TimeSpan? limit = null)
    {
        using var http = factory.CreateClient();
        var deadline = Stopwatch.StartNew();
        string text;
        do
        {
            text = await http.GetStringAsync("/metrics", TestContext.Current.CancellationToken);
            if (ready(text))
            {
                break;
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        } while (deadline.Elapsed < (limit ?? TimeSpan.FromSeconds(15)));

        return text;
    }

    /// <summary>The value of the first series of <paramref name="name"/> whose labels contain every one of <paramref name="labels"/>.</summary>
    public static string? Value(string metrics, string name, params string[] labels) =>
        metrics.Split('\n')
            .Where(l => l.StartsWith(name + "{", StringComparison.Ordinal) || l.StartsWith(name + " ", StringComparison.Ordinal))
            .FirstOrDefault(l => labels.All(label => l.Contains(label, StringComparison.Ordinal)))
            ?.Split(' ')[1];

    /// <summary>The series lines of <paramref name="name"/> whose value is not 0 (spec api-gateway D6: some series exist at 0 from the start).</summary>
    public static IReadOnlyList<string> NonZero(string metrics, string name) =>
        [.. metrics.Split('\n').Where(l => l.StartsWith(name + "{", StringComparison.Ordinal) || l.StartsWith(name + " ", StringComparison.Ordinal))
            .Where(l => l.Split(' ')[1] != "0")];

    /// <summary>Every value a label takes in a metric's series.</summary>
    public static IReadOnlySet<string> LabelValues(string metrics, string name, string label) =>
        metrics.Split('\n').Where(l => l.StartsWith(name + "{", StringComparison.Ordinal))
            .Select(l => Regex.Match(l, $@"[{{,]{label}=""([^""]*)""")).Where(m => m.Success).Select(m => m.Groups[1].Value)
            .ToHashSet();
}
