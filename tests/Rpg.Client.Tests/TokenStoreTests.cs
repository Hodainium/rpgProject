using Rpg.Client.Auth;

namespace Rpg.Client.Tests;

/// <summary>Spec player-auth A5, 3.2: the encrypted token file, its lock, and refresh under the lock.</summary>
public sealed class TokenStoreTests : IDisposable
{
    private const string Machine = "machine-a";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rpg-token-store-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string FilePath => Path.Combine(_dir, TokenStore.FileName);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static TokenSet Set(string refresh) =>
        new("access-" + refresh, refresh, DateTimeOffset.UtcNow.AddMinutes(5), "sub-1", "alice");

    [Fact]
    public async Task SaveThenLoad_RoundTrips_AndTheFileHoldsNoPlainToken()
    {
        using var store = new TokenStore(_dir, Machine);
        await store.SaveAsync(new StoredToken("refresh-secret-value", "sub-1", "alice", "https://id.test/realms/rpg"), Ct);

        using var other = new TokenStore(_dir, Machine);
        Assert.Equal(new StoredToken("refresh-secret-value", "sub-1", "alice", "https://id.test/realms/rpg"), await other.LoadAsync(Ct));
        var bytes = await File.ReadAllBytesAsync(FilePath, Ct);
        Assert.Equal(TokenStore.Version, bytes[0]);
        Assert.DoesNotContain("refresh-secret-value", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.False(File.Exists(FilePath + ".tmp"));
    }

    [Fact]
    public void Encrypt_UsesAFreshNoncePerWrite()
    {
        var key = TokenStore.DeriveKey(Machine);
        var token = new StoredToken("r", "s", "u");
        Assert.NotEqual(TokenStore.Encrypt(token, key), TokenStore.Encrypt(token, key));
    }

    /// <summary>F6: a file copied to another machine (or tampered with) is no token, and is removed with a warning.</summary>
    [Fact]
    public async Task Load_OtherMachinesFile_IsNoToken_AndDeleted()
    {
        using (var store = new TokenStore(_dir, Machine))
        {
            await store.SaveAsync(new StoredToken("r", "s", "u"), Ct);
        }

        using var elsewhere = new TokenStore(_dir, "machine-b");
        var warnings = new List<string>();
        elsewhere.Warning += warnings.Add;

        Assert.Null(await elsewhere.LoadAsync(Ct));
        Assert.False(File.Exists(FilePath));
        Assert.Single(warnings);
    }

    [Fact]
    public async Task Load_TamperedByte_IsNoToken()
    {
        using var store = new TokenStore(_dir, Machine);
        await store.SaveAsync(new StoredToken("r", "s", "u"), Ct);
        var bytes = await File.ReadAllBytesAsync(FilePath, Ct);
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(FilePath, bytes, Ct);

        Assert.Null(await store.LoadAsync(Ct));
    }

    /// <summary>3.2: a file from a newer game version is left alone (an older game does not destroy it).</summary>
    [Fact]
    public async Task Load_NewerVersionFile_IsLeftInPlace()
    {
        Directory.CreateDirectory(_dir);
        var bytes = TokenStore.Encrypt(new StoredToken("r", "s", "u"), TokenStore.DeriveKey(Machine));
        bytes[0] = TokenStore.Version + 1;
        await File.WriteAllBytesAsync(FilePath, bytes, Ct);

        using var store = new TokenStore(_dir, Machine);
        Assert.Null(await store.LoadAsync(Ct));
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public async Task Clear_RemovesTheFile()
    {
        using var store = new TokenStore(_dir, Machine);
        await store.SaveAsync(new StoredToken("r", "s", "u"), Ct);
        await File.WriteAllBytesAsync(FilePath + ".tmp", File.ReadAllBytes(FilePath), Ct);   // a write that never got renamed
        await store.ClearAsync(Ct);
        Assert.False(File.Exists(FilePath));
        Assert.False(File.Exists(FilePath + ".tmp"));   // review fix 2026-12-05: no token copy left behind
        Assert.Null(await store.LoadAsync(Ct));
    }

    /// <summary>3.2: the refresh writes the rotated token before returning it.</summary>
    [Fact]
    public async Task Refresh_StoresTheRotatedToken()
    {
        using var store = new TokenStore(_dir, Machine);
        await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);

        var tokens = await store.RefreshUnderLockAsync((rt, _) => Task.FromResult(Set(rt == "rt-1" ? "rt-2" : "wrong")), Ct);

        Assert.Equal("rt-2", tokens.RefreshToken);
        using var other = new TokenStore(_dir, Machine);
        Assert.Equal("rt-2", (await other.LoadAsync(Ct))!.RefreshToken);
    }

    /// <summary>3.2: callers that ask while a refresh is in flight share it: one rotation, never a reuse.</summary>
    [Fact]
    public async Task Refresh_ConcurrentCallers_ShareOneRefresh()
    {
        using var store = new TokenStore(_dir, Machine);
        await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);
        var calls = 0;
        var release = new TaskCompletionSource();

        async Task<TokenSet> Refresh(string rt, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(ct);
            return Set("rt-2");
        }

        var first = store.RefreshUnderLockAsync(Refresh, Ct);
        var second = store.RefreshUnderLockAsync(Refresh, Ct);
        release.SetResult();

        Assert.Same((await first).RefreshToken, (await second).RefreshToken);
        Assert.Equal(1, calls);
    }

