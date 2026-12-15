using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Facts;
using Rpg.Economy;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Retention;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec data-retention DR15, F13: a gift not claimed within <c>Economy:GiftExpiry</c> (30 days) expires. Economy alone decides, from
/// the gift's sending time and its own clock: a claim of an older gift is refused 409 1705 and pays nothing; one a minute younger
/// pays. The <c>gift_expiry</c> rule marks each such gift once and writes one <c>GiftExpired</c>; a claimed gift is never marked; a
/// claim and the rule lock the same row, so a gift ends claimed or expired, never both. DR8: requests and ended run locks go after
/// 24 hours, open locks stay.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class GiftExpiryTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private static async Task<EconomyFactory> MigratedAsync(StackFixture stack)
    {
        var factory = await EconomyFactory.CreateAsync(stack, new Dictionary<string, string?> { ["Outbox:Enabled"] = "false" });
        await factory.MigrateAsync();
        return factory;
    }

    private static Task<long> GemsAsync(EconomyFactory factory, Guid player) =>
        factory.ScalarAsync<long>("SELECT COALESCE((SELECT gems FROM wallets WHERE player_id = $1), 0)", player);

    private static async Task<Guid> SendAsync(GameServerClient admin, string key, Guid player, int gems = 25)
    {
        await admin.SendGiftAsync(new GiftSendRequest(key, [player], gems, "Sorry for the outage", "A little something."), Ct);
        return Gifts.GiftId(key, player);
    }

    private static Task AgeAsync(EconomyFactory factory, Guid gift, string age) =>
        factory.ExecuteAsync($"UPDATE gifts SET created_at = now() - interval '{age}' WHERE gift_id = $1", gift);

    private static async Task<GiftClaimResponse> ClaimAsync(GameServerClient client, params Guid[] gifts) =>
        await client.ClaimGiftsAsync(new GiftClaimRequest(Guid.NewGuid(), gifts, await client.SessionAsync(Ct)), Ct);

    private static RetentionHost Retention(EconomyFactory factory) => factory.Services.GetRequiredService<RetentionHost>();

    /// <summary>DR15: older than 30 days is refused 1705, nothing paid (ledger unchanged); a minute younger is paid.</summary>
    [Fact]
    public async Task AClaim_AtTheBoundary_IsRefusedOrPaid_ByTheGiftsAge()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (client, player) = factory.Player(Name());
        var old = await SendAsync(admin, "old", player);
        var young = await SendAsync(admin, "young", player, gems: 15);
        await AgeAsync(factory, old, "30 days 1 minute");
        await AgeAsync(factory, young, "29 days 23 hours 59 minutes");

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => ClaimAsync(client, old, young));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.GiftExpired), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(0L, await GemsAsync(factory, player));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger WHERE player_id = $1", player));

        var paid = await ClaimAsync(client, young);
        Assert.Equal([young], paid.Claimed);
        Assert.Equal(15, paid.Gems);
        Assert.Equal(15L, await GemsAsync(factory, player));
        Assert.True(await factory.ScalarAsync<bool>("SELECT claimed_at IS NULL FROM gifts WHERE gift_id = $1", old));
    }

    /// <summary>DR15: the rule marks an unclaimed gift past 30 days and writes one GiftExpired; a second pass writes nothing; claimed and young gifts are never marked; a claim of the marked gift is 1705.</summary>
    [Fact]
    public async Task TheRule_MarksEachExpiredGiftOnce_WithOneFact()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (client, player) = factory.Player(Name());
        var expiring = await SendAsync(admin, "expiring", player, gems: 40);
        var claimed = await SendAsync(admin, "claimed", player);
        var young = await SendAsync(admin, "young", player);
        await ClaimAsync(client, claimed);
        await AgeAsync(factory, expiring, "31 days");
        await AgeAsync(factory, claimed, "31 days");

        var first = await Retention(factory).RunPassAsync(Ct);
        var second = await Retention(factory).RunPassAsync(Ct);

        Assert.Equal((1L, 0L), (first.Count("gift_expiry", RetentionResults.Expired), second.Count("gift_expiry", RetentionResults.Expired)));
        Assert.True(await factory.ScalarAsync<bool>("SELECT expired_at IS NOT NULL FROM gifts WHERE gift_id = $1", expiring));
        Assert.Equal(0L, await factory.ScalarAsync<long>(
            "SELECT count(*) FROM gifts WHERE gift_id = ANY($1) AND expired_at IS NOT NULL", new[] { claimed, young }));
        var fact = Assert.Single(await FactsAsync(factory, EconomyFactTypes.GiftExpired));
        Assert.Equal(EconomyFactIds.GiftExpired(expiring), fact.Id);
        var payload = System.Text.Json.JsonDocument.Parse(fact.Payload).RootElement.GetProperty("payload");
        Assert.Equal((expiring, 40), (payload.GetProperty("giftId").GetGuid(), payload.GetProperty("gems").GetInt32()));

        var refused = await Assert.ThrowsAsync<GameServerApiException>(() => ClaimAsync(client, expiring));
        Assert.Equal(ApiErrors.GiftExpired, refused.ErrorCode);
        Assert.Equal(25L, await GemsAsync(factory, player));   // the claimed gift's only
    }

    /// <summary>
    /// F13: a claim in flight holds the gift row; the rule skips it (SKIP LOCKED) and, once the claim committed, never marks it. The
    /// other order (marked first) is refused 1705 above: a gift ends claimed or expired, never both.
    /// </summary>
    [Fact]
    public async Task AClaimRacingTheRule_EndsClaimed_NeverAlsoExpired()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (_, player) = factory.Player(Name());
        var gift = await SendAsync(admin, "racing", player);
        await AgeAsync(factory, gift, "30 days 1 minute");
        var data = factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();

        await using (var claim = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await claim.BeginTransactionAsync(Ct))
        {
            await using (var hold = new Npgsql.NpgsqlCommand("SELECT 1 FROM gifts WHERE gift_id = $1 FOR UPDATE", claim, transaction))
            {
                hold.Parameters.Add(new Npgsql.NpgsqlParameter { Value = gift });
                await hold.ExecuteNonQueryAsync(Ct);
            }

            Assert.Equal(0L, (await Retention(factory).RunPassAsync(Ct)).Count("gift_expiry", RetentionResults.Expired));
            await using (var take = new Npgsql.NpgsqlCommand("UPDATE gifts SET claimed_at = now() WHERE gift_id = $1", claim, transaction))
            {
                take.Parameters.Add(new Npgsql.NpgsqlParameter { Value = gift });
                await take.ExecuteNonQueryAsync(Ct);
            }

            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(0L, (await Retention(factory).RunPassAsync(Ct)).Count("gift_expiry", RetentionResults.Expired));
        Assert.True(await factory.ScalarAsync<bool>("SELECT claimed_at IS NOT NULL AND expired_at IS NULL FROM gifts WHERE gift_id = $1", gift));
        Assert.Empty(await FactsAsync(factory, EconomyFactTypes.GiftExpired));
    }

    /// <summary>DR8: account requests and ended run locks older than 24 hours go; younger ones and open locks stay.</summary>
    [Fact]
    public async Task RequestsAndEndedRunLocks_GoAfter24Hours_OpenLocksStay()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (client, player) = factory.Player(Name());
        var (otherClient, other) = factory.Player(Name() + "o");
        var (thirdClient, third) = factory.Player(Name() + "t");
        await ClaimAsync(client, await SendAsync(admin, "g1", player));
        await ClaimAsync(client, await SendAsync(admin, "g2", player));
        await ClaimAsync(otherClient, await SendAsync(admin, "g3", other));   // each claim makes the account and one request
        await ClaimAsync(thirdClient, await SendAsync(admin, "g4", third));
        await factory.ExecuteAsync(
            "UPDATE account_requests SET created_at = now() - interval '25 hours' WHERE ctid = (SELECT ctid FROM account_requests WHERE player_id = $1 LIMIT 1)",
            player);
        await factory.ExecuteAsync(
            """
            INSERT INTO run_locks (player_id, run_id, locked_at, ended_at) VALUES
              ($1, gen_random_uuid(), now() - interval '3 days', now() - interval '25 hours'),
              ($2, gen_random_uuid(), now() - interval '3 days', now() - interval '1 hour'),
              ($3, gen_random_uuid(), now() - interval '3 days', NULL)
            """, player, other, third);

        var pass = await Retention(factory).RunPassAsync(Ct);

        Assert.Equal((1L, 1L), (pass.Count("account_requests", RetentionResults.Deleted), pass.Count("run_locks", RetentionResults.Deleted)));
        Assert.Equal(3L, await factory.ScalarAsync<long>("SELECT count(*) FROM account_requests"));
        var kept = await factory.ScalarAsync<Guid[]>("SELECT array_agg(player_id) FROM run_locks");
        Assert.Equal(new[] { other, third }.Order(), kept.Order());   // the young ended lock and the open one
    }

    private static async Task<List<(Guid Id, string Payload)>> FactsAsync(EconomyFactory factory, string type)
    {
        await using var command = factory.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().CreateCommand(
            "SELECT id, payload::text FROM economy_outbox WHERE type = $1 ORDER BY seq");
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = type });
        var rows = new List<(Guid, string)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return rows;
    }
}
