using Npgsql;
using Rpg.Client;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using StackExchange.Redis;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec settlement-outbox 2.4, 3.2, 3.5: the wallet read model, its cache (<c>economy:wallet:{id}</c>), and the schema's money
/// constraints. Ported from the API suite (spec economy-split 4b) onto Economy's own tables.
/// </summary>
[Collection(StackCollection.Name)]
public class WalletTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _run = Guid.NewGuid().ToString("N")[..10];

    /// <summary>A player name of this test's own, new on every run: the wallet cache in the shared Redis is keyed by player.</summary>
    private string Alice([System.Runtime.CompilerServices.CallerMemberName] string test = "") =>
        "w" + Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(test)))[..16] + _run;

    [Fact]
    public async Task GetWallet_ANewPlayer_HasNothing()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var (client, _) = factory.Player(Alice());

        var wallet = await client.GetWalletAsync(Ct);

        Assert.Equal(0, wallet.Gems);
        Assert.Empty(wallet.Recent);
    }

    [Fact]
    public async Task GetWallet_RequiresAToken()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);

        var error = await Assert.ThrowsAsync<GameServerApiException>(() => new GameServerClient(factory.CreateClient()).GetWalletAsync(Ct));

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Fact]
    public async Task GetWallet_ShowsGemsAndRecentLedgerRows_AndIsCachedForSixtySeconds()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.RedisConnectedAsync();
        var (client, player) = factory.Player(Alice());
        await GrantAsync(factory, player, "b1", "warrior", 10);
        await GrantAsync(factory, player, "b1", "cleric", 10);

        var wallet = await client.GetWalletAsync(Ct);
        await factory.ExecuteAsync($"UPDATE wallets SET gems = 999 WHERE player_id = '{player}'");  // behind the cache's back
        var cached = await client.GetWalletAsync(Ct);

        Assert.Equal(20, wallet.Gems);
        Assert.Equal(2, wallet.Recent.Count);
        Assert.Equal("completion_mark", wallet.Recent[0].Reason);
        Assert.Equal(20, cached.Gems);  // served from Redis
        var redis = await ConnectionMultiplexer.ConnectAsync(stack.RedisConnectionString);
        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(EconomyKeys.Wallet(player));
        Assert.InRange(ttl!.Value, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task GetWallet_RedisFlushed_IsServedFromPostgres()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.RedisConnectedAsync();
        var (client, player) = factory.Player(Alice());
        await GrantAsync(factory, player, "b1", "warrior", 10);
        var first = await client.GetWalletAsync(Ct);

        var redis = await ConnectionMultiplexer.ConnectAsync(stack.RedisConnectionString);
        await redis.GetDatabase().KeyDeleteAsync(EconomyKeys.Wallet(player));  // scenario 4
        await factory.ExecuteAsync($"UPDATE wallets SET gems = 15, account_version = account_version + 1 WHERE player_id = '{player}'");
        var second = await client.GetWalletAsync(Ct);

        Assert.Equal(10, first.Gems);
        Assert.Equal(15, second.Gems);  // F15: Postgres is the truth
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
