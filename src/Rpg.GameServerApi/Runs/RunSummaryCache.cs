using System.Text.Json;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Infrastructure;
using Rpg.GameServerApi.Observability;
using Rpg.Verification;
using StackExchange.Redis;

namespace Rpg.GameServerApi.Runs;

/// <summary>
/// Cache-aside read model for runs (spec server-authority 3.6, scenario 4). Writers commit to Postgres and then
/// <b>delete</b> the keys (never set them, so a slow writer can't leave a stale copy); readers fill them. Any Redis
/// error is counted and treated as a miss: correctness never depends on Redis.
/// <list type="bullet">
/// <item><c>run:summary:{runId}</c>: the run's summary and owner, 30 min; filled only if <c>run:summary-gen:{runId}</c>,
/// its change counter, has not moved since the reader looked (spec run-completion 3.2).</item>
/// <item><c>run:current:{playerId}</c>: the player's Active or Verifying run id, 30 min.</item>
/// </list>
/// </summary>
public sealed class RunSummaryCache(RedisConnection redis, RpgMetrics metrics, ILogger<RunSummaryCache> logger)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);

    public static string SummaryKey(Guid runId) => $"run:summary:{runId:D}";

    public static string CurrentKey(Guid playerId) => $"run:current:{playerId:D}";

    /// <summary>Spec run-verify 3.5: a verified floor's digest and its owner, 30 min.</summary>
    public static string FloorKey(Guid runId, int floor) => $"floor:{runId:D}:{floor}";

    public async Task<(Guid PlayerId, FloorDigestResponse Digest)?> GetFloorAsync(Guid runId, int floor)
    {
        var value = await GetAsync(FloorKey(runId, floor));
        try
        {
            return value.IsNullOrEmpty
                ? null
                : JsonSerializer.Deserialize<CachedFloor>(value.ToString(), RpgJson.Options) is { } cached
                    ? (cached.PlayerId, cached.Digest)
                    : null;
        }
        catch (JsonException)
        {
            metrics.CacheError("get");   // an entry another build wrote: a miss, the next fill replaces it
            return null;
        }
    }

    public Task SetFloorAsync(Guid runId, int floor, Guid playerId, FloorDigestResponse digest) =>
        SetAsync(FloorKey(runId, floor), JsonSerializer.Serialize(new CachedFloor(playerId, digest), RpgJson.Options));

    private sealed record CachedFloor(Guid PlayerId, FloorDigestResponse Digest);

    /// <summary>
    /// Spec run-completion 3.2 (decision D, user 2026-12-12): the summary's change counter. Every write path bumps it when it
    /// deletes the summary (<see cref="InvalidateAsync"/>, <see cref="DeleteAsync"/>); a reader notes it before reading Postgres
    /// and fills the cache only if it has not moved (<see cref="SetSummaryAsync"/>), so a fill that read before a commit never
    /// lands after that commit's delete. It outlives the summary (<see cref="GenerationTtl"/>): a counter gone between a read
    /// and its fill would let a stale fill through.
    /// </summary>
    public static string GenerationKey(Guid runId) => $"run:summary-gen:{runId:D}";

    public static readonly TimeSpan GenerationTtl = TimeSpan.FromHours(2);

    private const string SummaryPrefix = "run:summary:";

    private const string GenerationPrefix = "run:summary-gen:";

    // KEYS[1] the summary, KEYS[2] its counter; ARGV[1] the counter the reader saw ("" for none), ARGV[2] the value, ARGV[3] the TTL.
    private const string FillScript = """
        local seen = redis.call('GET', KEYS[2]) or ''
        if seen == ARGV[1] then
          redis.call('SET', KEYS[1], ARGV[2], 'EX', ARGV[3])
          return 1
        end
        return 0
        """;

    /// <summary>
    /// The cached summary, if any, and the counter to fill it with on a miss (<see cref="SummaryRead.Generation"/>: null after a
    /// Redis error, then the reader does not fill).
    /// </summary>
    public async Task<SummaryRead> ReadSummaryAsync(Guid runId)
    {
        try
        {
            var values = await Database().StringGetAsync([SummaryKey(runId), GenerationKey(runId)]);
            var cached = values[0].IsNullOrEmpty ? null : JsonSerializer.Deserialize<StoredRun>(values[0].ToString(), RpgJson.Options);
            return new SummaryRead(cached, values[1].IsNull ? "" : values[1].ToString());
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("get");
            logger.LogDebug("Redis get of run {Run}'s summary failed: {Message}", runId, ex.Message);
            return new SummaryRead(null, null);
        }
    }

    /// <summary>Fills the summary only if its counter is still <paramref name="generation"/>, the one read before Postgres.</summary>
    public async Task SetSummaryAsync(StoredRun run, string? generation)
    {
        if (generation is null)
        {
            return;
        }

        var runId = Guid.Parse(run.Summary.RunId);
        try
        {
            await Database().ScriptEvaluateAsync(FillScript, [SummaryKey(runId), GenerationKey(runId)],
                [generation, JsonSerializer.Serialize(run, RpgJson.Options), (long)Ttl.TotalSeconds]);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("set");
            logger.LogDebug("Redis fill of run {Run}'s summary failed: {Message}", runId, ex.Message);
        }
    }

    /// <summary>
    /// Deletes <paramref name="keys"/> in one transaction, bumping the counter of every summary among them first (spec
    /// run-completion 3.2). The one delete for run keys: <see cref="InvalidateAsync"/> and the verdict path's cache use it.
    /// </summary>
    public static async Task DeleteAsync(IDatabase database, IReadOnlyCollection<RedisKey> keys)
    {
        var transaction = database.CreateTransaction();
        var pending = new List<Task>();
        foreach (var key in keys)
        {
            var name = key.ToString();
            if (name.StartsWith(SummaryPrefix, StringComparison.Ordinal))
            {
                RedisKey generation = GenerationPrefix + name[SummaryPrefix.Length..];
                pending.Add(transaction.StringIncrementAsync(generation));
                pending.Add(transaction.KeyExpireAsync(generation, GenerationTtl));
            }
        }

        pending.Add(transaction.KeyDeleteAsync([.. keys]));
        await transaction.ExecuteAsync();
        await Task.WhenAll(pending);
    }

    public async Task<Guid?> GetCurrentAsync(Guid playerId)
    {
        var value = await GetAsync(CurrentKey(playerId));
        return Guid.TryParse(value.ToString(), out var runId) ? runId : null;
    }

    public Task SetCurrentAsync(Guid playerId, Guid runId) => SetAsync(CurrentKey(playerId), runId.ToString("D"));

    /// <summary>The write path's delete: failures are logged and counted, never thrown.</summary>
    public async Task InvalidateAsync(params string[] keys)
    {
        try
        {
            await DeleteAsync(Database(), [.. keys.Select(key => (RedisKey)key)]);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("delete");
            logger.LogWarning("Redis delete of {Keys} failed: {Message}", string.Join(", ", keys), ex.Message);
        }
    }

    /// <summary>
    /// Battles moved to <c>battle_sessions_voided</c> outside a verdict (spec economy-split E19, the operator reject): their
    /// tombstones first (a reader's refill checks them), then their cached session and verdict. Fails open, as every write here.
    /// </summary>
    public async Task VoidBattlesAsync(Guid runId, IReadOnlyCollection<int> seqs)
    {
        if (seqs.Count == 0)
        {
            return;
        }

        try
        {
            var database = Database();
            foreach (var seq in seqs)
            {
                await database.StringSetAsync(VerifyPolicy.VoidedKey(runId, seq), "1", VerifyPolicy.VoidedTtl);
            }

            await database.KeyDeleteAsync(seqs.SelectMany(seq => new RedisKey[]
                { VerifyPolicy.VerdictKey(runId, seq), VerifyPolicy.SessionKey(runId, seq) }).ToArray());
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("delete");
            logger.LogWarning("Redis invalidation of run {Run}'s voided battles failed: {Message}", runId, ex.Message);
        }
    }

    private async Task<RedisValue> GetAsync(string key)
    {
        try
        {
            return await Database().StringGetAsync(key);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("get");
            logger.LogDebug("Redis get of {Key} failed: {Message}", key, ex.Message);
            return RedisValue.Null;
        }
    }

    private async Task SetAsync(string key, string value)
    {
        try
        {
            await Database().StringSetAsync(key, value, Ttl);
        }
        catch (Exception ex) when (RedisConnection.IsError(ex))
        {
            metrics.CacheError("set");
            logger.LogDebug("Redis set of {Key} failed: {Message}", key, ex.Message);
        }
    }

    private IDatabase Database() => redis.Database();
}

/// <summary>A summary read: the cached copy, if any, and the change counter a fill must match (null: do not fill).</summary>
public sealed record SummaryRead(StoredRun? Cached, string? Generation);
