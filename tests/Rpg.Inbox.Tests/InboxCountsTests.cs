using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Inbox;
using Rpg.GameServerApi.Tests.Infrastructure;
using Rpg.Hosting.Retention;
using Rpg.Inbox.Tests.Infrastructure;
using static Rpg.Inbox.Tests.Infrastructure.EconomyFactsTopic;

namespace Rpg.Inbox.Tests;

/// <summary>
/// Spec read-optimization RS17, 2.8, F14, F19: <c>inbox_counts</c> equals a fresh count after every kind of change, its version rises
/// with each, a repeat raises nothing, two changes at once lose neither, and a wrong count is corrected at the next start.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class InboxCountsTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Counted here from the rows, in words of its own: mail kept that is unread or holds gems to claim; prompts not acknowledged.</summary>
    private const string Wrong = """
        SELECT count(*) FROM (SELECT player_id FROM inbox_mail UNION SELECT player_id FROM inbox_prompts UNION SELECT player_id FROM inbox_counts) AS p
        LEFT JOIN inbox_counts AS c USING (player_id)
        WHERE COALESCE(c.mail_waiting, 0) <> (SELECT count(*) FROM inbox_mail AS m WHERE m.player_id = p.player_id AND m.deleted_at IS NULL
                AND NOT (m.read_at IS NOT NULL AND (m.gift_id IS NULL OR m.claimed_at IS NOT NULL)))
           OR COALESCE(c.prompts_waiting, 0) <> (SELECT count(*) FROM inbox_prompts AS q WHERE q.player_id = p.player_id AND q.acked_at IS NULL)
        """;

    private static async Task<InboxFactory> MigratedAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null)
    {
        var factory = await InboxFactory.CreateAsync(stack, settings);
        await factory.MigrateAsync();
        return factory;
    }

    private static async Task AssertCountsEqualTheRowsAsync(InboxFactory factory) =>
        Assert.Equal(0L, await factory.ScalarAsync<long>(Wrong));

    [Fact]
    public async Task EveryChange_RaisesTheVersion_AndCountsAgain()
    {
        await using var factory = await MigratedAsync(stack, new Dictionary<string, string?> { ["Inbox:MaxMail"] = "3" });
        var (client, player) = factory.Player("counts-" + Guid.NewGuid().ToString("N"));
        var (ops, _) = factory.Player("ops-" + Guid.NewGuid().ToString("N"), PlayerAuth.OpsAdminRole);
        Guid gift = Guid.NewGuid(), second = Guid.NewGuid();
        var mark = Mark(player, "b1", "boss.lich", 30);
        var version = 0L;

        async Task ChangeAsync(string what, Func<Task> change, int mail, int prompts, bool raises = true)
        {
            await change();
            var summary = await client.GetInboxSummaryAsync(Ct);
            Assert.True((mail, prompts) == (summary.MailWaiting, summary.PromptsWaiting), $"{what}: {summary}");
            Assert.True(version + (raises ? 1 : 0) == summary.Version, $"{what}: version {summary.Version} after {version}");
            version = summary.Version;
            await AssertCountsEqualTheRowsAsync(factory);
        }

        async Task<List<long>> MailIdsAsync() => [.. (await client.GetInboxMailAsync(ct: Ct)).Mail.Select(m => m.Id)];

        await ChangeAsync("two marks in one batch", () => factory.HandleAsync(mark, Mark(player, "b1", "boss.lich", 20, character: "cleric")), 0, 2);
        await ChangeAsync("a repeated mark", () => factory.HandleAsync(mark), 0, 2, raises: false);
        await ChangeAsync("an ignored fact", () => factory.HandleAsync(Credit(player, "admin_grant", 5)), 0, 2, raises: false);
        await ChangeAsync("a gift", () => factory.HandleAsync(Gift(player, gift, 5)), 1, 2);
        await ChangeAsync("operator mail", () => ops.SendInboxMailAsync(new("k1", [player], "Hello", "Text."), Ct), 2, 2);
        await ChangeAsync("the same operator mail", () => ops.SendInboxMailAsync(new("k1", [player], "Hello", "Text."), Ct), 2, 2, raises: false);
        await ChangeAsync("all mail read", async () => await client.MarkMailReadAsync(new(await MailIdsAsync()), Ct), 1, 2);
        await ChangeAsync("read again", async () => await client.MarkMailReadAsync(new(await MailIdsAsync()), Ct), 1, 2, raises: false);
        await ChangeAsync("the gift claimed", () => factory.HandleAsync(Claim(player, gift, 5)), 0, 2);
        await ChangeAsync("a claim with no mail yet", () => factory.HandleAsync(Claim(player, second, 5)), 0, 2, raises: false);
        await ChangeAsync("its mail, arriving claimed", () => factory.HandleAsync(Gift(player, second, 5)), 0, 2);
        await ChangeAsync("a gift past the cap", () => factory.HandleAsync(Gift(player, Guid.NewGuid(), 5)), 1, 2);
        await ChangeAsync("read mail deleted", () => client.DeleteMailAsync(new(AllReadAndClaimed: true), Ct), 1, 2);
        await ChangeAsync("nothing left to delete", () => client.DeleteMailAsync(new(AllReadAndClaimed: true), Ct), 1, 2, raises: false);
        await ChangeAsync("one prompt acknowledged", async () =>
        {
            var prompt = (await client.GetInboxPromptsAsync(Ct)).Prompts[0];
            await client.AckInboxPromptsAsync(new([new(prompt.Id, prompt.Version)]), Ct);
        }, 1, 1);
        await ChangeAsync("an acknowledgement of nothing", () => client.AckInboxPromptsAsync(new([new(1_000_000, 1)]), Ct), 1, 1, raises: false);
    }

    /// <summary>The redrive handles a parked fact in a transaction of its own, which counts too.</summary>
    [Fact]
    public async Task ARedrivenFact_IsCounted()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("redrive-" + Guid.NewGuid().ToString("N"));
        await using (var connection = await factory.Data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await factory.Handler.HandleAsync(connection, transaction, Mark(player, "b1", "boss.lich", 30), Ct);
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(new InboxSummaryResponse(0, 1, 1), await client.GetInboxSummaryAsync(Ct));
    }

    /// <summary>The retention pass: waiting mail it removes leaves the count; mail that no longer waited changes nothing.</summary>
    [Fact]
    public async Task ExpiredMail_LeavesTheCount()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("expired-" + Guid.NewGuid().ToString("N"));
        var (other, otherId) = factory.Player("done-" + Guid.NewGuid().ToString("N"));
        var claimed = Guid.NewGuid();
        await factory.HandleAsync(Gift(player, Guid.NewGuid(), 5), Gift(player, Guid.NewGuid(), 5, "young"), Gift(otherId, claimed, 5),
            Claim(otherId, claimed, 5));
        await factory.ExecuteAsync("UPDATE inbox_mail SET created_at = now() - interval '31 days' WHERE title <> 'young'");

        var pass = await factory.Services.GetRequiredService<RetentionHost>().RunPassAsync(Ct);

        Assert.Empty(pass.Failed);
        Assert.Equal(2L, pass.Count("mail", RetentionResults.Deleted));
        Assert.Equal(new InboxSummaryResponse(1, 0, 2), await client.GetInboxSummaryAsync(Ct));
        Assert.Equal(new InboxSummaryResponse(0, 0, 1), await other.GetInboxSummaryAsync(Ct));
        await AssertCountsEqualTheRowsAsync(factory);
    }

    /// <summary>F14: a second change waits for the first one's commit and then counts what it wrote.</summary>
    [Fact]
    public async Task ConcurrentChanges_CountsEqualTheRows()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("race-" + Guid.NewGuid().ToString("N"));
        await using var connection = await factory.Data.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await factory.Handler.HandleAsync(connection, transaction, Mark(player, "b1", "boss.lich", 30), Ct);

        var second = factory.HandleAsync(Mark(player, "b2", "boss.rat", 10));
        await Eventually.TrueAsync(() => factory.ScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')"),
            "the second change waits for the first");
        Assert.False(second.IsCompleted);
        await transaction.CommitAsync(Ct);
        await second;

        Assert.Equal(new InboxSummaryResponse(0, 2, 2), await client.GetInboxSummaryAsync(Ct));
    }

    /// <summary>2.8: batches over the same players in opposite orders lock the rows in one order, so none deadlocks.</summary>
    [Fact]
    public async Task OppositeBatches_BothCommit()
    {
        await using var factory = await MigratedAsync(stack);
        var players = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();

        for (var round = 0; round < 10; round++)
        {
            await Task.WhenAll(
                factory.HandleAsync([.. players.Select(p => Mark(p, $"a{round}", "boss.lich", 1))]),
                factory.HandleAsync([.. players.Reverse().Select(p => Mark(p, $"b{round}", "boss.lich", 1))]),
                factory.HandleAsync([.. players.Reverse().Select(p => Gift(p, Guid.NewGuid(), 1))]));
        }

        await AssertCountsEqualTheRowsAsync(factory);
        Assert.Equal((40L, 40L), (await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_counts WHERE version = 30"),
            await factory.ScalarAsync<long>("SELECT count(*) FROM inbox_counts WHERE mail_waiting = 10 AND prompts_waiting = 20")));
    }

    /// <summary>RS17: the poll answers from the stored row, whatever the rows say; the prompts are the caller's only, at most 100.</summary>
    [Fact]
    public async Task ThePoll_ReadsTheStoredRow_AndPromptsAreTheCallers()
    {
        await using var factory = await MigratedAsync(stack);
        var (client, player) = factory.Player("poll-" + Guid.NewGuid().ToString("N"));
        var (other, _) = factory.Player("other-" + Guid.NewGuid().ToString("N"));
        await factory.HandleAsync([.. Enumerable.Range(0, 103).Select(i => Mark(player, $"b{i}", $"boss.{i}", 1))]);

        var first = (await client.GetInboxPromptsAsync(Ct)).Prompts;
        await client.AckInboxPromptsAsync(new([.. first.Select(p => new InboxPromptAck(p.Id, p.Version))]), Ct);
        var rest = (await client.GetInboxPromptsAsync(Ct)).Prompts;

        Assert.Equal(100, first.Count);
        Assert.Equal(["boss.100", "boss.101", "boss.102"], rest.Select(p => p.ChallengeId));
        Assert.Empty((await other.GetInboxPromptsAsync(Ct)).Prompts);
        await factory.Services.GetRequiredService<InboxCountsCheck>().ExecuteTask!.WaitAsync(Ct);
        await factory.ExecuteAsync("UPDATE inbox_counts SET mail_waiting = 7, prompts_waiting = 8, version = 9 WHERE player_id = $1", player);
        Assert.Equal(new InboxSummaryResponse(7, 8, 9), await client.GetInboxSummaryAsync(Ct));
    }

    /// <summary>F19: what an older build (or SQL by hand) left uncounted is corrected at the next start; a right row is not touched.</summary>
    [Fact]
    public async Task AStart_CorrectsWrongCounts_AndLeavesRightOnes()
    {
        var database = await stack.NewDatabaseAsync();
        Guid right = Guid.NewGuid(), missing = Guid.NewGuid(), high = Guid.NewGuid();
        await using (var before = await InboxFactory.CreateAsync(stack, database: database))
        {
            await before.MigrateAsync();
            await before.HandleAsync([.. new[] { right, missing, high }.Select(p => Mark(p, "b1", "boss.lich", 1))]);
            await before.Services.GetRequiredService<InboxCountsCheck>().ExecuteTask!.WaitAsync(Ct);
            await before.ExecuteAsync("DELETE FROM inbox_counts WHERE player_id = $1", missing);
            await before.ExecuteAsync("UPDATE inbox_prompts SET acked_at = now() WHERE player_id = $1", high);
        }

        await using var after = await InboxFactory.CreateAsync(stack, database: database);
        await after.Services.GetRequiredService<InboxCountsCheck>().ExecuteTask!.WaitAsync(Ct);

        await AssertCountsEqualTheRowsAsync(after);
        Assert.Equal(1L, await after.ScalarAsync<long>("SELECT version FROM inbox_counts WHERE player_id = $1", right));
        Assert.Equal(2L, await after.ScalarAsync<long>("SELECT version FROM inbox_counts WHERE player_id = $1", high));
        Assert.Equal(0, await after.Services.GetRequiredService<InboxCountsCheck>().RunAsync(Ct));
    }

    /// <summary>3.2: migration 0005 counts the rows that are there already; a player with nothing waiting gets no row.</summary>
    [Fact]
    public async Task TheMigration_FillsTheCounts()
    {
        await using var data = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        async Task RunAsync(string sql)
        {
            await using var command = data.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(Ct);
        }

        foreach (var (_, sql) in InboxMigrations.Scripts.Where(s => string.CompareOrdinal(s.Name, "0005") < 0))
        {
            await RunAsync(sql);
        }

        Guid player = Guid.NewGuid(), done = Guid.NewGuid();
        await RunAsync($"""
            INSERT INTO inbox_mail (player_id, kind, sender, title, body, gift_id, source_key, created_at, read_at, claimed_at, deleted_at) VALUES
              ('{player}', 'message', 's', 'unread', '', NULL, '1', now(), NULL, NULL, NULL),
              ('{player}', 'message', 's', 'read', '', NULL, '2', now(), now(), NULL, NULL),
              ('{player}', 'gift', 's', 'unclaimed', '', gen_random_uuid(), '3', now(), now(), NULL, NULL),
              ('{done}', 'gift', 's', 'claimed', '', gen_random_uuid(), '1', now(), now(), now(), NULL),
              ('{done}', 'message', 's', 'deleted', '', NULL, '2', now(), NULL, NULL, now());
            INSERT INTO inbox_prompts (player_id, kind, challenge_id, weekly, gems, source_key, created_at, acked_at) VALUES
              ('{player}', 'challenge_reward', 'a', false, 1, '1', now(), NULL),
              ('{player}', 'challenge_reward', 'b', false, 1, '2', now(), now()),
              ('{done}', 'challenge_reward', 'a', false, 1, '1', now(), now())
            """);

        await RunAsync(InboxMigrations.Scripts.Single(s => s.Name.StartsWith("0005", StringComparison.Ordinal)).Sql);

        await using var select = data.CreateCommand("SELECT player_id, mail_waiting, prompts_waiting, version FROM inbox_counts");
        await using var reader = await select.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal((player, 2, 1, 1L), (reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3)));
        Assert.False(await reader.ReadAsync(Ct));
    }
}
