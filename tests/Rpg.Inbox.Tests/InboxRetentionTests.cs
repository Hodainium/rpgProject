using Microsoft.Extensions.DependencyInjection;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Retention;
using Rpg.Inbox.Tests.Infrastructure;
using static Rpg.Inbox.Tests.Infrastructure.EconomyFactsTopic;

namespace Rpg.Inbox.Tests;

/// <summary>
/// Spec data-retention DR15, DR6, 6.3: mail lives 30 days from its sending (<c>Inbox:MailExpiry</c>), read or not, claimed or not,
/// deleted or not. Past it, it is no longer shown or counted and the retention pass deletes it; each mail says when it expires
/// (<c>ExpiresAt</c>). A GiftSent handled past it (a late redrive) makes no mail. A fact redelivered after its processed row was
/// purged is skipped by the watermark.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class InboxRetentionTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private static async Task<InboxFactory> MigratedAsync(StackFixture stack)
    {
        var factory = await InboxFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        return factory;
    }

    [Fact]
    public async Task MailPast30Days_IsHiddenAndDeleted_WhateverItsState()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player(Name());
        Guid unread = Guid.NewGuid(), claimed = Guid.NewGuid(), deleted = Guid.NewGuid(), young = Guid.NewGuid();
        await factory.HandleAsync(Gift(player, unread, 5, "unread"), Gift(player, claimed, 5, "claimed"),
            Gift(player, deleted, 5, "deleted"), Gift(player, young, 5, "young"));
        await factory.ExecuteAsync("UPDATE inbox_mail SET read_at = now(), claimed_at = now() WHERE gift_id = $1", claimed);
        await factory.ExecuteAsync("UPDATE inbox_mail SET read_at = now(), deleted_at = now() WHERE gift_id = $1", deleted);
        await factory.ExecuteAsync("UPDATE inbox_mail SET created_at = now() - interval '30 days 1 minute' WHERE gift_id <> $1", young);
        await factory.ExecuteAsync("UPDATE inbox_mail SET created_at = now() - interval '29 days 23 hours' WHERE gift_id = $1", young);

        var shown = await client.GetInboxMailAsync(ct: Ct);
        var summary = await client.GetInboxSummaryAsync(Ct);
        var pass = await factory.Services.GetRequiredService<RetentionHost>().RunPassAsync(Ct);

        var mail = Assert.Single(shown.Mail);
        Assert.Equal(young, mail.GiftId);
        Assert.Equal(mail.CreatedAt.AddDays(30), mail.ExpiresAt);
        Assert.Equal((1, 1), (shown.Total, summary.MailTotal));
        Assert.Equal(3L, pass.Count("mail", RetentionResults.Deleted));
        Assert.Equal(young, await factory.ScalarAsync<Guid>("SELECT gift_id FROM inbox_mail"));
    }

    /// <summary>DR15: a GiftSent handled after its mail would have expired (a late redrive) is processed and makes no mail.</summary>
    [Fact]
    public async Task AGiftSentPastTheExpiry_MakesNoMail()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();

        var results = await factory.HandleAsync(Gift(player, Guid.NewGuid(), 5, occurredAt: DateTimeOffset.UtcNow.AddDays(-31)),
            Gift(player, Guid.NewGuid(), 5, occurredAt: DateTimeOffset.UtcNow.AddDays(-29)));

        Assert.Equal([InboxResults.Expired, InboxResults.Mail], results);
        Assert.Equal(1L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail"));
    }

    /// <summary>DR6, F5: redelivered after its processed row was purged, a fact is skipped by the watermark; the prompt is unchanged.</summary>
    [Fact]
    public async Task AFactRedeliveredAfterThePurge_IsSkippedByTheWatermark()
    {
        await using var factory = await MigratedAsync(stack);
        var player = Guid.NewGuid();
        var watermark = factory.Services.GetRequiredService<FactWatermark<InboxFactsHandler>>();
        var gift = Gift(player, Guid.NewGuid(), 5) with { Offset = 23, HighWatermark = 100, TopicId = "ZWNvbm9teS1mYWN0cy0wMg" };

        Assert.Equal([InboxResults.Mail], await factory.Handler.HandleBatchAsync([gift], watermark, Ct));
        await factory.ExecuteAsync("DELETE FROM inbox_processed_events");
        await factory.ExecuteAsync("DELETE FROM inbox_mail");   // the effect, gone too: only the watermark can stop a second one
        var again = await factory.Handler.HandleBatchAsync([gift], watermark, Ct);

        Assert.Equal([FactResults.Duplicate], again);
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_mail"));
        Assert.Equal(gift.TopicId, await factory.ScalarAsync<string>(   // spec topic-ids 6.3
            "SELECT topic_id FROM inbox_consumer_offsets WHERE topic = $1 AND partition = $2", gift.Topic, gift.Partition));
    }
}
