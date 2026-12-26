using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Serialization;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Auth;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split PR 4b: the Development-only admin gem grant (roadmap: the e2e scenarios that test packs get their gems
/// without beating a boss), and the wallet's view of voided rows (moved here from the API suite with the wallet).
/// </summary>
[Collection(StackCollection.Name)]
public class GemGrantTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    /// <summary>The factory's host in Development, where the grant is mapped (the suite's own environment is Testing).</summary>
    private static WebApplicationFactory<Program> Development(EconomyFactory factory) =>
        factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));

    private static GameServerClient Client(WebApplicationFactory<Program> host, string name, params string[] roles) =>
        new(host.CreateClient(), TestTokens.Issue(name, roles).AccessToken);

    [Fact]
    public async Task TheGrant_PaysTheCaller_Once_PerRequestKey()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await using var host = Development(factory);
        var name = Name();
        var admin = Client(host, name, PlayerAuth.EconomyAdminRole);
        var key = Guid.NewGuid();

        var granted = await admin.GrantGemsAsync(new AdminGemGrantRequest(key, 300), Ct);
        var replayed = await admin.GrantGemsAsync(new AdminGemGrantRequest(key, 300), Ct);
        var wallet = await admin.GetWalletAsync(Ct);

        Assert.Equal((300L, false), (granted.Gems, granted.Replayed));
        Assert.Equal((300L, true), (replayed.Gems, replayed.Replayed));
        Assert.Equal(granted.PlayerId, replayed.PlayerId);
        Assert.Equal(300, wallet.Gems);
        Assert.Equal(1, wallet.AccountVersion);   // every wallet writer raises the account version
        var entry = Assert.Single((await admin.GetWalletLedgerAsync(Ct)).Recent);
        Assert.Equal(("gems", 300, GemGrants.Reason), (entry.Currency, entry.Delta, entry.Reason));
        Assert.Equal(1L, await factory.ScalarAsync<long>(
            "SELECT count(*) FROM wallet_ledger WHERE player_id = $1 AND idempotency_key = $2 AND status = 'released'",
            granted.PlayerId, $"admin-grant:{key:D}"));
    }

    [Fact]
    public async Task TheGrant_ToAnotherPlayer_CreatesTheirAccount_AndAReusedKeyIs409()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await using var host = Development(factory);
        var admin = Client(host, Name(), PlayerAuth.EconomyAdminRole);
        var other = Guid.NewGuid();
        var key = Guid.NewGuid();

        var granted = await admin.GrantGemsAsync(new AdminGemGrantRequest(key, 50, other), Ct);
        var otherAmount = await Assert.ThrowsAsync<GameServerApiException>(() => admin.GrantGemsAsync(new AdminGemGrantRequest(key, 51, other), Ct));
        var otherPlayer = await Assert.ThrowsAsync<GameServerApiException>(() => admin.GrantGemsAsync(new AdminGemGrantRequest(key, 50), Ct));

        Assert.Equal((other, 50L), (granted.PlayerId, granted.Gems));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (otherAmount.StatusCode, otherAmount.ErrorCode));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (otherPlayer.StatusCode, otherPlayer.ErrorCode));
        Assert.Equal(50L, await factory.ScalarAsync<long>("SELECT gems FROM wallets WHERE player_id = $1", other));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM accounts WHERE player_id = $1", other));
    }

    /// <summary>Review: an account a grant made first has no name; the player's first run start names it.</summary>
    [Fact]
    public async Task AGrantedAccount_IsNamedByItsFirstRunStart()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await using var host = Development(factory);
        var admin = Client(host, Name(), PlayerAuth.EconomyAdminRole);
        var (player, playerId) = factory.Player(Name());

        await admin.GrantGemsAsync(new AdminGemGrantRequest(Guid.NewGuid(), 10, playerId), Ct);
        Assert.Equal("", await factory.ScalarAsync<string>("SELECT display_name FROM accounts WHERE player_id = $1", playerId));
        var session = (await player.StartAccountSessionAsync(Ct)).Session;
        await factory.StartRunAsync(playerId, RunIds.Next(), session);

        Assert.Equal("p", await factory.ScalarAsync<string>("SELECT display_name FROM accounts WHERE player_id = $1", playerId));
    }

    /// <summary>Review: one key reused for two players at once is one grant and one 409 1408, never a 500.</summary>
    [Fact]
    public async Task TheSameKey_ForTwoPlayersAtOnce_IsOneGrantAndOne409()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await using var host = Development(factory);
        var admin = Client(host, Name(), PlayerAuth.EconomyAdminRole);
        await admin.GetWalletAsync(Ct);   // migrated before the race
        var key = Guid.NewGuid();

        var calls = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Guid.NewGuid()).Select(async player =>
        {
            try
            {
                await admin.GrantGemsAsync(new AdminGemGrantRequest(key, 20, player), Ct);
                return (HttpStatusCode.OK, (int?)null);
            }
            catch (GameServerApiException ex)
            {
                return (ex.StatusCode, ex.ErrorCode);
            }
        }));

        Assert.Single(calls, c => c.Item1 == HttpStatusCode.OK);
        Assert.Single(calls, c => c == (HttpStatusCode.Conflict, ApiErrors.RequestKeyReused));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE reason = 'admin_grant'"));
    }

    [Fact]
    public async Task TheGrant_NeedsEconomyAdmin_AndAValidRequest()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await using var host = Development(factory);
        var player = Client(host, Name());
        var admin = Client(host, Name(), PlayerAuth.EconomyAdminRole);

        var forbidden = await Assert.ThrowsAsync<GameServerApiException>(() => player.GrantGemsAsync(new AdminGemGrantRequest(Guid.NewGuid(), 10), Ct));
        Assert.Equal((HttpStatusCode.Forbidden, ApiErrors.AdminRequired), (forbidden.StatusCode, forbidden.ErrorCode));
        foreach (var bad in new[]
                 {
                     new AdminGemGrantRequest(Guid.Empty, 10), new AdminGemGrantRequest(Guid.NewGuid(), 0),
                     new AdminGemGrantRequest(Guid.NewGuid(), GemGrants.MaxGems + 1), new AdminGemGrantRequest(Guid.NewGuid(), 10, Guid.Empty),
                 })
        {
            var refused = await Assert.ThrowsAsync<GameServerApiException>(() => admin.GrantGemsAsync(bad, Ct));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
    }

    /// <summary>Outside Development the path does not exist (a deployment never grants gems by hand).</summary>
    [Fact]
    public async Task TheGrant_DoesNotExist_OutsideDevelopment()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);   // Testing
        var (admin, _) = factory.Player(Name(), PlayerAuth.EconomyAdminRole);

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => admin.GrantGemsAsync(new AdminGemGrantRequest(Guid.NewGuid(), 10), Ct));

        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    }

    /// <summary>Spec drop-kafka, economy-split 0021 (moved from the API suite): voided rows show as such and only released gems count.</summary>
    [Fact]
    public async Task TheWallet_ShowsVoidedRows_AsSuch_AndCountsOnlyReleasedGems()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var (client, player) = factory.Player(Name());
        await factory.MigrateAsync();
        await factory.ExecuteAsync("INSERT INTO accounts (player_id, display_name) VALUES ($1, 'alice')", player);
        await factory.ExecuteAsync("INSERT INTO wallets (player_id, gems, account_version) VALUES ($1, 10, 1)", player);
        foreach (var (key, status, delta, reason) in new[] { ("k1", "released", 10, ""), ("k2", "voided", 5, "superseded"), ("k3", "voided", 7, "rollback") })
        {
            await factory.ExecuteAsync(
                "INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key, status, voided_at, void_reason)" +
                " VALUES ($1, 'gems', $2, 'completion_mark', $3, $4, CASE WHEN $4 = 'voided' THEN now() END, NULLIF($5, ''))",
                player, delta, key, status, reason);   // spec drop-kafka: a void carries its time and reason
        }

        var wallet = await client.GetWalletAsync(Ct);
        var ledger = await client.GetWalletLedgerAsync(Ct);

        Assert.Equal(10, wallet.Gems);
        Assert.Equal([null, "voided", "voided"], ledger.Recent.OrderBy(e => e.Delta == 10 ? 0 : e.Delta == 5 ? 1 : 2).Select(e => e.Status));
    }
}
