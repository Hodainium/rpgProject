using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Rpg.Hosting.Redis;
using Testcontainers.Redis;

namespace Rpg.Hosting.Tests;

/// <summary>Spec read-optimization 3.4, 3.5 (F2, F4, F9): entries that carry their row's version, and the breaker in front of a hung Redis.</summary>
[Collection(StackCollection.Name)]
public sealed class VersionedCacheTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Entry(string Text);

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.AddYears(50).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>A connected cache of its own, with what it counted.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _counts = [];

        private Harness(string address)
        {
            Redis = new RedisConnection(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Redis"] = address }).Build(), "rpg-test");
            Breaker = new CacheBreaker(Redis, Clock);
            var meter = _services.GetRequiredService<IMeterFactory>().Create("test.cache");
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var key = $"{instrument.Name} {string.Join(" ", tags.ToArray().Select(t => t.Value))}";
                lock (_counts)
                {
                    _counts[key] = _counts.GetValueOrDefault(key) + value;
                }
            });
            _listener.Start();
            Metrics = new CacheMetrics(meter, "test");
            Cache = new VersionedCache<Entry>(Redis, Breaker, Metrics, "test", NullLogger.Instance);
        }

        public ManualClock Clock { get; } = new();
        public RedisConnection Redis { get; }
        public CacheBreaker Breaker { get; }
        public CacheMetrics Metrics { get; }
        public VersionedCache<Entry> Cache { get; }
        public string Key { get; } = $"test:{Guid.NewGuid():N}";

        /// <summary>Null when the series was never touched.</summary>
        public long? Count(string what)
        {
            lock (_counts)
            {
                return _counts.TryGetValue("rpg.cache_" + what, out var count) ? count : null;
            }
        }

        public static async Task<Harness> StartAsync(string address, Action<Harness>? before = null)
        {
            var harness = new Harness(address);
            before?.Invoke(harness);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Redis.Connected += () => connected.TrySetResult();
            await harness.Redis.StartAsync(Ct);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
            return harness;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Dispose();
            await Redis.DisposeAsync();
            await _services.DisposeAsync();
        }
    }

    [Fact]
    public async Task OlderPut_Refused_NewerAndEqualWritten_AndTheEntryHasNoTtl()
    {
        await using var h = await Harness.StartAsync(stack.RedisConnectionString);
        Assert.Null(await h.Cache.ReadAsync(h.Key));

        Assert.Equal(CachePut.Written, await h.Cache.PutAsync(h.Key, 9, new Entry("nine")));
        Assert.Equal(CachePut.Written, await h.Cache.PutAsync(h.Key, 10, new Entry("ten")));   // numbers, not text: "9" > "10"
        Assert.Equal(CachePut.Refused, await h.Cache.PutAsync(h.Key, 9, new Entry("late")));
        Assert.Equal("ten", (await h.Cache.ReadAsync(h.Key))?.Text);
        Assert.Equal(CachePut.Written, await h.Cache.PutAsync(h.Key, 10, new Entry("ten again")));

        Assert.Equal("ten again", (await h.Cache.ReadAsync(h.Key))?.Text);
        Assert.Null(await h.Redis.Database().KeyTimeToLiveAsync(h.Key));
        Assert.Equal((2L, 1L, 3L, 1L),
            (h.Count("requests test hit"), h.Count("requests test miss"), h.Count("writes test written"), h.Count("writes test refused")));
    }

    [Fact]
    public async Task ParallelPuts_InAnyOrder_LeaveTheHighestVersion()
    {
        await using var h = await Harness.StartAsync(stack.RedisConnectionString);
        var versions = Enumerable.Range(1, 100).ToArray();
        Random.Shared.Shuffle(versions);

        await Task.WhenAll(versions.Select(v => h.Cache.PutAsync(h.Key, v, new Entry($"v{v}"))));

        Assert.Equal("v100", (await h.Cache.ReadAsync(h.Key))?.Text);
        Assert.Equal(100, (int)await h.Redis.Database().HashGetAsync(h.Key, "v"));
    }

    /// <summary>F9: an entry that is no JSON, has no number for a version, or is no hash at all is an error, then replaced.</summary>
    [Fact]
    public async Task UnreadableEntry_IsReplaced()
    {
        await using var h = await Harness.StartAsync(stack.RedisConnectionString);
        var db = h.Redis.Database();
        Func<Task>[] damage =
        [
            () => db.HashSetAsync(h.Key, [new("v", 3), new("json", "{ not json")]),
            () => db.HashSetAsync(h.Key, [new("v", 3), new("json", "null")]),
            () => db.HashSetAsync(h.Key, [new("v", "three"), new("json", "{ not json")]),
            () => db.StringSetAsync(h.Key, "a string"),
        ];
        for (var i = 0; i < damage.Length; i++)
        {
            await db.KeyDeleteAsync(h.Key);
            await damage[i]();
            Assert.Null(await h.Cache.ReadAsync(h.Key));
            Assert.Equal(i + 1, h.Count("requests test error"));
            Assert.Equal(CachePut.Written, await h.Cache.PutAsync(h.Key, 3, new Entry("good")));
            Assert.Equal("good", (await h.Cache.ReadAsync(h.Key))?.Text);   // and Redis answered, so nothing was skipped
        }
    }

    /// <summary>F2: a hung Redis costs one timeout, then the calls are skipped; after 5 s one call tries again.</summary>
    [Fact]
    public async Task AHungRedis_CostsOneTimeout_ThenIsSkipped_ThenTriedAgain()
    {
        await using var container = new RedisBuilder(StackFixture.RedisImage).Build();
        await container.StartAsync(Ct);
        await using var h = await Harness.StartAsync(container.GetConnectionString());
        await h.Cache.PutAsync(h.Key, 1, new Entry("one"));

        await container.PauseAsync(Ct);
        try
        {
            Assert.Null(await h.Cache.ReadAsync(h.Key));
            var watch = Stopwatch.StartNew();
            Assert.Null(await h.Cache.ReadAsync(h.Key));
            Assert.Equal(CachePut.Error, await h.Cache.PutAsync(h.Key, 2, new Entry("two")));
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(100), $"skipped calls took {watch.Elapsed}");
            Assert.Equal((2L, 1L), (h.Count("requests test error"), h.Count("writes test error")));
        }
        finally
        {
            await container.UnpauseAsync(Ct);
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        Entry? read;
        while ((read = await h.Cache.ReadAsync(h.Key)) is null && DateTime.UtcNow < deadline)
        {
            h.Clock.Advance(CacheBreaker.OpenFor);
            await Task.Delay(200, Ct);
        }

        Assert.Equal("one", read?.Text);
    }

    [Fact]
    public async Task TheBreaker_LetsOneCallTry_AfterFiveSeconds()
    {
        await using var redis = new RedisConnection(new ConfigurationBuilder().Build(), "rpg-test");
        var clock = new ManualClock();
        var breaker = new CacheBreaker(redis, clock);
        Assert.True(breaker.TryEnter());

        breaker.Failed();
        clock.Advance(CacheBreaker.OpenFor - TimeSpan.FromMilliseconds(1));
        Assert.False(breaker.TryEnter());
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(breaker.TryEnter());
        Assert.False(breaker.TryEnter());   // the others wait for the one that tries

        breaker.Succeeded();
        Assert.True(breaker.TryEnter() && breaker.TryEnter());
    }

    /// <summary>Spec 2.4: the refill after a reconnect must not be skipped because the breaker is still open.</summary>
    [Fact]
    public async Task AConnect_ClosesTheBreaker_AtOnce()
    {
        await using var h = await Harness.StartAsync(stack.RedisConnectionString, h =>
        {
            h.Breaker.Failed();
            Assert.False(h.Breaker.TryEnter());
        });
        Assert.True(h.Breaker.TryEnter());   // the clock never moved
    }

    [Fact]
    public async Task AnUnreachableRedis_IsAnErrorAtOnce_AndEverySeriesStartsAtZero()
    {
        await using var redis = new RedisConnection(new ConfigurationBuilder().Build(), "rpg-test");
        await using var h = await Harness.StartAsync(stack.RedisConnectionString);
        h.Metrics.PrecreateSeries();
        foreach (var series in new[] { "requests test hit", "requests test miss", "requests test error", "writes test written", "writes test refused", "writes test error" })
        {
            Assert.Equal(0, h.Count(series));
        }

        var cache = new VersionedCache<Entry>(redis, h.Breaker, h.Metrics, "test", NullLogger.Instance);
        Assert.Null(await cache.ReadAsync(h.Key));
        Assert.Equal(CachePut.Error, await cache.PutAsync(h.Key, 1, new Entry("one")));
        Assert.Equal((1L, 1L), (h.Count("requests test error"), h.Count("writes test error")));
        Assert.True(h.Breaker.TryEnter());   // not connected costs nothing, so it opens nothing
    }
}
