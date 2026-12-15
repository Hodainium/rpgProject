using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Serialization;
using Rpg.Economy;
using Rpg.Economy.Cards;
using Rpg.Hosting.Outbox;

namespace Rpg.EconomyApi;

/// <summary>
/// Whether the card seeder has finished its first pass. Until then the run-start call answers 503 1501 (with a Retry-After): a run
/// started before the catalog exists would hold no card pool and skip the character check for good. With no catalog or seed file
/// configured there is nothing to wait for.
/// </summary>
public sealed class CardSeedState
{
    private volatile bool _ready;

    public bool Ready => _ready;

    public void MarkReady() => _ready = true;
}

/// <summary>
/// Seeds the catalog and the placeholder economy once the schema exists (spec card-collection 2.1). A file that would take a core
/// card away, or a configured file that is missing or unreadable, is a startup failure, not a retry: the host stops.
/// </summary>
public sealed class CardSeeder(CardStore store, EconomyMigrations migrations, IOptions<CardOptions> options,
    IOptions<EconomyOptions> economy, CatalogCache cache, TimeProvider clock, IHostEnvironment environment,
    CardSeedState state, ILogger<CardSeeder> logger) : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.CatalogFile) && string.IsNullOrWhiteSpace(options.Value.SeedFile))
        {
            state.MarkReady();
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await migrations.EnsureMigratedAsync(stoppingToken);
                await SeedAsync(stoppingToken);
                state.MarkReady();
                return;
            }
            // A configured file that is missing or unreadable is a startup failure, as a bad one is: retrying cannot fix it,
            // and the run start would answer 503 for good (review, 4a). Only the database is waited for.
            catch (Exception ex) when (ex is not (OperationCanceledException or CatalogDemotionException or ArgumentException
                                           or JsonException or FileNotFoundException or DirectoryNotFoundException
                                           or UnauthorizedAccessException))
            {
                logger.LogWarning("Card catalog not seeded ({Message}); retrying in {Interval}", ex.Message, RetryInterval);
                await Task.Delay(RetryInterval, stoppingToken);
            }
        }
    }

    public async Task SeedAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (Resolve(options.Value.CatalogFile) is { } catalogPath)
        {
            var file = JsonSerializer.Deserialize<CardCatalogFile>(await File.ReadAllTextAsync(catalogPath, ct), RpgJson.Options)
                       ?? throw new JsonException("The card catalog file is empty.");
            var (version, changed) = await store.SeedCatalogAsync(file, now, ct);
            logger.LogInformation("Card catalog version {Version} ({State})", version, changed ? "seeded" : "unchanged");
            await cache.InvalidateAsync(CatalogCache.CardsKey, CatalogCache.PacksKey);
        }

        if (Resolve(options.Value.SeedFile) is { } seedPath)
        {
            var seed = JsonSerializer.Deserialize<CardEconomySeed>(await File.ReadAllTextAsync(seedPath, ct), RpgJson.Options)
                       ?? throw new JsonException("The card economy seed file is empty.");
            var (rates, packs, skipped) = await store.SeedEconomyAsync(seed, economy.Value.MaxPackPrice, economy.Value.MaxCardCost, now, ct);
            logger.LogInformation("Seeded {Rates} card rates and {Packs} pack types", rates, packs);
            if (skipped > 0)
            {
                logger.LogWarning("{Skipped} seed rates or pack types were invalid or name sets with no cards; seed the catalog first", skipped);
            }

            await cache.InvalidateAsync(CatalogCache.CardsKey, CatalogCache.PacksKey);
        }
    }

    private string? Resolve(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path, environment.ContentRootPath);
}

/// <summary>Applies <see cref="EconomyOptions.SeedRules"/> once the schema exists. An admin's version is never overwritten (F9).</summary>
public sealed class RewardRuleSeeder(NpgsqlDataSource dataSource, EconomyMigrations migrations, IOptions<EconomyOptions> options,
    TimeProvider clock, ILogger<RewardRuleSeeder> logger) : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.SeedRules.Length == 0)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await migrations.EnsureMigratedAsync(stoppingToken);
                var now = clock.GetUtcNow();
                foreach (var bad in options.Value.SeedRules.Where(r =>
                    RewardRules.Validate(r, options.Value.MaxRewardAmount, now) is not null || r.Amount == 0))
                {
                    logger.LogWarning("Seed reward rule skipped as invalid: {Id} {Currency} {Amount}",
                        bad.ChallengeId, bad.Currency, bad.Amount);
                }

                var created = await RewardRules.SeedAsync(dataSource, options.Value.SeedRules,
                    options.Value.MaxRewardAmount, now, stoppingToken);
                logger.LogInformation("Seeded {Count} reward rules", created);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Reward rules not seeded ({Message}); retrying in {Interval}", ex.Message, RetryInterval);
                await Task.Delay(RetryInterval, stoppingToken);
            }
        }
    }
}

