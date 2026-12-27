namespace Rpg.Hosting.Redis;

/// <summary>
/// Spec read-optimization 3.5: after a cache call that found Redis unavailable, the next ones are skipped for 5 s, so a hung Redis
/// costs a service one timeout per 5 s and not one per request. When the time is up ONE call tries Redis again, and its answer
/// closes the breaker; a (re)connect closes it at once, so the refill that follows is not skipped. One per
/// <see cref="RedisConnection"/>; the gateway's rate limiter and presence do not use it.
/// </summary>
public sealed class CacheBreaker
{
    public static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock;
    private long _openUntil;   // 0: closed; else the UTC ticks at which one call may try again

    /// <summary>Make it before anything else that listens to <see cref="RedisConnection.Connected"/> and then uses the cache.</summary>
    public CacheBreaker(RedisConnection redis, TimeProvider clock)
    {
        _clock = clock;
        redis.Connected += Succeeded;
    }

    /// <summary>False: skip Redis, count an error. True: call it, then report <see cref="Succeeded"/> or <see cref="Failed"/>.</summary>
    public bool TryEnter()
    {
        var until = Volatile.Read(ref _openUntil);
        if (until == 0)
        {
            return true;
        }

        var now = _clock.GetUtcNow().UtcTicks;
        // The winner of the exchange is the one call that tries; the others wait for its answer (or another 5 s).
        return now >= until && Interlocked.CompareExchange(ref _openUntil, now + OpenFor.Ticks, until) == until;
    }

    public void Succeeded() => Volatile.Write(ref _openUntil, 0);

    public void Failed() => Volatile.Write(ref _openUntil, _clock.GetUtcNow().UtcTicks + OpenFor.Ticks);
}
