using Npgsql;
using Rpg.Contracts.Cards;
using Rpg.Economy.Cards;
using Rpg.Hosting.Redis;

namespace Rpg.EconomyApi;

/// <summary>
/// The two answers every player shares, the card catalog and the packs on sale (spec read-optimization 2.4), kept in Economy's own
/// Redis without a TTL. A publish overwrites the entries and never empties them; while an entry is missing or Redis is away, one
/// Postgres read per process answers everyone waiting. Nothing would replace a wrong entry later, so every write that may have
/// failed is repeated from Postgres' current state: every 5 s until it succeeds, and on every (re)connect. Keys are scoped by the
/// database they cache. Decisions (a purchase, a craft) never read this.
/// </summary>
public sealed class Catalogs : BackgroundService
{
    /// <summary>The metrics' <c>cache</c> labels.</summary>
    public const string CardsCache = "card_catalog";
    public const string PacksCache = "pack_catalog";

    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    /// <summary>Publishes can overtake a fill this often before it is left to the retry.</summary>
    private const int MaxAttempts = 5;

    private readonly CardStore _store;
    private readonly EconomyMigrations _migrations;
    private readonly RedisConnection _redis;
    private readonly ILogger<Catalogs> _logger;
    private readonly VersionedCache<CatalogResponse> _cards;
    private readonly VersionedCache<PackListResponse> _packs;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stopping = new();   // never disposed: a late caller only finds it cancelled
    private readonly Lock _gate = new();
    private Task<CatalogSnapshot>? _fill;    // the newest shared fill, running or finished
    private long _fillsDone;
    private volatile bool _pending;

    /// <param name="breaker">Made before this class listens to the connection, so a reconnect closes it before the refill.</param>
    public Catalogs(CardStore store, EconomyMigrations migrations, NpgsqlDataSource dataSource, RedisConnection redis, CacheBreaker breaker,
        EconomyMetrics metrics, ILogger<Catalogs> logger)
    {
        (_store, _migrations, _redis, _logger) = (store, migrations, redis, logger);
        _cards = new VersionedCache<CatalogResponse>(redis, breaker, metrics.Cache, CardsCache, logger);
        _packs = new VersionedCache<PackListResponse>(redis, breaker, metrics.Cache, PacksCache, logger);
        var scope = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Database ?? "";
        (CardsKey, PacksKey) = ($"economy:catalog:v2:cards:{scope}", $"economy:catalog:v2:packs:{scope}");
        redis.Connected += () =>
        {
            _pending = true;
            _wake.Release();
        };
    }

    public string CardsKey { get; }

    public string PacksKey { get; }

    /// <summary>Shared Postgres reads finished since the start (the tests count them).</summary>
    internal long Fills => Interlocked.Read(ref _fillsDone);

    public Task<CatalogResponse> CardsAsync(CancellationToken ct) => ReadAsync(_cards, CardsKey, s => s.Cards, ct);

    public Task<PackListResponse> PacksAsync(CancellationToken ct) => ReadAsync(_packs, PacksKey, s => s.Packs, ct);

    /// <summary>
    /// Runs a catalog, rate or pack type write and puts its result in Redis. The write is committed when it returns, so what comes
    /// after never fails the caller and does not stop when the caller goes away. If the write throws it may still have
    /// committed: the entries are then checked by the retry.
    /// </summary>
    public async Task<CardResult<T>> PublishAsync<T>(Func<Task<CardResult<T>>> write) where T : class
    {
        CardResult<T> result;
        try
        {
            result = await write();
        }
        catch
        {
            _pending = true;
            throw;
        }

        if (result.Problem is null)
        {
            await RefreshAsync();
        }

        return result;
    }

