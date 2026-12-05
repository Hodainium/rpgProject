namespace Rpg.Client.Auth;

// Client-local shapes of the game's sign-in calls (spec player-auth 3.6): what the Godot bridge (client-godot/net/ServerBridge.cs)
// and its scripts exchange as JSON (RpgJson on the C# side, WireJson on the GDScript side). They never travel to the server,
// so they live here and not in Rpg.Contracts (the wire); BridgeRecordsTests pins their JSON names, which server_link.gd reads.

/// <summary>Opens the token store: the globalized <c>user://</c> directory and the machine id the file key derives from.</summary>
public sealed record OpenTokenStoreRequest(string Directory, string MachineId);

/// <summary>Debug builds: sign in the test realm's account <paramref name="Name"/> with exactly these realm roles.</summary>
public sealed record TestAccountRequest(string Name, IReadOnlyList<string> Roles);

/// <summary>Finishes a browser sign-in. <paramref name="ExpectedSubject"/>: a run in progress belongs to that account, so another
/// account's sign-in is refused (<see cref="AuthFailure.WrongAccount"/>) and nothing is stored; null accepts any account.</summary>
public sealed record CompleteSignInRequest(string? ExpectedSubject);

/// <summary>The sign-in page to open in the system browser.</summary>
public sealed record AuthorizeStart(string AuthorizeUrl);

/// <summary>Who the stored sign-in belongs to.</summary>
public sealed record StoredAccount(string Subject, string Username);

/// <summary>A signed-in answer: seconds the access token has left (counted on the game's monotonic clock), and who it is.
/// The tokens themselves stay in C#.</summary>
public sealed record SignedInSession(double ExpiresInSeconds, string Subject, string Username);