/// <summary>
/// Spec pack-shop 2.5: pays a player back for unopened packs of a type retired with a refund, when the player opens the Open packs
/// page. Idempotent: the store pays under the account lock with unique ledger keys, so two calls at once pay once.
/// </summary>
public sealed class PackRefunds(CardStore store, EconomyMigrations migrations, WalletCache wallets, EconomyMetrics metrics,
    TimeProvider clock, ILogger<PackRefunds> logger)
{
    public async Task<PackRefundPass> RefundAsync(Guid playerId, long session, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var pass = await store.RefundPlayerPacksAsync(playerId, session, clock.GetUtcNow(), ct);
        foreach (var failure in pass.Failed)
        {
            metrics.PackRefundFailed(failure.PackId, "error");
            logger.LogWarning("Refund of '{Pack}' packs to {Player} failed, tried again on the next Open packs visit: {Error}", failure.PackId,
                failure.PlayerId, failure.Error);
        }

        foreach (var held in pass.Held)
        {
            metrics.PackRefundFailed(held.PackId, "held");
            logger.LogError("Refund of {Count} '{Pack}' pack(s) to {Player} held for a support check: no buy row prices them " +
                "(look at pack_ledger; set pack_inventory.refund_held_version back to NULL once settled)", held.Count, held.PackId, held.PlayerId);
        }

        foreach (var refund in pass.Paid)
        {
            metrics.PacksRefunded(refund.PackId, refund.Count, refund.Gems);
            logger.LogInformation("Refunded {Count} '{Pack}' pack(s) to {Player}: {Gems} gems", refund.Count, refund.PackId,
                refund.PlayerId, refund.Gems);
        }

        if (pass.Paid.Count > 0 || pass.Held.Count > 0)   // a hold raises the account version too (spec account-session 2.4)
        {
            await wallets.InvalidateAsync(playerId);
        }

        return pass;
    }
}

/// <summary>
/// Recomputes rpg_cards_owned, rpg_packs_owned, rpg_economy_run_locks, the parked run facts and grants, the gems held in gifts and the outbox gauges
/// (<c>rpg_outbox_*</c>, spec economy-split F27) from Postgres every <c>Monitors:Interval</c>.
/// </summary>
public sealed class EconomyMonitor(NpgsqlDataSource dataSource, EconomyMigrations migrations, EconomyMetrics metrics,
    OutboxStore outbox, IOptions<MonitorOptions> options, TimeProvider clock, ILogger<EconomyMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.Interval);
        do
        {
            try
            {
                await migrations.EnsureMigratedAsync(stoppingToken);
                await using var command = dataSource.CreateCommand(
                    """
                    SELECT (SELECT count(*) FROM card_holdings),
                           (SELECT COALESCE(sum(count), 0)::bigint FROM pack_inventory),
                           (SELECT count(*) FROM run_locks WHERE ended_at IS NULL),
                           (SELECT count(*) FROM economy_parked_events),
                           (SELECT COALESCE(sum(gems), 0)::bigint FROM gifts WHERE claimed_at IS NULL AND expired_at IS NULL),
                           (SELECT count(*) FROM economy_grant_parked_events)
                    """);
                await using var reader = await command.ExecuteReaderAsync(stoppingToken);
                await reader.ReadAsync(stoppingToken);
                metrics.SetCardsOwned(reader.GetInt64(0));
                metrics.SetPacksOwned(reader.GetInt64(1));
                metrics.SetRunLocks(reader.GetInt64(2));
                metrics.RunFacts.SetParked(reader.GetInt64(3));
                metrics.SetGiftsHeldGems(reader.GetInt64(4));   // spec player-inbox 5
                metrics.Grants.SetParked(reader.GetInt64(5));   // spec challenges 5: rpg_economy_grants_parked
                await reader.CloseAsync();
                // Spec economy-split F27: the economy facts waiting in the outbox (the relay or Kafka down: balances already right).
                var stats = (await outbox.StatsAsync(clock.GetUtcNow(), stoppingToken))
                    .FirstOrDefault(x => x.Destination == OutboxDestination.Kafka);
                metrics.SetOutbox(stats?.Pending ?? 0, stats?.OldestAge ?? 0, stats?.DeadLettered ?? 0);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug("Economy gauges not counted: {Message}", ex.Message);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
