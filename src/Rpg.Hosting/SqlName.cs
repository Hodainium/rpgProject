using System.Text.RegularExpressions;

namespace Rpg.Hosting;

/// <summary>
/// A table name a service gives shared code (an outbox, a parked-events table; spec economy-split E14), checked before it is
/// put into SQL. Never user input, but checked all the same, and quoted, so a reserved word (<c>order</c>) works too.
/// </summary>
public static partial class SqlName
{
    /// <summary>The name itself, when it is plain (lower case, digits, underscores; at most 63 characters).</summary>
    public static string Checked(string name) => Plain().IsMatch(name)
        ? name
        : throw new ArgumentException($"'{name}' is not a plain lower-case table name.", nameof(name));

    /// <summary>The checked name as a quoted SQL identifier.</summary>
    public static string Quoted(string name) => $"\"{Checked(name)}\"";

    [GeneratedRegex(@"\A[a-z_][a-z0-9_]{0,62}\z")]
    private static partial Regex Plain();
}
