using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Inbox;

namespace Rpg.Inbox;

/// <summary>
/// The Inbox's reads and the player's writes (spec player-inbox 2.4, 2.5, I12), each on its own indexed rows; a write that changed
/// something counts again in its transaction (<see cref="InboxCounts"/>). A
/// player only ever touches their own rows: every statement is filtered by the caller's id, so a foreign id is ignored (F16).
/// </summary>
public sealed class InboxStore(NpgsqlDataSource dataSource, InboxMigrations migrations, IOptions<InboxOptions> options, TimeProvider clock)
{
    public const int MaxIds = 100;

    /// <summary>As many as one acknowledgement takes ("OK to all").</summary>
    public const int MaxPrompts = MaxIds;

    /// <summary>Read and (for a gift) claimed: the only mail that may be deleted. The rest waits (<see cref="InboxCounts.WaitingMail"/>).</summary>
    private const string Done = "(read_at IS NOT NULL AND (gift_id IS NULL OR claimed_at IS NOT NULL))";

    /// <summary>
    /// Spec data-retention DR15: mail older than <c>Inbox:MailExpiry</c> is gone for the player at once, though the retention job may
    /// delete it up to one interval later. Compared with the <c>$expired</c> parameter (<see cref="ExpiredBefore"/>).
    /// </summary>
    private DateTimeOffset ExpiredBefore => (clock.GetUtcNow() - options.Value.MailExpiry).ToUniversalTime();

