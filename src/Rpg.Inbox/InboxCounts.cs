using Npgsql;

namespace Rpg.Inbox;

/// <summary>What one transaction did to the inbox: whose counts to take again before the commit, and the mail the cap deleted.</summary>
public sealed class InboxChanges
{
    /// <summary>The players whose rows changed (a repeat that changed nothing adds none).</summary>
    public HashSet<Guid> Players { get; } = [];

    /// <summary>For <c>rpg_inbox_mail_deleted_total</c>, after the commit.</summary>
    public int Capped { get; set; }
}

/// <summary>
/// Spec read-optimization RS17, 2.8: <c>inbox_counts</c>, the one row per player the main menu polls. Every transaction that changes
/// prompts or mail calls <see cref="RecountAsync"/> last, after all its row writes.
/// </summary>
public static class InboxCounts
{
    /// <summary>Unread, or with gems not claimed yet. The predicate of the index <c>inbox_mail_waiting</c>, word for word.</summary>
    public const string WaitingMail =
        "deleted_at IS NULL AND (read_at IS NULL OR (gift_id IS NOT NULL AND claimed_at IS NULL))";

    /// <summary>
    /// Raises each player's version, which locks the row, and then counts what waits. Two statements: the second one's snapshot is
    /// taken once the lock is held, so of two changes at once the later counts what the first committed (F14). Rows are locked in
    /// Postgres' uuid order, and nobody waits for a prompt or mail row while holding one, so two changes never deadlock here.
    /// </summary>
    public static async Task RecountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<Guid> players,
        CancellationToken ct)
    {
        if (players.Count == 0)
        {
            return;
        }

        var ids = players.ToArray();
        await using (var raise = new NpgsqlCommand(
                         """
                         INSERT INTO inbox_counts (player_id, mail_waiting, prompts_waiting, version)
                         SELECT DISTINCT id, 0, 0, 1 FROM unnest($1::uuid[]) AS id ORDER BY id
                         ON CONFLICT (player_id) DO UPDATE SET version = inbox_counts.version + 1
                         """, connection, transaction))
        {
            raise.Parameters.Add(new NpgsqlParameter { Value = ids });
            await raise.ExecuteNonQueryAsync(ct);
        }

        await using var count = new NpgsqlCommand(
            $"""
            UPDATE inbox_counts AS c SET
              mail_waiting = (SELECT count(*) FROM inbox_mail AS m WHERE m.player_id = c.player_id AND {WaitingMail}),
              prompts_waiting = (SELECT count(*) FROM inbox_prompts AS p WHERE p.player_id = c.player_id AND p.acked_at IS NULL)
            WHERE c.player_id = ANY($1)
            """, connection, transaction);
        count.Parameters.Add(new NpgsqlParameter { Value = ids });
        await count.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>
/// Spec read-optimization 2.8, F19: at every start, in the background, the counts that do not match the rows are taken again. Only
/// writes that did not go through this code (an older build, SQL by hand) can leave one. Retried until one pass succeeds.
/// </summary>
public sealed class InboxCountsCheck(NpgsqlDataSource dataSource, InboxMigrations migrations, ILogger<InboxCountsCheck> logger)
    : BackgroundService
{
    private const int BatchSize = 500;
    private const int ScanTimeoutSeconds = 300;   // it reads every waiting row once, as a migration may
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Inbox counts not checked ({Message}); retrying in {Interval}", ex.Message, RetryInterval);
                await Task.Delay(RetryInterval, stoppingToken);
            }
            catch (Exception)
            {
                return;   // stopping: the next start checks again
            }
        }
    }

    /// <summary>One pass; returns how many players' counts were wrong (and are right now).</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var wrong = new List<Guid>();
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        // One statement, so one snapshot: a change commits its rows and its counts together and never looks wrong here.
        await using (var select = new NpgsqlCommand(
                         $"""
                         SELECT player_id FROM (
                           SELECT player_id, sum(mail) AS mail, sum(prompts) AS prompts FROM (
                             SELECT player_id, count(*) AS mail, 0 AS prompts FROM inbox_mail WHERE {InboxCounts.WaitingMail} GROUP BY player_id
                             UNION ALL
                             SELECT player_id, 0, count(*) FROM inbox_prompts WHERE acked_at IS NULL GROUP BY player_id) AS one
                           GROUP BY player_id) AS waiting
                         FULL JOIN inbox_counts AS c USING (player_id)
                         WHERE COALESCE(waiting.mail, 0) <> COALESCE(c.mail_waiting, 0)
                            OR COALESCE(waiting.prompts, 0) <> COALESCE(c.prompts_waiting, 0)
                         ORDER BY player_id
                         """, connection) { CommandTimeout = ScanTimeoutSeconds })
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                wrong.Add(reader.GetGuid(0));
            }
        }

        foreach (var batch in wrong.Chunk(BatchSize))
        {
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await InboxCounts.RecountAsync(connection, transaction, batch, ct);
            await transaction.CommitAsync(ct);
        }

        if (wrong.Count > 0)
        {
            logger.LogWarning("Inbox counts corrected for {Players} players: their rows were changed without counting them", wrong.Count);
        }

        return wrong.Count;
    }
}
