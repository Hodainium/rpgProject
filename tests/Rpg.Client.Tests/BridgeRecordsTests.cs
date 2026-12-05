using System.Text.Json;
using Rpg.Client.Auth;
using Rpg.Contracts.Serialization;

namespace Rpg.Client.Tests;

/// <summary>
/// Spec player-auth 3.6: the client-local sign-in records the Godot bridge exchanges with GDScript. Their JSON names are what
/// client-godot/game/server_link.gd sends and reads, so a rename here must fail a test, not a player's sign-in.
/// </summary>
public sealed class BridgeRecordsTests
{
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, RpgJson.Options);

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, RpgJson.Options)!;

    [Fact]
    public void Answers_HaveTheNamesGdscriptReads()
    {
        Assert.Equal("""{"expiresInSeconds":300,"subject":"s-1","username":"alice"}""",
            Json(new SignedInSession(300, "s-1", "alice")));
        Assert.Equal("""{"subject":"s-1","username":"alice"}""", Json(new StoredAccount("s-1", "alice")));
        Assert.Equal("""{"authorizeUrl":"https://id.test/auth"}""", Json(new AuthorizeStart("https://id.test/auth")));
    }

    /// <summary>The requests as server_link.gd builds them with WireJson.</summary>
    [Fact]
    public void Requests_ReadWhatGdscriptSends()
    {
        Assert.Equal(new OpenTokenStoreRequest("C:/users/me/app_userdata/rpgDemo/", "machine-1"),
            Read<OpenTokenStoreRequest>("""{"directory":"C:/users/me/app_userdata/rpgDemo/","machineId":"machine-1"}"""));

        var test = Read<TestAccountRequest>("""{"name":"e2e-full_run","roles":["economy-admin","ops-admin"]}""");
        Assert.Equal("e2e-full_run", test.Name);
        Assert.Equal(["economy-admin", "ops-admin"], test.Roles);

        Assert.Equal("s-1", Read<CompleteSignInRequest>("""{"expectedSubject":"s-1"}""").ExpectedSubject);
        Assert.Null(Read<CompleteSignInRequest>("""{"expectedSubject":null}""").ExpectedSubject);
    }
}