    /// <summary>What the main menu polls (spec read-optimization RS17): the player's one row of <c>inbox_counts</c>; none: zeros.</summary>
    public async Task<InboxSummaryResponse> SummaryAsync(Guid playerId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var select = dataSource.CreateCommand(
            "SELECT mail_waiting, prompts_waiting, version FROM inbox_counts WHERE player_id = $1");
        select.Parameters.Add(new NpgsqlParameter { Value = playerId });
        await using var reader = await select.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new InboxSummaryResponse(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2))
            : new InboxSummaryResponse(0, 0, 0);
    }

    /// <summary>The waiting prompts, oldest first, at most <see cref="MaxPrompts"/>.</summary>
    public async Task<InboxPromptsResponse> PromptsAsync(Guid playerId, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var prompts = new List<InboxPromptDto>();
        await using var select = dataSource.CreateCommand(
            """
            SELECT id, challenge_id, tier, tier_count, weekly, gems, created_at, version, daily,
                   CASE WHEN cardinality(characters) = 1 THEN characters[1] END
            FROM inbox_prompts
            WHERE player_id = $1 AND acked_at IS NULL ORDER BY id LIMIT $2
            """);
        select.Parameters.Add(new NpgsqlParameter { Value = playerId });
        select.Parameters.Add(new NpgsqlParameter { Value = MaxPrompts });
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            prompts.Add(new InboxPromptDto(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.GetBoolean(4), reader.GetInt32(5),
                reader.GetFieldValue<DateTimeOffset>(6), reader.GetInt64(7), reader.GetBoolean(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return new InboxPromptsResponse(prompts);
    }

    /// <summary>A page of mail, newest first, older than <paramref name="before"/> (null: from the newest); one row more is read to
    /// know whether another page follows.</summary>
    public async Task<InboxMailResponse> MailAsync(Guid playerId, int limit, long? before, int max, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var mail = new List<InboxMailDto>();
        await using (var select = dataSource.CreateCommand(
                         """
                         SELECT id, sender, title, body, gems, gift_id, created_at, read_at, claimed_at FROM inbox_mail
                         WHERE player_id = $1 AND deleted_at IS NULL AND created_at > $4 AND ($3::bigint IS NULL OR id < $3)
                         ORDER BY id DESC LIMIT $2
                         """))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = playerId });
            select.Parameters.Add(new NpgsqlParameter { Value = limit + 1 });
            select.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Bigint, Value = (object?)before ?? DBNull.Value });
            select.Parameters.Add(new NpgsqlParameter { Value = ExpiredBefore });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                mail.Add(new InboxMailDto(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetFieldValue<DateTimeOffset>(6),
                    reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                    reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                    reader.GetFieldValue<DateTimeOffset>(6) + options.Value.MailExpiry));
            }
        }

        long? next = null;
        if (mail.Count > limit)
        {
            mail.RemoveAt(limit);
            next = mail[^1].Id;
        }

        var (waiting, total) = await CountsAsync(playerId, ct);
        return new InboxMailResponse(mail, waiting, total, max, next);
    }

    private async Task<(int Waiting, int Total)> CountsAsync(Guid playerId, CancellationToken ct)
    {
        await using var count = dataSource.CreateCommand(
            $"SELECT count(*) FILTER (WHERE {InboxCounts.WaitingMail}), count(*) FROM inbox_mail WHERE player_id = $1 AND deleted_at IS NULL AND created_at > $2");
        count.Parameters.Add(new NpgsqlParameter { Value = playerId });
        count.Parameters.Add(new NpgsqlParameter { Value = ExpiredBefore });
        await using var reader = await count.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return ((int)reader.GetInt64(0), (int)reader.GetInt64(1));
    }

    /// <summary>
    /// Acknowledges the caller's waiting prompts among <paramref name="prompts"/>, each only at the version the player saw: one
    /// changed since stays waiting (optimistic concurrency; no fact changes a prompt since spec read-optimization RS24). Returns how
    /// many were acknowledged.
    /// </summary>
    public async Task<int> AckPromptsAsync(Guid playerId, IReadOnlyList<InboxPromptAck> prompts, DateTimeOffset now, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = new NpgsqlCommand(
            """
            UPDATE inbox_prompts AS p SET acked_at = $4
            FROM unnest($2::bigint[], $3::bigint[]) AS seen (id, version)
            WHERE p.player_id = $1 AND p.id = seen.id AND p.version = seen.version AND p.acked_at IS NULL
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = playerId });
        command.Parameters.Add(new NpgsqlParameter { Value = prompts.Select(p => p.Id).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = prompts.Select(p => p.Version).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
        return await ChangeAsync(command, playerId, ct);
    }

    /// <summary>Runs one write of the player's and, when it changed a row, counts again, in one transaction.</summary>
    private async Task<int> ChangeAsync(NpgsqlCommand command, Guid playerId, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        command.Connection = connection;
        command.Transaction = transaction;
        var changed = await command.ExecuteNonQueryAsync(ct);
        if (changed > 0)
        {
            await InboxCounts.RecountAsync(connection, transaction, [playerId], ct);
        }

        await transaction.CommitAsync(ct);
        return changed;
    }

    /// <summary>Marks the caller's unread mail among <paramref name="ids"/> read; returns how many.</summary>
    public Task<int> MarkReadAsync(Guid playerId, IReadOnlyList<long> ids, DateTimeOffset now, CancellationToken ct) =>
        UpdateAsync("UPDATE inbox_mail SET read_at = $3 WHERE player_id = $1 AND id = ANY($2) AND read_at IS NULL AND deleted_at IS NULL",
            playerId, ids, now, ct);

    /// <summary>
    /// Deletes (softly) the caller's read and claimed mail among <paramref name="ids"/>, or all of it when null (Delete read).
    /// Unread or unclaimed mail is never deleted (F17).
    /// </summary>
    public Task<int> DeleteAsync(Guid playerId, IReadOnlyList<long>? ids, DateTimeOffset now, CancellationToken ct) =>
        UpdateAsync($"UPDATE inbox_mail SET deleted_at = $3 WHERE player_id = $1 AND ($2::bigint[] IS NULL OR id = ANY($2)) AND deleted_at IS NULL AND {Done}",
            playerId, ids, now, ct);

    private async Task<int> UpdateAsync(string sql, Guid playerId, IReadOnlyList<long>? ids, DateTimeOffset now, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var command = new NpgsqlCommand(sql);
        command.Parameters.Add(new NpgsqlParameter { Value = playerId });
        command.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint, Value = (object?)ids?.ToArray() ?? DBNull.Value,
        });
        command.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
        return await ChangeAsync(command, playerId, ct);
    }

    /// <summary>
    /// Spec player-inbox 2.2: text-only mail to each player, once per request key (<c>source_key admin:{requestKey}</c>), in one
    /// transaction. Returns (sent, alreadySent, the mail the cap deleted), or null when the key was used before with other text
    /// (an idempotency key names one request; nothing is written).
    /// </summary>
    public async Task<(int Sent, int AlreadySent, int Capped)?> SendAsync(InboxMailSendRequest request, int maxMail, DateTimeOffset now,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        var sent = new List<Guid>();
        var already = 0;
        var capped = 0;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var playerId in request.PlayerIds.Distinct().Order())
        {
            await using (var insert = new NpgsqlCommand(
                             """
                             INSERT INTO inbox_mail (player_id, kind, sender, title, body, gems, source_key, created_at)
                             VALUES ($1, $2, $3, $4, $5, 0, $6, $7) ON CONFLICT DO NOTHING
                             """, connection, transaction))
            {
                foreach (var value in new object[] { playerId, InboxMailKinds.Message, request.Sender, request.Title, request.Body,
                             $"admin:{request.RequestKey}", now.ToUniversalTime() })
                {
                    insert.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                if (await insert.ExecuteNonQueryAsync(ct) == 0)
                {
                    if (!await SameMessageAsync(connection, transaction, playerId, request, ct))
                    {
                        return null;   // the transaction is disposed uncommitted
                    }

                    already++;
                    continue;
                }
            }

            sent.Add(playerId);
            capped += await ApplyCapAsync(connection, transaction, playerId, maxMail, now, ct);
        }

        await InboxCounts.RecountAsync(connection, transaction, sent, ct);
        await transaction.CommitAsync(ct);
        return (sent.Count, already, capped);
    }

    private static async Task<bool> SameMessageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId,
        InboxMailSendRequest request, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            "SELECT title = $3 AND body = $4 AND sender = $5 FROM inbox_mail WHERE player_id = $1 AND source_key = $2",
            connection, transaction);
        foreach (var value in new object[] { playerId, $"admin:{request.RequestKey}", request.Title, request.Body, request.Sender })
        {
            select.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await select.ExecuteScalarAsync(ct) is true;
    }

    /// <summary>
    /// I12, F18: past <paramref name="maxMail"/> kept messages, the oldest read and claimed ones are deleted (softly); unread or
    /// unclaimed mail is never removed by the cap, so a player can briefly hold more. Returns how many were deleted.
    /// </summary>
    public static async Task<int> ApplyCapAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid playerId, int maxMail,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var cap = new NpgsqlCommand(
            $"""
            UPDATE inbox_mail SET deleted_at = $3 WHERE id IN (
              SELECT id FROM inbox_mail WHERE player_id = $1 AND deleted_at IS NULL AND {Done} ORDER BY id
              LIMIT GREATEST(0, (SELECT count(*) FROM inbox_mail WHERE player_id = $1 AND deleted_at IS NULL) - $2))
            """, connection, transaction);
        cap.Parameters.Add(new NpgsqlParameter { Value = playerId });
        cap.Parameters.Add(new NpgsqlParameter { Value = (long)maxMail });
        cap.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
        return await cap.ExecuteNonQueryAsync(ct);
    }
}
