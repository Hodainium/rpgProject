namespace Rpg.Client.Auth;

/// <summary>What went wrong signing in or keeping the player signed in (spec player-auth 2.2, 3.2, 4).</summary>
public enum AuthFailure
{
    /// <summary>The identity provider refused the stored refresh token (<c>invalid_grant</c>: revoked, expired, user disabled,
    /// password reset). The player must sign in again.</summary>
    SignInExpired,

    /// <summary>No answer, a 5xx or a timeout from the identity provider. Not signed out: retried later (F1).</summary>
    IdentityUnreachable,

    /// <summary>Another game instance held the token file's lock past the acquire timeout (F15). Treated as offline.</summary>
    StoreBusy,

    /// <summary>The player cancelled, or the provider answered <c>error=</c> on the loopback callback (F8).</summary>
    Cancelled,

    /// <summary>No callback came within the sign-in timeout (F8).</summary>
    TimedOut,

    /// <summary>Any other refusal (a bad client configuration, a nonce mismatch, an unexpected answer).</summary>
    Rejected,

    /// <summary>A sign-in during a run as another account than the run's (spec player-auth 0b): refused, nothing stored.</summary>
    WrongAccount,
}

public sealed class AuthException(AuthFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public AuthFailure Failure { get; } = failure;
}
