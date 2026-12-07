namespace Rpg.EconomyApi.Tests.Infrastructure;

/// <summary>
/// Run ids as Runs makes them (UUIDv7, spec economy-split E7), one millisecond apart, so each is greater than the one before
/// (two ids made in the same millisecond compare at random).
/// </summary>
public static class RunIds
{
    private static long _ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static Guid Next() => Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Increment(ref _ms)));
}
