using System.Text.Json;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Infrastructure;
using Rpg.Verification;
using StackExchange.Redis;

namespace Rpg.GameServerApi.Runs.Steps;

/// <summary>
/// What an applied verdict changes in Redis (spec battle-verify 3.4, run-verify 3.5; the worker's until spec economy-split E5,
/// now Runs' verdict consumer's): the run's summary, current-run pointer and floor digests, the voided battles' copies,
/// and the verdict cache. Every operation fails open: Redis is an optimisation; correctness is the guarded Postgres
/// transaction, and every key has a TTL (checked 2026-12-06: summary, current run and floors 30 min, the Submitted
/// session copy 10 s, the verdict copy 30 min, tombstones 2 min), so a skipped delete is stale for at most that long.
/// Its own connection (<see cref="VerdictRedisConnection"/>, 1 s timeouts) and a per-batch breaker: after the first Redis
/// error of a batch the rest of the batch skips the cache work, so a hung Redis costs a batch one timeout, not one per call.
/// </summary>
public sealed class VerdictCache(VerdictRedisConnection redis, ILogger<VerdictCache> logger)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private volatile bool _tripped;

    /// <summary>The verdict consumer calls this at the start of each batch: the cache is tried again.</summary>
    public void BeginBatch() => _tripped = false;

    /// <summary>True while the breaker is open (a Redis error earlier in this batch).</summary>
    public bool Tripped => _tripped;

    private bool Skip(string what)
    {
        if (_tripped)
        {
            logger.LogDebug("{What} skipped: Redis failed earlier in this batch", what);
        }

        return _tripped;
    }

    private void Trip(string what, Exception ex)
    {
        if (!_tripped)
        {
            logger.LogWarning("Redis failed ({What}: {Message}); the rest of this batch skips the cache (TTLs bound the staleness)",
                what, ex.Message);
        }

        _tripped = true;
    }

    /// <summary>
    /// The database while Redis is connected; otherwise a fast failure. Verdicts are applied one after another on the verdict
    /// consumer's thread: with Redis down, the client's 5 s timeout per call would stall it past its poll interval (the worker
    /// used 1 s timeouts for that before the move). A delete skipped over a reconnect leaves a copy until its TTL.
    /// </summary>
    private IDatabase Database() =>
        redis.Multiplexer is { IsConnected: true } multiplexer ? multiplexer.GetDatabase() : throw new NotConnectedException();

    /// <summary>
    /// After a step verdict changed a run (spec run-verify 3.5): its cached summary, current-run pointer and floor digests
    /// are stale (the wallet is Economy's since spec economy-split PR 4). Floors 0 to 40 are deleted explicitly (no key scan). Returns false on a Redis error.
    /// </summary>
    public async Task<bool> InvalidateRunAsync(Guid runId, Guid playerId, bool floors)
    {
        if (Skip("Run caches"))
        {
            return false;
        }

        try
        {
            var keys = new List<RedisKey> { RunSummaryCache.SummaryKey(runId), RunSummaryCache.CurrentKey(playerId) };
            if (floors)
            {
                keys.AddRange(Enumerable.Range(0, 40).Select(floor => (RedisKey)RunSummaryCache.FloorKey(runId, floor)));
            }

            await RunSummaryCache.DeleteAsync(Database(), keys);   // bumps the summary's counter (spec run-completion 3.2)
            return true;
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            Trip("run caches not cleared", ex);
            return false;
        }
    }

    /// <summary>
    /// After a rollback (spec run-verify 2.4): the voided battles' cached session and verdict are deleted, so
    /// <c>GET /runs/{id}/battles/{seq}</c> reads Postgres again. Returns false on a Redis error (the 30 min TTL bounds it).
    /// </summary>
    public async Task<bool> InvalidateBattlesAsync(Guid runId, IReadOnlyCollection<int> seqs)
    {
        if (seqs.Count == 0)
        {
            return true;
        }

        if (Skip("Battle caches"))
        {
            return false;
        }

        try
        {
            var database = Database();
            // Tombstones first: a reader's refill checks them, so once they are set no voided copy comes back.
            foreach (var seq in seqs)
            {
                await database.StringSetAsync(VerifyPolicy.VoidedKey(runId, seq), "1", VerifyPolicy.VoidedTtl);
            }

            await database.KeyDeleteAsync(seqs.SelectMany(seq => new RedisKey[]
                { VerifyPolicy.VerdictKey(runId, seq), VerifyPolicy.SessionKey(runId, seq) }).ToArray());
            return true;
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            Trip("battle caches not cleared", ex);
            return false;
        }
    }

    /// <summary>After the commit: the verdict cache is filled and the Submitted copy deleted. Returns false on a Redis error.</summary>
    public async Task<bool> PublishVerdictAsync(StoredBattle battle)
    {
        if (Skip("Verdict cache"))
        {
            return false;
        }

        try
        {
            var database = Database();
            var runId = Guid.Parse(battle.Session.RunId);
            await database.StringSetAsync(VerifyPolicy.VerdictKey(runId, battle.Session.RunSeq),
                JsonSerializer.Serialize(battle, RpgJson.Options), CacheTtl);
            await database.KeyDeleteAsync(VerifyPolicy.SessionKey(runId, battle.Session.RunSeq));
            return true;
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            Trip("verdict not cached", ex);
            return false;
        }
    }
}
