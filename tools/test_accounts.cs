#:project ../src/Rpg.Client.Testing/Rpg.Client.Testing.csproj
#:project ../src/Rpg.Client/Rpg.Client.csproj
#:property PublishAot=false

// Spec player-auth 6.4: creates (or refreshes) test-realm accounts before a timed load pass, so the bots' first call only
// signs in and the measured window never includes the Keycloak admin calls that create users.
//   dotnet run tools/test_accounts.cs -- <api url> <name> [<name> ...]
// The realm comes from the API's GET /api/v1/auth/config (the test realm in Development). Names must fit the realm's
// username rule (3-20 letters, digits, '.', '_', '-'), so the report finds the players by name; others are refused here.
using Rpg.Client;
using Rpg.Client.Testing;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: dotnet run tools/test_accounts.cs -- <api url> <name> [<name> ...]");
    return 2;
}

Environment.SetEnvironmentVariable(TestAccounts.AccountsReadyVariable, null);   // this is the step that makes them
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
var config = await new GameServerClient(new HttpClient { BaseAddress = new Uri(args[0]) }, "").GetAuthConfigAsync();
var accounts = new TestAccounts(http, config.Issuer);
foreach (var name in args.Skip(1))
{
    if (TestAccounts.UsernameFor(name) != name.ToLowerInvariant())
    {
        Console.Error.WriteLine($"test_accounts: '{name}' does not fit the realm's username rule (3-20 letters, digits, . _ -)");
        return 2;
    }

    await accounts.SignInAsync(name);
}

Console.WriteLine($"test_accounts: {args.Length - 1} account(s) ready in {config.Issuer}");
return 0;
