using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rpg.Client.Auth;

/// <summary>What the token file holds: the refresh token, who it belongs to (for display and the local save's owner) and the
/// issuer that gave it (the token is only ever sent back to that issuer; security review 2026-12-05).</summary>
public sealed record StoredToken(string RefreshToken, string Subject, string Username, string Issuer = "");

/// <summary>
/// The stored refresh token (spec player-auth A5, 3.2): <c>auth.dat</c> in the given directory, encrypted, every access
/// under an exclusive OS lock on <c>auth.lock</c> so two game instances never refresh the same token.
/// <list type="bullet">
/// <item>In-process first: one gate in front of the file lock. A refresh asked for while one is in flight reuses that
/// refresh's result instead of refreshing again with the newly rotated token.</item>
/// <item>The lock is <see cref="FileShare.None"/> on <c>auth.lock</c>: the OS releases it when the process dies, so there is no
/// stale lock. Acquiring it gives up after the lock timeout (15 s) with <see cref="AuthFailure.StoreBusy"/>.</item>
/// <item>A refresh reads the file after taking the lock (another instance may have refreshed), refreshes, writes the new token
/// (temp file, then rename over <c>auth.dat</c>) and only then returns it.</item>
/// <item>File format: version byte (1), a fresh random 12-byte nonce per write, AES-GCM ciphertext, 16-byte tag; the version
/// byte is the associated data; the key is HKDF-SHA256 over the machine id. A file that does not decrypt is no stored token
/// (deleted); a higher version byte is left in place.</item>
/// <item>A failed write keeps the token in memory (it is still used) and is retried at the next access and by <see cref="FlushAsync"/>.</item>
/// </list>
/// </summary>
public sealed class TokenStore : IDisposable
{
    public const byte Version = 1;
    public const string FileName = "auth.dat";
    public const string LockName = "auth.lock";
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(15);
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Salt = "rpg-auth-salt-v1"u8.ToArray();
    private static readonly byte[] Info = "rpg auth.dat v1"u8.ToArray();

    private readonly string _directory;
    private readonly string _file;
    private readonly string _lockFile;
    private readonly byte[] _key;
    private readonly TimeSpan _lockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _sync = new();
    private Task<TokenSet>? _inflight;
    private StoredToken? _unsaved;

    public TokenStore(string directory, string machineId, TimeSpan? lockTimeout = null)
    {
        _directory = directory;
        _file = Path.Combine(directory, FileName);
        _lockFile = Path.Combine(directory, LockName);
        _key = DeriveKey(machineId);
        _lockTimeout = lockTimeout ?? DefaultLockTimeout;
    }

    /// <summary>Raised (with a message, never a token) when the file could not be written or was dropped as unreadable.</summary>
    public event Action<string>? Warning;

    /// <summary>True while a token is only in memory because writing it failed.</summary>
    public bool HasUnsavedToken
    {
        get
        {
            lock (_sync)
            {
                return _unsaved is not null;
            }
        }
    }

