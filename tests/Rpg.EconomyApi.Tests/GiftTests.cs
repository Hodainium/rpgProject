using System.Net;
using System.Text.Json;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Facts;
using Rpg.Economy;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec player-inbox 2.2, 2.3, 3.4 (slice 4e): Economy's gifts. The send holds gems once per (request key, player) with a GiftSent
/// fact each (F19), within EconomyGrants:MaxAmount (F20); the claim pays each gift exactly once (F3), never another player's
/// (F15), not while settlement is paused (F11), as an account action (replay, session fence) with a GemsCredited naming its gift.
/// </summary>
[Collection(StackCollection.Name)]
public class GiftTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private static readonly Dictionary<string, string?> RelayOff = new() { ["Outbox:Enabled"] = "false" };

    private static async Task<EconomyFactory> MigratedAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var values = new Dictionary<string, string?>(RelayOff);
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var factory = await EconomyFactory.CreateAsync(stack, values);
        await factory.MigrateAsync();
        return factory;
    }

    private static GiftSendRequest Send(string key, int gems, params Guid[] players) =>
        new(key, players, gems, "Sorry for the outage", "A little something.");

    private static async Task<GameServerApiException> RefusedAsync(Func<Task> call) =>
        await Assert.ThrowsAsync<GameServerApiException>(call);

    private static Task<long> GemsAsync(EconomyFactory factory, Guid player) =>
        factory.ScalarAsync<long>("SELECT COALESCE((SELECT gems FROM wallets WHERE player_id = $1), 0)", player);

    private static async Task<GiftClaimResponse> ClaimAsync(GameServerClient client, Guid key, params Guid[] gifts) =>
        await client.ClaimGiftsAsync(new GiftClaimRequest(key, gifts, await client.SessionAsync(Ct)), Ct);

    /// <summary>2.2, F19: one gift per (request key, player), a GiftSent each in the outbox; nothing paid yet; a repeat is alreadySent.</summary>
    [Fact]
    public async Task GiftRepeated_HeldOnce()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid();

        var first = await admin.SendGiftAsync(Send("outage-1", 25, alice, bob, bob), Ct);
        var again = await admin.SendGiftAsync(Send("outage-1", 25, alice, bob), Ct);

        Assert.Equal((2, 0), (first.Sent, first.AlreadySent));
        Assert.Equal((0, 2), (again.Sent, again.AlreadySent));
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM gifts WHERE request_key = 'outage-1'"));
        Assert.Equal(0L, await GemsAsync(factory, alice));
        var giftId = Gifts.GiftId("outage-1", alice);
        var fact = JsonDocument.Parse(await factory.ScalarAsync<string>(
            "SELECT payload::text FROM economy_outbox WHERE id = $1", EconomyFactIds.GiftSent(giftId))).RootElement;
        Assert.Equal(EconomyFactTypes.GiftSent, fact.GetProperty("type").GetString());
        Assert.Equal(alice, fact.GetProperty("playerId").GetGuid());
        Assert.Equal((giftId, 25, "developers"), (fact.GetProperty("payload").GetProperty("giftId").GetGuid(),
            fact.GetProperty("payload").GetProperty("gems").GetInt32(), fact.GetProperty("payload").GetProperty("sender").GetString()));
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_outbox WHERE type = 'GiftSent'"));
    }

    /// <summary>
    /// F27: an idempotency key names one request. The same key with other gems is refused (409 1407) and nothing of the call is
    /// written, not even the gift of a player the first call did not reach.
    /// </summary>
    [Fact]
    public async Task GiftKeyReused_WithOtherGems_Is409()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid();
        await admin.SendGiftAsync(Send("outage-2", 25, alice), Ct);

        var refused = await RefusedAsync(() => admin.SendGiftAsync(Send("outage-2", 30, alice, bob), Ct));
        var retried = await admin.SendGiftAsync(Send("outage-2", 25, alice), Ct);

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal((0, 1), (retried.Sent, retried.AlreadySent));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM gifts WHERE request_key = 'outage-2'"));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM economy_outbox WHERE type = 'GiftSent'"));
    }

    /// <summary>2.2, F20: economy-admin only (403 1302), and the checks (400 1703), above the cap included; nothing held when refused.</summary>
    [Fact]
    public async Task GiftOverCap_Is400()
    {
        await using var factory = await MigratedAsync(stack, new Dictionary<string, string?> { ["EconomyGrants:MaxAmount"] = "500" });
        var (player, _) = factory.Player(Name() + "p");
        var (ops, _) = factory.Player(Name() + "o", PlayerAuth.OpsAdminRole);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var target = Guid.NewGuid();

        var forbidden = new[]
        {
            await RefusedAsync(() => player.SendGiftAsync(Send("k", 5, target), Ct)),
            await RefusedAsync(() => ops.SendGiftAsync(Send("k", 5, target), Ct)),
        };
        var invalid = new[]
        {
            await RefusedAsync(() => admin.SendGiftAsync(Send("k", 501, target), Ct)),
            await RefusedAsync(() => admin.SendGiftAsync(Send("k", 0, target), Ct)),
            await RefusedAsync(() => admin.SendGiftAsync(Send("", 5, target), Ct)),
            await RefusedAsync(() => admin.SendGiftAsync(Send("k", 5), Ct)),
            await RefusedAsync(() => admin.SendGiftAsync(Send("k", 5, Guid.Empty), Ct)),
            await RefusedAsync(() => admin.SendGiftAsync(Send("k", 5, target) with { Title = new string('t', 81) }, Ct)),
            await RefusedAsync(() => admin.SendGiftAsync(Send("k", 5, target) with { Sender = "the-ceo" }, Ct)),
        };

        Assert.All(forbidden, r => Assert.Equal((HttpStatusCode.Forbidden, ApiErrors.AdminRequired), (r.StatusCode, r.ErrorCode)));
        Assert.All(invalid, r => Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.GiftInvalid), (r.StatusCode, r.ErrorCode)));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM gifts"));
        Assert.Equal(1, (await admin.SendGiftAsync(Send("k", 500, target), Ct)).Sent);   // the cap itself is allowed
        Assert.Equal(500, await factory.ScalarAsync<int>("SELECT gems FROM gifts WHERE player_id = $1", target));
    }

    /// <summary>
    /// 2.3, F3: a claim pays its gifts once (ledger gift:{id}, wallet, account version, GemsCredited naming the gift); the same key
    /// again replays the answer; a new key lists them as alreadyClaimed and pays nothing.
    /// </summary>
    [Fact]
    public async Task ClaimTwice_PaysOnce()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (client, player) = factory.Player(Name());
        await admin.SendGiftAsync(Send("g1", 25, player), Ct);
        await admin.SendGiftAsync(Send("g2", 15, player), Ct);
        Guid g1 = Gifts.GiftId("g1", player), g2 = Gifts.GiftId("g2", player);
        var key = Guid.NewGuid();

        var paid = await ClaimAsync(client, key, g1, g2);
        var replayed = await ClaimAsync(client, key, g2, g1);
        var again = await ClaimAsync(client, Guid.NewGuid(), g1);

        Assert.Equal((40, 40L), (paid.Gems, paid.Balance));
        Assert.Equal(await factory.ScalarAsync<long>("SELECT account_version FROM wallets WHERE player_id = $1", player),
            paid.AccountVersion);
        Assert.Equal(new[] { g1, g2 }.Order(), paid.Claimed.Order());
        Assert.Equal(paid.Claimed, replayed.Claimed);
        Assert.Empty(again.Claimed);
        Assert.Equal([g1], again.AlreadyClaimed);
        Assert.Equal((0, 40L), (again.Gems, again.Balance));
        Assert.Equal(40L, await GemsAsync(factory, player));
        Assert.Equal(2L, await factory.ScalarAsync<long>(
            "SELECT count(*) FROM wallet_ledger WHERE player_id = $1 AND reason = 'gift_claim' AND idempotency_key LIKE 'gift:%'", player));
        var credit = JsonDocument.Parse(await factory.ScalarAsync<string>(
            "SELECT payload::text FROM economy_outbox WHERE id = $1", EconomyFactIds.GemsCredited(Gifts.LedgerKey(g1)))).RootElement
            .GetProperty("payload");
        Assert.Equal((GemsCreditedReasons.GiftClaim, g1, 25), (credit.GetProperty("reason").GetString(), credit.GetProperty("giftId").GetGuid(),
            credit.GetProperty("amount").GetInt32()));
        Assert.True(await factory.ScalarAsync<bool>("SELECT claimed_at IS NOT NULL FROM gifts WHERE gift_id = $1", g1));
    }

    /// <summary>F3: Claim all racing Claim (two keys at once) pays each gift once.</summary>
    [Fact]
    public async Task ConcurrentClaims_PayOnce()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (client, player) = factory.Player(Name());
        var gifts = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            await admin.SendGiftAsync(Send($"c{i}", 10, player), Ct);
            gifts.Add(Gifts.GiftId($"c{i}", player));
        }

        var session = await client.SessionAsync(Ct);
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            client.ClaimGiftsAsync(new GiftClaimRequest(Guid.NewGuid(), gifts, session), Ct)));

        Assert.Equal(50, answers.Sum(a => a.Gems));
        Assert.Equal(5, answers.Sum(a => a.Claimed.Count));
        Assert.Equal(50L, await GemsAsync(factory, player));
    }

    /// <summary>F15: another player's gift id is alreadyClaimed (never told apart), nothing paid, the gift still held for its owner.</summary>
    [Fact]
    public async Task ForeignGift_IsNeverPaid()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (mallory, malloryId) = factory.Player(Name() + "m");
        var alice = Guid.NewGuid();
        await admin.SendGiftAsync(Send("f", 25, alice), Ct);
        var giftId = Gifts.GiftId("f", alice);

        var answer = await ClaimAsync(mallory, Guid.NewGuid(), giftId, Guid.NewGuid());

        Assert.Equal((0, 2), (answer.Claimed.Count, answer.AlreadyClaimed.Count));
        Assert.Equal(0L, await GemsAsync(factory, malloryId));
        Assert.True(await factory.ScalarAsync<bool>("SELECT claimed_at IS NULL FROM gifts WHERE gift_id = $1", giftId));
    }

    /// <summary>
    /// Review: a claim paid before settlement was paused still replays its stored answer (its retry after a lost answer is no 1704);
    /// a new claim during the pause is 1704.
    /// </summary>
    [Fact]
    public async Task SettlementPaused_APaidClaimStillReplays()
    {
        var database = await stack.NewDatabaseAsync();
        var key = Guid.NewGuid();
        Guid giftId, other;
        GiftClaimResponse paid;
        await using (var open = await EconomyFactory.CreateAsync(stack, RelayOff, database))
        {
            await open.MigrateAsync();
            var (admin, _) = open.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
            var (client, player) = open.Player("replay-player");
            await admin.SendGiftAsync(Send("r1", 25, player), Ct);
            await admin.SendGiftAsync(Send("r2", 10, player), Ct);
            (giftId, other) = (Gifts.GiftId("r1", player), Gifts.GiftId("r2", player));
            paid = await ClaimAsync(client, key, giftId);
        }

        await using var paused = await EconomyFactory.CreateAsync(stack,
            new Dictionary<string, string?>(RelayOff) { ["Settlement:Enabled"] = "false" }, database);
        var (again, _) = paused.Player("replay-player");
        var session = await again.SessionAsync(Ct);

        var replayed = await again.ClaimGiftsAsync(new GiftClaimRequest(key, [giftId], session), Ct);
        var refused = await RefusedAsync(() => again.ClaimGiftsAsync(new GiftClaimRequest(Guid.NewGuid(), [other], session), Ct));

        Assert.Equal((paid.Gems, paid.Balance), (replayed.Gems, replayed.Balance));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.ClaimsPaused), (refused.StatusCode, refused.ErrorCode));
        Assert.True(await paused.ScalarAsync<bool>("SELECT claimed_at IS NULL FROM gifts WHERE gift_id = $1", other));
    }

    /// <summary>F11: settlement paused: 409 1704, nothing claimed; the gift is paid once it is on again.</summary>
    [Fact]
    public async Task SettlementPaused_ClaimIs409()
    {
        var database = await stack.NewDatabaseAsync();
        var player = Guid.Empty;
        Guid giftId;
        await using (var paused = await EconomyFactory.CreateAsync(stack,
                         new Dictionary<string, string?>(RelayOff) { ["Settlement:Enabled"] = "false" }, database))
        {
            await paused.MigrateAsync();
            var (admin, _) = paused.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
            var (client, id) = paused.Player("paused-player");
            player = id;
            await admin.SendGiftAsync(Send("p", 25, player), Ct);   // sending holds; only paying waits
            giftId = Gifts.GiftId("p", player);

            var refused = await RefusedAsync(() => ClaimAsync(client, Guid.NewGuid(), giftId));

            Assert.Equal((HttpStatusCode.Conflict, ApiErrors.ClaimsPaused), (refused.StatusCode, refused.ErrorCode));
            Assert.True(await paused.ScalarAsync<bool>("SELECT claimed_at IS NULL FROM gifts WHERE gift_id = $1", giftId));
        }

        await using var resumed = await EconomyFactory.CreateAsync(stack, RelayOff, database);
        var (again, _) = resumed.Player("paused-player");
        Assert.Equal(25, (await ClaimAsync(again, Guid.NewGuid(), giftId)).Gems);
    }

    /// <summary>2.3: a claim is an account action: an older session is 409 1412, a reused key for other gifts is 409 1407, bad bodies 1703.</summary>
    [Fact]
    public async Task Claim_IsAnAccountAction()
    {
        await using var factory = await MigratedAsync(stack);
        var (admin, _) = factory.Player(Name() + "a", PlayerAuth.EconomyAdminRole);
        var (client, player) = factory.Player(Name());
        await admin.SendGiftAsync(Send("s", 25, player), Ct);
        var giftId = Gifts.GiftId("s", player);
        var old = await client.SessionAsync(Ct);
        await client.StartAccountSessionAsync(Ct);   // a login elsewhere
        var key = Guid.NewGuid();

        var fenced = await RefusedAsync(() => client.ClaimGiftsAsync(new GiftClaimRequest(Guid.NewGuid(), [giftId], old), Ct));
        var current = await client.SessionAsync(Ct, replaced: old);
        await client.ClaimGiftsAsync(new GiftClaimRequest(key, [giftId], current), Ct);
        var reused = await RefusedAsync(() => client.ClaimGiftsAsync(new GiftClaimRequest(key, [Guid.NewGuid()], current), Ct));
        var invalid = new[]
        {
            await RefusedAsync(() => client.ClaimGiftsAsync(new GiftClaimRequest(Guid.Empty, [giftId], current), Ct)),
            await RefusedAsync(() => client.ClaimGiftsAsync(new GiftClaimRequest(Guid.NewGuid(), [giftId], null), Ct)),
            await RefusedAsync(() => client.ClaimGiftsAsync(new GiftClaimRequest(Guid.NewGuid(), [], current), Ct)),
        };

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.AccountSessionReplaced), (fenced.StatusCode, fenced.ErrorCode));
        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (reused.StatusCode, reused.ErrorCode));
        Assert.All(invalid, r => Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.GiftInvalid), (r.StatusCode, r.ErrorCode)));
        Assert.Equal(25L, await GemsAsync(factory, player));
    }
}
