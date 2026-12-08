using Npgsql;
using Rpg.Hosting.Migrations;

namespace Rpg.GameServerApi.Migrations;

/// <summary>
/// The Runs database's migrations: the embedded <c>Migrations/NNNN_name.sql</c> files (spec server-authority 3.4), applied by
/// the shared <see cref="EmbeddedMigrationRunner"/>.
/// </summary>
public sealed class MigrationRunner(NpgsqlDataSource dataSource, ILogger<MigrationRunner> logger)
    : EmbeddedMigrationRunner(dataSource, Scripts, LockKey, logger)
{
    /// <summary>Any constant shared by every instance; "rpg-migr" in ASCII.</summary>
    internal const long LockKey = 0x7270672D6D696772;

    /// <summary>The embedded migration scripts as (name, sql), sorted by name.</summary>
    public static IReadOnlyList<(string Name, string Sql)> Scripts { get; } =
        LoadScripts(typeof(MigrationRunner).Assembly, "Rpg.GameServerApi.Migrations.");
}