    public static byte[] DeriveKey(string machineId) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(machineId), 32, Salt, Info);

    /// <summary>The stored token, or null (none, or a file that does not decrypt).</summary>
    public Task<StoredToken?> LoadAsync(CancellationToken ct = default) => LockedAsync(() =>
    {
        TryWriteUnsaved();
        return Current();
    }, ct);

    /// <summary>Stores a token after a sign-in. A failed write, or a lock held too long by another instance, keeps it in
    /// memory (it is used, and written at the next access or <see cref="FlushAsync"/>); it does not throw for either.</summary>
    public async Task SaveAsync(StoredToken token, CancellationToken ct = default)
    {
        try
        {
            await LockedAsync(() =>
            {
                WriteOrKeep(token);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (AuthException e) when (e.Failure == AuthFailure.StoreBusy)
        {
            lock (_sync)
            {
                _unsaved = token;
            }

            Warning?.Invoke("The sign-in file is busy; the sign-in is kept for this session and saved later.");
        }
    }

    /// <summary>Sign out: forgets the token, in memory and on disk.</summary>
    public Task ClearAsync(CancellationToken ct = default) => LockedAsync(() =>
    {
        lock (_sync)
        {
            _unsaved = null;
        }

        try
        {
            File.Delete(_file);   // sign-out must not leave a usable token behind: a failure is reported, not a warning
            File.Delete(_file + ".tmp");   // nor a write that never made it over the file (review fix 2026-12-05)
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AuthException(AuthFailure.StoreBusy, "The sign-in file could not be removed.", ex);
        }

        return true;
    }, ct);

    /// <summary>Writes a token kept in memory after a failed save (the next refresh and quitting the game call it).</summary>
    public Task FlushAsync(CancellationToken ct = default) => LockedAsync(() =>
    {
        TryWriteUnsaved();
        return true;
    }, ct);

    /// <summary>
    /// Refreshes the stored token under the lock and stores the new one before returning it. A refresh asked for while one is
    /// in flight in this process gets that refresh's result. <see cref="AuthFailure.SignInExpired"/> (also: no stored token)
    /// deletes the file; <see cref="AuthFailure.StoreBusy"/> and <see cref="AuthFailure.IdentityUnreachable"/> keep it.
    /// </summary>
    public Task<TokenSet> RefreshUnderLockAsync(Func<string, CancellationToken, Task<TokenSet>> refresh,
        CancellationToken ct = default)
    {
        lock (_sync)
        {
            if (_inflight is { IsCompleted: false } running)
            {
                return running;
            }

            _inflight = RefreshCoreAsync(refresh, ct);
            return _inflight;
        }
    }

    public void Dispose() => _gate.Dispose();

    private async Task<TokenSet> RefreshCoreAsync(Func<string, CancellationToken, Task<TokenSet>> refresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var fileLock = await AcquireFileLockAsync(ct).ConfigureAwait(false);
            var current = Current()
                ?? throw new AuthException(AuthFailure.SignInExpired, "There is no stored sign-in.");
            TokenSet tokens;
            try
            {
                tokens = await refresh(current.RefreshToken, ct).ConfigureAwait(false);
            }
            catch (AuthException e) when (e.Failure == AuthFailure.SignInExpired)
            {
                lock (_sync)
                {
                    _unsaved = null;
                }

                Delete();
                throw;
            }

            WriteOrKeep(new StoredToken(tokens.RefreshToken.Length > 0 ? tokens.RefreshToken : current.RefreshToken,
                tokens.Subject.Length > 0 ? tokens.Subject : current.Subject,
                tokens.Username.Length > 0 ? tokens.Username : current.Username, current.Issuer));
            return tokens;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<T> LockedAsync<T>(Func<T> body, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var fileLock = await AcquireFileLockAsync(ct).ConfigureAwait(false);
            return body();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<FileStream> AcquireFileLockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_directory);
        var deadline = DateTime.UtcNow + _lockTimeout;
        while (true)
        {
            try
            {
                return new FileStream(_lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new AuthException(AuthFailure.StoreBusy, "Another game instance is using the sign-in file.", ex);
            }
        }
    }

    /// <summary>The newest token: one kept in memory after a failed write wins over the file.</summary>
    private StoredToken? Current()
    {
        lock (_sync)
        {
            if (_unsaved is not null)
            {
                return _unsaved;
            }
        }

        return ReadFile();
    }

    private void TryWriteUnsaved()
    {
        StoredToken? pending;
        lock (_sync)
        {
            pending = _unsaved;
        }

        if (pending is not null)
        {
            WriteOrKeep(pending);
        }
    }

    private void WriteOrKeep(StoredToken token)
    {
        try
        {
            var temp = _file + ".tmp";
            File.WriteAllBytes(temp, Encrypt(token, _key));
            File.Move(temp, _file, overwrite: true);
            lock (_sync)
            {
                _unsaved = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_sync)
            {
                _unsaved = token;
            }

            try
            {
                File.Delete(_file + ".tmp");   // the token is kept in memory: no stray copy on disk (review fix 2026-12-05)
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // best effort; ClearAsync removes it too
            }

            Warning?.Invoke($"The sign-in could not be saved ({ex.GetType().Name}); it is kept for this session and saved later.");
        }
    }

    private StoredToken? ReadFile()
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(_file);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held by another program (a scanner) or no access: not "signed out", so keep it and say busy.
            throw new AuthException(AuthFailure.StoreBusy, "The sign-in file cannot be read right now.", ex);
        }

        var result = Decrypt(bytes, _key);
        if (result.Token is null && !result.Newer)
        {
            Delete();
            Warning?.Invoke("The stored sign-in could not be read and was removed.");
        }

        return result.Token;
    }

    /// <summary>Removes the token file; a failure is a warning (the token is no longer used either way).</summary>
    private void Delete()
    {
        try
        {
            File.Delete(_file);
            File.Delete(_file + ".tmp");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warning?.Invoke($"The sign-in file could not be removed ({ex.GetType().Name}).");
        }
    }

    /// <summary>The file's bytes for a token (public for the format tests).</summary>
    public static byte[] Encrypt(StoredToken token, byte[] key)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new FilePayload(token.RefreshToken, token.Subject, token.Username, token.Issuer));
        var output = new byte[1 + NonceSize + plain.Length + TagSize];
        output[0] = Version;
        var nonce = output.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(1 + NonceSize, plain.Length), output.AsSpan(1 + NonceSize + plain.Length, TagSize),
            output.AsSpan(0, 1));
        return output;
    }

    /// <summary>The token in a file's bytes, or none; <c>Newer</c> when the version byte is above <see cref="Version"/>.</summary>
    public static (StoredToken? Token, bool Newer) Decrypt(byte[] bytes, byte[] key)
    {
        if (bytes.Length < 1 + NonceSize + TagSize)
        {
            return (null, false);
        }

        if (bytes[0] > Version)
        {
            return (null, true);
        }

        if (bytes[0] != Version)
        {
            return (null, false);
        }

        var cipherLength = bytes.Length - 1 - NonceSize - TagSize;
        var plain = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(bytes.AsSpan(1, NonceSize), bytes.AsSpan(1 + NonceSize, cipherLength),
                bytes.AsSpan(1 + NonceSize + cipherLength, TagSize), plain, bytes.AsSpan(0, 1));
            var payload = JsonSerializer.Deserialize<FilePayload>(plain);
            return payload is { RefreshToken.Length: > 0 }
                ? (new StoredToken(payload.RefreshToken, payload.Subject ?? "", payload.Username ?? "", payload.Issuer ?? ""), false)
                : (null, false);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return (null, false);
        }
    }

    private sealed record FilePayload(string RefreshToken, string? Subject, string? Username, string? Issuer);
}
