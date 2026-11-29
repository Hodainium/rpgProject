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