    /// <summary>Overwrites both entries with Postgres' state now. False: not certainly done, and the retry has taken over.</summary>
    public async Task<bool> RefreshAsync()
    {
        try
        {
            var stored = (await FillAsync(_stopping.Token)).Stored;
            if (!stored && _redis.DatabaseIfConnected is not null)   // away: its reconnect writes them, and the health check says it
            {
                _logger.LogWarning("The catalogs were not certainly written to Redis; retrying in {Interval}", RetryInterval);
            }

            return stored;
        }
        catch (Exception ex)
        {
            _pending = true;
            _logger.LogWarning("The catalogs were not written to Redis ({Message}); retrying in {Interval}", ex.Message, RetryInterval);
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var stop = stoppingToken.Register(_stopping.Cancel);
        while (true)
        {
            // Woken by a (re)connect, otherwise every 5 s for what a failed write left behind. A Redis that is away costs no
            // Postgres read: its reconnect wakes this.
            await _wake.WaitAsync(RetryInterval, stoppingToken);
            if (_pending && _redis.DatabaseIfConnected is not null)
            {
                _pending = false;
                await RefreshAsync();
            }
        }
    }

    private async Task<T> ReadAsync<T>(VersionedCache<T> cache, string key, Func<CatalogSnapshot, T> part, CancellationToken ct)
        where T : class
    {
        var before = Interlocked.Read(ref _fillsDone);
        return await cache.ReadAsync(key) ?? part(await SharedFillAsync(before).WaitAsync(ct));
    }

    /// <summary>The fill in progress, or the one that finished since the caller looked in Redis, or a new one.</summary>
    private Task<CatalogSnapshot> SharedFillAsync(long before)
    {
        lock (_gate)
        {
            if (_fill is { } fill && (!fill.IsCompleted || (fill.IsCompletedSuccessfully && _fillsDone > before)))
            {
                return fill;
            }

            // Not the caller's token: whoever started it may go away while others wait.
            return _fill = Task.Run(async () =>
            {
                var snapshot = (await FillAsync(_stopping.Token)).Snapshot;
                Interlocked.Increment(ref _fillsDone);
                return snapshot;
            });
        }
    }

    /// <summary>
    /// Reads both catalogs in one snapshot, writes both, then asks Postgres whether that revision is still the newest. Without the
    /// question, a slow fill could put an old catalog into a Redis flushed just after a publish wrote the new one, for good.
    /// </summary>
    private async Task<(CatalogSnapshot Snapshot, bool Stored)> FillAsync(CancellationToken ct)
    {
        await _migrations.EnsureMigratedAsync(ct);
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await _store.ReadCatalogsAsync(ct);
            var cards = await _cards.PutAsync(CardsKey, snapshot.Revision, snapshot.Cards);
            var packs = await _packs.PutAsync(PacksKey, snapshot.Revision, snapshot.Packs);
            // An error may still have been written (a timeout), so it is asked about like a success, and repeated later.
            var stored = cards != CachePut.Error && packs != CachePut.Error;
            try
            {
                if (await _store.CatalogRevisionAsync(ct) == snapshot.Revision)
                {
                    if (cards != CachePut.Refused && packs != CachePut.Refused)
                    {
                        if (!stored)
                        {
                            _pending = true;
                        }

                        return (snapshot, stored);
                    }

                    // F8: a copy is written after its revision committed, so one newer than Postgres is of another history: the
                    // database was restored or recreated. Postgres is right. Filled again below, in case a publish came in between.
                    _logger.LogWarning("Redis held newer catalogs than Postgres' revision {Revision} (a restored or recreated database): " +
                        "overwriting them", snapshot.Revision);
                    await _cards.PutAsync(CardsKey, snapshot.Revision, snapshot.Cards, evenIfNewer: true);
                    await _packs.PutAsync(PacksKey, snapshot.Revision, snapshot.Packs, evenIfNewer: true);
                }
            }
            catch (Exception ex) when (ex is NpgsqlException)
            {
                _logger.LogDebug("The catalog revision was not checked: {Message}", ex.Message);
                attempt = MaxAttempts;   // the snapshot is good to serve
            }

            _pending = true;   // what was just written may be old: if the next attempt fails too, the retry puts it right
            if (attempt >= MaxAttempts)
            {
                return (snapshot, false);
            }
        }
    }
}
