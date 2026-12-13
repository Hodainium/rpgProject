using System.Text.RegularExpressions;

namespace Rpg.Contracts.Tests;

/// <summary>
/// Spec keycloak-theme 6.1: the committed login theme (<c>infra/keycloak/themes/rpg</c>) is CSS only on top of keycloak.v2,
/// loads nothing from outside itself, ships its font licence, and compose serves it read-only.
/// </summary>
public partial class KeycloakThemeFileTests
{
    private static readonly string Theme = Path.Combine(RepoRoot(), "infra", "keycloak", "themes", "rpg");
    private static readonly string Login = Path.Combine(Theme, "login");
    private static readonly string Resources = Path.Combine(Login, "resources");

    private static Dictionary<string, string> Properties() =>
        File.ReadAllLines(Path.Combine(Login, "theme.properties"))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split('=', 2))
            .ToDictionary(p => p[0].Trim(), p => p.Length > 1 ? p[1].Trim() : "");

    private static string Css() => File.ReadAllText(Path.Combine(Resources, "css", "rpg.css"));

    /// <summary>K2, K7: extends keycloak.v2, keeps the parent's stylesheet and adds ours last; dark mode off.</summary>
    [Fact]
    public void ThemeProperties_ExtendKeycloakV2_WithOurStylesheetLast()
    {
        var properties = Properties();
        Assert.Equal("keycloak.v2", properties["parent"]);
        var styles = properties["styles"].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("css/styles.css", styles[0]);   // the parent's, resolved from keycloak.v2
        Assert.Equal("css/rpg.css", styles[^1]);
        Assert.Equal("false", properties["darkMode"]);
    }

    /// <summary>F4: every file rpg.css points at is in the theme.</summary>
    [Fact]
    public void Stylesheet_References_Exist()
    {
        var urls = CssUrl().Matches(Css()).Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(urls);
        foreach (var url in urls)
        {
            var path = Path.GetFullPath(Path.Combine(Resources, "css", url));
            Assert.True(File.Exists(path), $"rpg.css points at {url}, which is not in the theme");
            Assert.StartsWith(Path.GetFullPath(Resources), path);
        }
    }

    /// <summary>F5: no absolute or protocol-relative URL, no @import: the sign-in pages work offline and ask no other host.</summary>
    [Fact]
    public void Stylesheet_LoadsNothingFromOutside()
    {
        var css = Css();
        Assert.DoesNotContain("@import", css, StringComparison.OrdinalIgnoreCase);
        foreach (Match url in CssUrl().Matches(css))
        {
            var target = url.Groups[1].Value;
            Assert.False(target.Contains(':') || target.StartsWith("//", StringComparison.Ordinal) || target.StartsWith('/'),
                $"rpg.css loads {target} from outside the theme");
        }

        Assert.DoesNotMatch(new Regex(@"https?://|url\(\s*['""]?//", RegexOptions.IgnoreCase), css);
    }

    /// <summary>K5: the fonts ship with their licence beside them.</summary>
    [Fact]
    public void Fonts_ShipWithTheirLicence()
    {
        var fonts = Path.Combine(Resources, "fonts");
        Assert.True(File.Exists(Path.Combine(fonts, "ChakraPetch-SemiBold.ttf")));
        Assert.True(File.Exists(Path.Combine(fonts, "ChakraPetch-Bold.ttf")));
        Assert.Contains("SIL OPEN FONT LICENSE", File.ReadAllText(Path.Combine(fonts, "OFL.txt")), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>K2, K4: no copied template, no message override (the name comes from the realm).</summary>
    [Fact]
    public void Theme_IsCssOnly()
    {
        Assert.Empty(Directory.GetFiles(Theme, "*.ftl", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetDirectories(Theme, "messages", SearchOption.AllDirectories));
        Assert.Equal(["login"], Directory.GetDirectories(Theme).Select(Path.GetFileName));   // no email, account or admin theme (K1)
    }

    /// <summary>K8: compose serves the folder to Keycloak read-only.</summary>
    [Fact]
    public void Compose_MountsTheThemeReadOnly()
    {
        var compose = File.ReadAllText(Path.Combine(RepoRoot(), "infra", "docker-compose.yml"));
        Assert.Contains("- ./keycloak/themes/rpg:/opt/keycloak/themes/rpg:ro", compose);
    }

    [GeneratedRegex(@"url\(\s*['""]?([^'"")]+)['""]?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrl();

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
