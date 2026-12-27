using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Inbox;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Retention;
using Rpg.Inbox.Tests.Infrastructure;
using static Rpg.Inbox.Tests.Infrastructure.EconomyFactsTopic;

namespace Rpg.Inbox.Tests;

/// <summary>
/// Spec player-inbox 2.2, 2.4, 2.5, 3.6 (slice 4e): the read API, the player's writes on their own rows only (F16, F17), the cap
/// (F18), the operators' text mail (F19) and the token rules (F22).
/// </summary>
[Collection(StackCollection.Name)]
public class InboxApiTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private static async Task<InboxFactory> MigratedAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var factory = await InboxFactory.CreateAsync(stack, settings);
        await factory.MigrateAsync();
        return factory;
    }

    private static async Task<GameServerApiException> RefusedAsync(Func<Task> call) =>
        await Assert.ThrowsAsync<GameServerApiException>(call);

    private static InboxMailSendRequest Send(string key, params Guid[] players) =>
        new(key, players, "Maintenance tonight", "The servers restart at 02:00.");

    [Fact]
    public async Task TheReads_RequireAToken()
    {
        await using var factory = await MigratedAsync(stack);
        using var http = factory.CreateClient();

        using var summary = await http.GetAsync("/api/v1/inbox/summary", Ct);
        using var prompts = await http.GetAsync("/api/v1/inbox/prompts", Ct);
        using var mail = await http.GetAsync("/api/v1/inbox/mail", Ct);

        Assert.All([summary, prompts, mail], response => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));
    }

    /// <summary>2.4: a new player has an empty inbox (no row is made by reading).</summary>
    [Fact]
    public async Task ANewPlayer_HasNothing()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, _) = factory.Player(Name());

        var summary = await client.GetInboxSummaryAsync(Ct);
        var mail = await client.GetInboxMailAsync(ct: Ct);

        Assert.Equal(new InboxSummaryResponse(0, 0, 0), summary);
        Assert.Empty((await client.GetInboxPromptsAsync(Ct)).Prompts);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_counts"));
        Assert.Equal((0, 0, 0, 100), (mail.Mail.Count, mail.Waiting, mail.Total, mail.Max));
    }

    /// <summary>2.4: mail newest first, limited; the counts cover all of it; read mail with no gift is no longer waiting.</summary>
    [Fact]
    public async Task Mail_NewestFirst_AndTheCounts()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player(Name());
        for (var i = 0; i < 3; i++)
        {
            await factory.HandleAsync(Gift(player, Guid.NewGuid(), 10 + i, $"Gift {i}"));
        }

        var two = await client.GetInboxMailAsync(2, ct: Ct);
        await client.MarkMailReadAsync(new([two.Mail[0].Id]), Ct);
        var after = await client.GetInboxMailAsync(ct: Ct);

        Assert.Equal(["Gift 2", "Gift 1"], two.Mail.Select(m => m.Title));
        Assert.Equal((3, 3), (two.Waiting, two.Total));
        Assert.Equal(3, after.Waiting);   // read but unclaimed: its gems still wait
        Assert.NotNull(after.Mail[0].ReadAt);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("x")]
    [InlineData("-1")]
    public async Task Mail_ABadLimit_Is400_1701(string limit)
    {
        await using var factory = await MigratedAsync(stack);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue(Name()).AccessToken);

        using var response = await http.GetAsync($"/api/v1/inbox/mail?limit={limit}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"errorCode\":{ApiErrors.InboxRequestInvalid}", await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>3.6: no ids, too many, or both ids and allReadAndClaimed: 400 1701.</summary>
    [Fact]
    public async Task TheWrites_CheckTheirIds_1701()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, _) = factory.Player(Name());
        var tooMany = Enumerable.Range(1, 101).Select(i => (long)i).ToList();

        var refusals = new[]
        {
            await RefusedAsync(() => client.AckInboxPromptsAsync(new([]), Ct)),
            await RefusedAsync(() => client.MarkMailReadAsync(new(tooMany), Ct)),
            await RefusedAsync(() => client.DeleteMailAsync(new(), Ct)),
            await RefusedAsync(() => client.DeleteMailAsync(new([1], AllReadAndClaimed: true), Ct)),
        };

        Assert.All(refusals, r => Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.InboxRequestInvalid), (r.StatusCode, r.ErrorCode)));
    }

    /// <summary>F16: another player's prompt and mail ids are ignored by ack, read and delete (204, nothing changed).</summary>
    [Fact]
    public async Task ForeignIds_AreIgnored()
    {
        await using var factory = await MigratedAsync(stack);
        var (_, alice) = factory.Player(Name() + "a");
        var (mallory, _) = factory.Player(Name() + "m");
        await factory.HandleAsync(Mark(alice, "b1", "boss.lich", 30), Gift(alice, Guid.NewGuid(), 25));
        await factory.ExecuteAsync("UPDATE inbox_mail SET read_at = now(), claimed_at = now() WHERE player_id = $1", alice);
        var promptId = await factory.ScalarAsync<long>("SELECT id FROM inbox_prompts WHERE player_id = $1", alice);
        var mailId = await factory.ScalarAsync<long>("SELECT id FROM inbox_mail WHERE player_id = $1", alice);
        await factory.ExecuteAsync("UPDATE inbox_mail SET read_at = NULL WHERE player_id = $1", alice);

        await mallory.AckInboxPromptsAsync(new([new(promptId, 1)]), Ct);
        await mallory.MarkMailReadAsync(new([mailId]), Ct);
        await mallory.DeleteMailAsync(new([mailId]), Ct);
        await mallory.DeleteMailAsync(new(AllReadAndClaimed: true), Ct);

        Assert.True(await factory.ScalarAsync<bool>("SELECT acked_at IS NULL FROM inbox_prompts WHERE id = $1", promptId));
        Assert.True(await factory.ScalarAsync<bool>("SELECT read_at IS NULL AND deleted_at IS NULL FROM inbox_mail WHERE id = $1", mailId));
    }

    /// <summary>
    /// Review: the mail list pages by id (before=), newest first, so a held gift older than the newest 100 waiting messages is
    /// still reached; the last page has no NextBefore.
    /// </summary>
    [Fact]
    public async Task Mail_Pages_ReachEveryMessage()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player(Name());
        var oldGift = Guid.NewGuid();
        await factory.HandleAsync(Gift(player, oldGift, 50, "the oldest"));
        await factory.HandleAsync(Enumerable.Range(0, 104).Select(i => Gift(player, Guid.NewGuid(), 1, $"m{i}")).ToArray());

        var seen = new List<InboxMailDto>();
        long? before = null;
        var pages = 0;
        do
        {
            var page = await client.GetInboxMailAsync(40, before, Ct);
            seen.AddRange(page.Mail);
            before = page.NextBefore;
            pages++;
        } while (before is not null);

        Assert.Equal(3, pages);
        Assert.Equal(105, seen.Count);
        Assert.Equal(seen.Select(m => m.Id).OrderDescending(), seen.Select(m => m.Id));
        Assert.Equal(oldGift, seen[^1].GiftId);
        Assert.NotNull((await client.GetInboxMailAsync(ct: Ct)).NextBefore);   // 105 waiting: the default page of 100 has more
    }

    [Fact]
    public async Task Mail_ABadCursor_Is400_1701()
    {
        await using var factory = await MigratedAsync(stack);
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue(Name()).AccessToken);

        using var response = await http.GetAsync("/api/v1/inbox/mail?before=abc", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"errorCode\":{ApiErrors.InboxRequestInvalid}", await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>
    /// Review: configured senders replace the defaults (the binder appends to an array's defaults; the Inbox binds into an empty
    /// one and falls back only when none are configured).
    /// </summary>
    [Fact]
    public async Task ConfiguredSenders_ReplaceTheDefaults()
    {
        await using var factory = await MigratedAsync(stack, new Dictionary<string, string?> { ["Inbox:Senders:0"] = "ops-team" });
        var (ops, _) = factory.Player(Name(), PlayerAuth.OpsAdminRole);
        var target = Guid.NewGuid();

        var refused = await RefusedAsync(() => ops.SendInboxMailAsync(Send("k1", target), Ct));   // "developers", a default
        var sent = await ops.SendInboxMailAsync(Send("k2", target) with { Sender = "ops-team" }, Ct);

        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.InboxSendInvalid), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(1, sent.Sent);
    }

    /// <summary>F17: unread or unclaimed mail is never deleted, by id or by Delete read; read and claimed mail is.</summary>
    [Fact]
    public async Task UnclaimedMail_IsNeverDeleted()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player(Name());
        Guid unread = Guid.NewGuid(), unclaimed = Guid.NewGuid(), done = Guid.NewGuid();
        await factory.HandleAsync(Gift(player, unread, 5, "unread"), Gift(player, unclaimed, 5, "unclaimed"), Gift(player, done, 5, "done"),
            Claim(player, done, 5));
        var mail = (await client.GetInboxMailAsync(ct: Ct)).Mail.ToDictionary(m => m.Title, m => m.Id);
        await client.MarkMailReadAsync(new([mail["unclaimed"]]), Ct);

        await client.DeleteMailAsync(new([mail["unread"], mail["unclaimed"]]), Ct);
        Assert.Equal(3, (await client.GetInboxMailAsync(ct: Ct)).Total);

        await client.DeleteMailAsync(new(AllReadAndClaimed: true), Ct);
        var left = await client.GetInboxMailAsync(ct: Ct);
        Assert.Equal(["unclaimed", "unread"], left.Mail.Select(m => m.Title));
        Assert.True(await factory.ScalarAsync<bool>("SELECT deleted_at IS NOT NULL FROM inbox_mail WHERE gift_id = $1", done));
    }

    /// <summary>F18, I12: past Inbox:MaxMail the oldest read and claimed mail goes; unread or unclaimed mail is kept even past it.</summary>
    [Fact]
    public async Task Cap_KeepsWhatWaits()
    {
        await using var factory = await MigratedAsync(stack, new Dictionary<string, string?> { ["Inbox:MaxMail"] = "3" });
        var (client, player) = factory.Player(Name());
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await factory.HandleAsync(Gift(player, first, 5, "1"), Claim(player, first, 5), Gift(player, second, 5, "2"), Claim(player, second, 5),
            Gift(player, Guid.NewGuid(), 5, "3"));

        await factory.HandleAsync(Gift(player, Guid.NewGuid(), 5, "4"));
        Assert.Equal(["4", "3", "2"], (await client.GetInboxMailAsync(ct: Ct)).Mail.Select(m => m.Title));

        await factory.HandleAsync(Gift(player, Guid.NewGuid(), 5, "5"), Gift(player, Guid.NewGuid(), 5, "6"));
        var kept = await client.GetInboxMailAsync(ct: Ct);
        Assert.Equal(["6", "5", "4", "3"], kept.Mail.Select(m => m.Title));   // over the cap: nothing left that may go
        Assert.Equal((4, 4), (kept.Waiting, kept.Total));
    }

    /// <summary>2.2, F19: an operator's text mail reaches each player once per request key; a repeat is alreadySent.</summary>
    [Fact]
    public async Task SendRepeated_IsIdempotent()
    {
        await using var factory = await MigratedAsync(stack);
        var (ops, _) = factory.Player(Name() + "ops", PlayerAuth.OpsAdminRole);
        var (alice, aliceId) = factory.Player(Name() + "a");
        var bob = Guid.NewGuid();

        var first = await ops.SendInboxMailAsync(Send("maint-1", aliceId, bob, bob), Ct);
        var again = await ops.SendInboxMailAsync(Send("maint-1", aliceId, bob), Ct);
        var other = await ops.SendInboxMailAsync(Send("maint-2", aliceId), Ct);

        Assert.Equal((2, 0), (first.Sent, first.AlreadySent));
        Assert.Equal((0, 2), (again.Sent, again.AlreadySent));
        Assert.Equal((1, 0), (other.Sent, other.AlreadySent));
        var mail = await alice.GetInboxMailAsync(ct: Ct);
        Assert.Equal(2, mail.Total);
        Assert.All(mail.Mail, m => Assert.Equal((0, (Guid?)null, "developers"), (m.Gems, m.GiftId, m.Sender)));
    }

    /// <summary>F27: the same request key with other text is refused (409 1407); nothing of that call is written.</summary>
    [Fact]
    public async Task SendKeyReused_WithOtherText_Is409()
    {
        await using var factory = await MigratedAsync(stack);
        var (ops, _) = factory.Player(Name() + "ops", PlayerAuth.OpsAdminRole);
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid();
        await ops.SendInboxMailAsync(Send("maint-3", alice), Ct);

        var refused = await RefusedAsync(() => ops.SendInboxMailAsync(Send("maint-3", alice, bob) with { Title = "Another title" }, Ct));

        Assert.Equal((HttpStatusCode.Conflict, ApiErrors.RequestKeyReused), (refused.StatusCode, refused.ErrorCode));
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail"));
    }

    /// <summary>2.2: the send needs ops-admin (403 1302) and a valid body (400 1702); nothing is sent when refused.</summary>
    [Fact]
    public async Task Send_RolesAndChecks()
    {
        await using var factory = await MigratedAsync(stack);
        var (player, _) = factory.Player(Name() + "p");
        var (economyAdmin, _) = factory.Player(Name() + "e", PlayerAuth.EconomyAdminRole);
        var (ops, _) = factory.Player(Name() + "o", PlayerAuth.OpsAdminRole);
        var target = Guid.NewGuid();

        var forbidden = new[]
        {
            await RefusedAsync(() => player.SendInboxMailAsync(Send("k", target), Ct)),
            await RefusedAsync(() => economyAdmin.SendInboxMailAsync(Send("k", target), Ct)),
        };
        var invalid = new[]
        {
            await RefusedAsync(() => ops.SendInboxMailAsync(Send("", target), Ct)),
            await RefusedAsync(() => ops.SendInboxMailAsync(Send("k"), Ct)),
            await RefusedAsync(() => ops.SendInboxMailAsync(Send("k", Guid.Empty), Ct)),
            await RefusedAsync(() => ops.SendInboxMailAsync(Send("k", target) with { Title = new string('t', 81) }, Ct)),
            await RefusedAsync(() => ops.SendInboxMailAsync(Send("k", target) with { Body = new string('b', 2001) }, Ct)),
            await RefusedAsync(() => ops.SendInboxMailAsync(Send("k", target) with { Sender = "the-ceo" }, Ct)),
            await RefusedAsync(() => ops.SendInboxMailAsync(Send("k", Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray()), Ct)),
        };

        Assert.All(forbidden, r => Assert.Equal((HttpStatusCode.Forbidden, ApiErrors.AdminRequired), (r.StatusCode, r.ErrorCode)));
        Assert.All(invalid, r => Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.InboxSendInvalid), (r.StatusCode, r.ErrorCode)));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail"));
    }

    /// <summary>F22, I11: a service client's token is no player's here (403 1304), whatever its roles.</summary>
    [Fact]
    public async Task AServiceClientsToken_IsRefused()
    {
        await using var factory = await MigratedAsync(stack);
        using var http = factory.Service("rpg-runs", PlayerAuth.OpsAdminRole);

        using var summary = await http.GetAsync("/api/v1/inbox/summary", Ct);
        using var send = await http.PostAsJsonAsync("/api/v1/admin/inbox/mail", Send("k", Guid.NewGuid()), RpgJson.Options, Ct);

        Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (summary.StatusCode, send.StatusCode));
        Assert.Contains($"\"errorCode\":{ApiErrors.ServiceAccountNotAPlayer}", await summary.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>
    /// I12, spec data-retention DR11: acknowledged prompts past Inbox:PromptRetention are deleted by the retention job's prompts
    /// rule; waiting ones and newer ones stay.
    /// </summary>
    [Fact]
    public async Task TheRetentionPass_DeletesOldAcknowledgedPrompts()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        await factory.HandleAsync(Mark(player, "b1", "a", 1), Mark(player, "b2", "b", 1), Mark(player, "b3", "c", 1));
        await factory.ExecuteAsync("UPDATE inbox_prompts SET acked_at = now() - interval '31 days' WHERE challenge_id = 'a'");
        await factory.ExecuteAsync("UPDATE inbox_prompts SET acked_at = now() - interval '1 day' WHERE challenge_id = 'b'");

        var pass = await factory.Services.GetRequiredService<RetentionHost>().RunPassAsync(Ct);

        Assert.Equal(1, pass.Count("prompts", RetentionResults.Deleted));
        Assert.Equal(2L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_prompts"));
    }
}