    /// <summary>3.2: a later refresh (none in flight) reads the token the last one wrote.</summary>
    [Fact]
    public async Task Refresh_Sequential_UsesTheNewestToken()
    {
        using var store = new TokenStore(_dir, Machine);
        await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);
        var seen = new List<string>();

        await store.RefreshUnderLockAsync((rt, _) => { seen.Add(rt); return Task.FromResult(Set("rt-2")); }, Ct);
        await store.RefreshUnderLockAsync((rt, _) => { seen.Add(rt); return Task.FromResult(Set("rt-3")); }, Ct);

        Assert.Equal(["rt-1", "rt-2"], seen);
    }

    /// <summary>F4: an expired sign-in removes the file; F1: an unreachable provider keeps it.</summary>
    [Theory]
    [InlineData(AuthFailure.SignInExpired, false)]
    [InlineData(AuthFailure.IdentityUnreachable, true)]
    public async Task Refresh_Failure_DeletesOnlyOnExpiry(AuthFailure failure, bool fileKept)
    {
        using var store = new TokenStore(_dir, Machine);
        await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);

        var error = await Assert.ThrowsAsync<AuthException>(() =>
            store.RefreshUnderLockAsync((_, _) => throw new AuthException(failure, "x"), Ct));

        Assert.Equal(failure, error.Failure);
        Assert.Equal(fileKept, File.Exists(FilePath));
    }

    [Fact]
    public async Task Refresh_NothingStored_IsSignInExpired()
    {
        using var store = new TokenStore(_dir, Machine);
        var error = await Assert.ThrowsAsync<AuthException>(() =>
            store.RefreshUnderLockAsync((_, _) => Task.FromResult(Set("x")), Ct));
        Assert.Equal(AuthFailure.SignInExpired, error.Failure);
    }

    /// <summary>A5: another instance holding the lock makes this one wait, then give up with StoreBusy (file untouched).</summary>
    [Fact]
    public async Task Lock_HeldByAnotherInstance_IsStoreBusy()
    {
        using var store = new TokenStore(_dir, Machine, TimeSpan.FromMilliseconds(400));
        await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);

        await using (new FileStream(Path.Combine(_dir, TokenStore.LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<AuthException>(() =>
                store.RefreshUnderLockAsync((_, _) => Task.FromResult(Set("rt-2")), Ct));
            Assert.Equal(AuthFailure.StoreBusy, error.Failure);
        }

        Assert.Equal("rt-1", (await store.LoadAsync(Ct))!.RefreshToken);
    }

    /// <summary>A5: the lock is released when its holder lets go, so a waiting instance goes on.</summary>
    [Fact]
    public async Task Lock_ReleasedWhileWaiting_Proceeds()
    {
        using var store = new TokenStore(_dir, Machine, TimeSpan.FromSeconds(10));
        await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);
        var holder = new FileStream(Path.Combine(_dir, TokenStore.LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var load = store.LoadAsync(Ct);
        await Task.Delay(300, Ct);
        Assert.False(load.IsCompleted);
        await holder.DisposeAsync();

        Assert.Equal("rt-1", (await load)!.RefreshToken);
    }

    /// <summary>A sign-in that finishes while another instance holds the lock is kept, not lost (review fix 2026-12-04).</summary>
    [Fact]
    public async Task Save_WhileLocked_KeepsTheTokenInMemory()
    {
        Directory.CreateDirectory(_dir);
        using var store = new TokenStore(_dir, Machine, TimeSpan.FromMilliseconds(300));
        await using (new FileStream(Path.Combine(_dir, TokenStore.LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);
            Assert.True(store.HasUnsavedToken);
        }

        await store.FlushAsync(Ct);
        Assert.False(store.HasUnsavedToken);
        using var other = new TokenStore(_dir, Machine);
        Assert.Equal("rt-1", (await other.LoadAsync(Ct))!.RefreshToken);
    }

    /// <summary>3.2: a failed write keeps the token in memory (still used) and writes it later.</summary>
    [Fact]
    public async Task FailedWrite_KeepsTheTokenInMemory_UntilFlush()
    {
        Directory.CreateDirectory(_dir);
        var blocker = Path.Combine(_dir, TokenStore.FileName + ".tmp");
        Directory.CreateDirectory(blocker);   // the temp file cannot be written
        using var store = new TokenStore(_dir, Machine);
        var warnings = new List<string>();
        store.Warning += warnings.Add;

        await store.SaveAsync(new StoredToken("rt-1", "sub-1", "alice"), Ct);
        Assert.True(store.HasUnsavedToken);
        Assert.Single(warnings);
        Assert.DoesNotContain("rt-1", warnings[0]);

        var refreshed = await store.RefreshUnderLockAsync((rt, _) => Task.FromResult(Set(rt == "rt-1" ? "rt-2" : "wrong")), Ct);
        Assert.Equal("rt-2", refreshed.RefreshToken);
        Assert.True(store.HasUnsavedToken);

        Directory.Delete(blocker);
        await store.FlushAsync(Ct);
        Assert.False(store.HasUnsavedToken);
        using var other = new TokenStore(_dir, Machine);
        Assert.Equal("rt-2", (await other.LoadAsync(Ct))!.RefreshToken);
    }
}
