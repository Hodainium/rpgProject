using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Redis;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec settlement-outbox 2.4, 3.2, and spec read-optimization RS3, RS16: the wallet read model, never cached, its ledger rows on their
/// own endpoint, and the schema's money constraints. Ported from the API suite (spec economy-split 4b) onto Economy's own tables.
/// </summary>
[Collection(StackCollection.Name)]
public class WalletTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _run = Guid.NewGuid().ToString("N")[..10];

    /// <summary>A player name of this test's own, new on every run.</summary>
    private string Alice([System.Runtime.CompilerServices.CallerMemberName] string test = "") =>
        "w" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(test)))[..16] + _run;

    [Fact]
    public async Task GetWallet_ANewPlayer_HasNothing()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var (client, _) = factory.Player(Alice());

        var wallet = await client.GetWalletAsync(Ct);

        Assert.Equal(0, wallet.Gems);
        Assert.Empty((await client.GetWalletLedgerAsync(Ct)).Recent);
    }

    [Fact]
    public async Task GetWallet_RequiresAToken()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var error = await Assert.ThrowsAsync<GameServerApiException>(() => new GameServerClient(factory.CreateClient()).GetWalletAsync(Ct));

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, error.StatusCode);
    }

    /// <summary>RS3: a change is in the next answer at once, whatever wrote it, and no wallet key exists in Redis.</summary>
    [Fact]
    public async Task GetWallet_AlwaysShowsTheLastCommit_AndIsNeverCached()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.RedisConnectedAsync();
        var (client, player) = factory.Player(Alice());
        await GrantAsync(factory, player, "b1", "warrior", 10);

        var first = await client.GetWalletAsync(Ct);
        await factory.ExecuteAsync($"UPDATE wallets SET gems = 15, account_version = account_version + 1 WHERE player_id = '{player}'");
        var second = await client.GetWalletAsync(Ct);

        Assert.Equal((10L, 1L), (first.Gems, first.AccountVersion));
        Assert.Equal((15L, 2L), (second.Gems, second.AccountVersion));
        var redis = factory.Services.GetRequiredService<RedisConnection>().DatabaseIfConnected!;
        Assert.False(await redis.KeyExistsAsync($"economy:wallet:{player:D}"));
    }

    /// <summary>RS16: the caller's own newest rows, newest first, at most twenty.</summary>
    [Fact]
    public async Task GetWalletLedger_ReturnsOnlyTheCallersNewestRows_NewestFirst()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var (client, player) = factory.Player(Alice());
        var (_, other) = factory.Player(Alice() + "-other");
        for (var n = 1; n <= WalletStore.RecentEntries + 2; n++)
        {
            await GrantAsync(factory, player, $"b{n}", "warrior", n);
        }

        await GrantAsync(factory, other, "other", "warrior", 500);

        var recent = (await client.GetWalletLedgerAsync(Ct)).Recent;

        Assert.Equal(Enumerable.Range(3, WalletStore.RecentEntries).Reverse(), recent.Select(r => r.Delta));   // 22 down to 3
        Assert.All(recent, r => Assert.Equal("completion_mark", r.Reason));
        var error = await Assert.ThrowsAsync<GameServerApiException>(
            () => new GameServerClient(factory.CreateClient()).GetWalletLedgerAsync(Ct));
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task GetWallet_RedisDown_StillAnswersFromPostgres()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack, redis: StackFixture.Unreachable.Redis);
        var (client, player) = factory.Player(Alice());
        await GrantAsync(factory, player, "b1", "warrior", 10);

        Assert.Equal(10, (await client.GetWalletAsync(Ct)).Gems);
    }

    /// <summary>
    /// The money constraints of Economy's schema. A completion mark no longer references a battle session (Runs' table), so no
    /// run is started to make one; Economy has no outbox (its payouts publish nothing), so the outbox's destination check stays
    /// with Runs.
    /// </summary>
    [Fact]
    public async Task Schema_RefusesNegativeGems_ADoubleLedgerKey_AndASecondMark()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var (_, player) = factory.Player(Alice());
        var battle = $"{Guid.NewGuid()}/f0/c5";
        await GrantAsync(factory, player, battle, "warrior", 10);
        await factory.ExecuteAsync(
            $"INSERT INTO completion_marks (player_id, character_id, challenge_id, battle_id) VALUES ('{player}', 'warrior', 'boss', '{battle}')");

        var negative = await Assert.ThrowsAsync<PostgresException>(() =>
            factory.ExecuteAsync($"UPDATE wallets SET gems = -1 WHERE player_id = '{player}'"));
        var duplicateKey = await Assert.ThrowsAsync<PostgresException>(() => factory.ExecuteAsync(
            $"INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key) VALUES ('{player}', 'gems', 5, 'x', 'mark:{battle}:warrior:boss')"));
        var secondMark = await Assert.ThrowsAsync<PostgresException>(() => factory.ExecuteAsync(
            $"INSERT INTO completion_marks (player_id, character_id, challenge_id, battle_id) VALUES ('{player}', 'warrior', 'boss', '{battle}')"));
        var zeroDelta = await Assert.ThrowsAsync<PostgresException>(() => factory.ExecuteAsync(
            $"INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key) VALUES ('{player}', 'gems', 0, 'x', 'k0')"));

        Assert.Equal("23514", negative.SqlState);
        Assert.Equal("wallet_ledger_idempotency_key_key", duplicateKey.ConstraintName);
        Assert.Equal("completion_marks_pkey", secondMark.ConstraintName);
        Assert.Equal("23514", zeroDelta.SqlState);
    }

    /// <summary>What a payout leaves behind for one mark (without the mark row itself), in Economy's tables.</summary>
    private static async Task GrantAsync(EconomyFactory factory, Guid player, string battle, string character, int gems)
    {
        await factory.MigrateAsync();
        await factory.ExecuteAsync($"INSERT INTO accounts VALUES ('{player}', 'p', 0, now()) ON CONFLICT DO NOTHING");
        await factory.ExecuteAsync(
            $"INSERT INTO wallets (player_id, gems, account_version) VALUES ('{player}', {gems}, 1) " +
            $"ON CONFLICT (player_id) DO UPDATE SET gems = wallets.gems + {gems}, account_version = wallets.account_version + 1");
        await factory.ExecuteAsync(
            "INSERT INTO wallet_ledger (player_id, currency, delta, reason, ref_battle_id, idempotency_key) " +
            $"VALUES ('{player}', 'gems', {gems}, 'completion_mark', '{battle}', 'mark:{battle}:{character}:boss')");
    }
}
