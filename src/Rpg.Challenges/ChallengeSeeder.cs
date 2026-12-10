using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Serialization;

namespace Rpg.Challenges;

/// <summary>One rule of <c>infra/challenges/reward_rules.json</c> (spec challenges 3.4).</summary>
public sealed record SeedRewardRule(string RuleId, string Currency, int Amount);

/// <summary>
/// Spec challenges 3.9: fills an empty database from the seed files (<c>Challenges:SeedRewardRules</c>, then
/// <c>Challenges:SeedCatalog</c>, the Godot export), each only when its table is empty, so an operator's PUTs are never overwritten.
/// Retries until Postgres answers; a seed that does not validate is logged and skipped (the service still serves).
/// </summary>
public sealed class ChallengeSeeder(NpgsqlDataSource dataSource, ChallengeMigrations migrations, IOptions<ChallengeOptions> options,
    IHostEnvironment environment, TimeProvider clock, ILogger<ChallengeSeeder> logger) : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private const string SeedAuthor = "seed";

    /// <summary>Done (tests wait for it).</summary>
    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var rulesFile = Resolve(options.Value.SeedRewardRules);
        var catalogFile = Resolve(options.Value.SeedCatalog);
        if (rulesFile is null && catalogFile is null)
        {
            Done.TrySetResult();
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await migrations.EnsureMigratedAsync(stoppingToken);
                if (rulesFile is not null)
                {
                    await SeedRulesAsync(rulesFile, stoppingToken);
                }

                if (catalogFile is not null)
                {
                    await SeedCatalogAsync(catalogFile, stoppingToken);
                }

                Done.TrySetResult();
                return;
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
            {
                logger.LogWarning("Challenges not seeded ({Message}); retrying in {Interval}", ex.Message, RetryInterval);
                await Task.Delay(RetryInterval, stoppingToken);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                logger.LogError("A challenges seed file does not read ({Message}); nothing more is seeded", ex.Message);
                Done.TrySetResult();
                return;
            }
        }
    }

    private string? Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var full = Path.GetFullPath(path, environment.ContentRootPath);
        if (File.Exists(full))
        {
            return full;
        }

        logger.LogWarning("Challenges seed file {Path} is missing: not seeded", full);
        return null;
    }

    private async Task SeedRulesAsync(string file, CancellationToken ct)
    {
        var seeds = JsonSerializer.Deserialize<List<SeedRewardRule>>(await File.ReadAllTextAsync(file, ct), RpgJson.Options) ?? [];
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE challenge_reward_rules IN EXCLUSIVE MODE", connection, transaction))
        {
            await lockTable.ExecuteNonQueryAsync(ct);
        }

        await using (var any = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM challenge_reward_rules)", connection, transaction))
        {
            if (await any.ExecuteScalarAsync(ct) is true)
            {
                return;   // an operator's rules (or an earlier seed) stay
            }
        }

        var written = 0;
        foreach (var seed in seeds)
        {
            var request = new ChallengeRewardRuleRequest(seed.Currency, seed.Amount);
            if (ChallengeValidator.ValidateRule(seed.RuleId, request) is { } problem)
            {
                logger.LogWarning("Seed reward rule {Rule} skipped: {Problem}", seed.RuleId, problem);
                continue;
            }

            await ChallengeStore.InsertRuleAsync(connection, transaction, seed.RuleId, request, SeedAuthor, clock.GetUtcNow(), ct);
            written++;
        }

        await transaction.CommitAsync(ct);
        logger.LogInformation("Seeded {Count} challenge reward rule(s)", written);
    }

    private async Task SeedCatalogAsync(string file, CancellationToken ct)
    {
        var request = JsonSerializer.Deserialize<ChallengeCatalogRequest>(await File.ReadAllTextAsync(file, ct), RpgJson.Options);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE challenge_catalogs IN EXCLUSIVE MODE", connection, transaction))
        {
            await lockTable.ExecuteNonQueryAsync(ct);
        }

        await using (var any = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM challenge_catalogs)", connection, transaction))
        {
            if (await any.ExecuteScalarAsync(ct) is true)
            {
                return;
            }
        }

        var rules = (await ChallengeStore.RewardRulesAsync(connection, transaction, ct)).Keys.ToHashSet(StringComparer.Ordinal);
        if (ChallengeValidator.Validate(request, rules, options.Value.WeeklyPartySize) is { } problem)
        {
            logger.LogError("The seed catalog {File} is invalid, not seeded: {Problem}", file, problem);
            return;
        }

        var written = await ChallengeStore.InsertCatalogAsync(connection, transaction, request!, SeedAuthor, clock.GetUtcNow(), ct);
        await transaction.CommitAsync(ct);
        logger.LogInformation("Seeded challenge catalog version {Version} ({Entries} entries)", written.Version, written.Entries);
    }
}
