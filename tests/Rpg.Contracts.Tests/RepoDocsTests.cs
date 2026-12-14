using System.Text.RegularExpressions;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Keeps the instruction files Claude Code loads into every session small. The root CLAUDE.md once grew to 155 KB
/// because every slice appended its feature list to the "Current state" table; the detail belongs in the slice's spec
/// and in specs/design/system-map.md (2026-11-29).
/// </summary>
public class RepoDocsTests
{
    private const int RootClaudeMdMaxBytes = 24 * 1024;
    private const int ClientClaudeMdMaxBytes = 40 * 1024;

    [Fact]
    public void RootClaudeMd_StaysUnderItsBudget()
    {
        AssertUnder(Path.Combine(RepoRoot(), "CLAUDE.md"), RootClaudeMdMaxBytes);
    }

    [Fact]
    public void ClientClaudeMd_StaysUnderItsBudget()
    {
        AssertUnder(Path.Combine(RepoRoot(), "client-godot", "CLAUDE.md"), ClientClaudeMdMaxBytes);
    }

    /// <summary>
    /// Spec live-dashboard 6.1: the "Current state" rows of the components that were empty stay honest. A row says
    /// <c>**Empty.**</c> exactly while its folder holds nothing (CLAUDE.md: "Do not describe or code against components listed
    /// as empty as though they exist").
    /// </summary>
    [Theory]
    [InlineData("web-dashboard/")]
    [InlineData("load-test/")]
    public void CurrentStateRow_SaysEmpty_OnlyWhileTheFolderIsEmpty(string folder)
    {
        var root = RepoRoot();
        var row = File.ReadAllLines(Path.Combine(root, "CLAUDE.md")).SingleOrDefault(l => l.StartsWith($"| `{folder}` |", StringComparison.Ordinal));
        Assert.NotNull(row);
        var directory = Path.Combine(root, folder.TrimEnd('/'));
        var hasFiles = Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Any(f => !f.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        Assert.True(hasFiles != row.Contains("**Empty.**", StringComparison.Ordinal),
            $"CLAUDE.md's row for {folder} {(hasFiles ? "says it is empty, but it holds files" : "describes files the folder does not hold")}.");
    }

    /// <summary>Spec live-dashboard L3, 6.1: the dashboard's dev server forwards only the Analytics API, to Analytics.</summary>
    [Fact]
    public void WebDashboard_DevProxy_ForwardsOnlyAnalytics()
    {
        var config = File.ReadAllText(Path.Combine(RepoRoot(), "web-dashboard", "vite.config.ts"));
        var proxy = Regex.Match(config, @"proxy:\s*\{(?<body>(?:[^{}]|\{[^{}]*\})*)\}", RegexOptions.Singleline);
        Assert.True(proxy.Success, "vite.config.ts has no server.proxy block.");
        var keys = Regex.Matches(proxy.Groups["body"].Value, @"^\s*'(?<key>[^']+)'\s*:", RegexOptions.Multiline).Select(m => m.Groups["key"].Value);
        Assert.Equal(["/api/v1/analytics/"], keys);
        Assert.Contains("analyticsTarget = 'http://127.0.0.1:5200'", config);
        Assert.Contains("target: analyticsTarget", proxy.Groups["body"].Value);
    }

    private static void AssertUnder(string path, int maxBytes)
    {
        var size = new FileInfo(path).Length;
        Assert.True(size <= maxBytes,
            $"{path} is {size} bytes, over its {maxBytes}-byte budget. Move slice detail to its spec or to " +
            "specs/design/system-map.md and keep one short row per component.");
    }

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
