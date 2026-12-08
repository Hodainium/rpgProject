using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Economy;
using Rpg.Economy.Cards;

namespace Rpg.EconomyApi;

/// <summary>
/// What Runs answered about a run (the orphan check, spec economy-split E8): it is still in progress (Active or Verifying), it has
/// ended (its RunEnded is only late), there is no such run, or Runs cannot say.
/// </summary>
public enum RunLookup { Exists, Ended, NotFound, Unavailable }

/// <summary>Economy's own service token (client <c>rpg-economy</c>, role <c>runs-status</c>; spec economy-split E11).</summary>
public sealed class RunsTokens(IHttpClientFactory clients, IOptions<RunsOptions> options, TimeProvider clock)
    : ClientCredentialsTokens(clients, () => new ClientCredentials(options.Value.TokenEndpoint, options.Value.ClientId,
        options.Value.ClientSecret), clock);

/// <summary>
/// Asks Runs whether a run exists: <c>GET /internal/v1/runs/{runId}</c> (spec economy-split 3.3). Only a 404 that is Runs' own
/// answer (a problem naming the run) means "no such run"; a bare 404 (a wrong base address, an API without the route), any
/// other status, a timeout or a token failure is <see cref="RunLookup.Unavailable"/>, never a reason to drop a lock.
/// </summary>
public class RunsClient(IHttpClientFactory clients, RunsTokens tokens, IOptions<RunsOptions> options, ILogger<RunsClient> logger)
{
    public const string HttpClientName = "runs";

    public virtual async Task<RunLookup> LookUpAsync(Guid runId, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.Value.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                new Uri(new Uri(options.Value.BaseUrl.TrimEnd('/') + "/"), $"internal/v1/runs/{runId:D}"));
            if (await tokens.GetAsync(timeout.Token) is { } token)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK when await response.Content.ReadFromJsonAsync<RunStatusResponse>(RpgJson.Options, timeout.Token)
                    is { } run && run.RunId == runId:
                    // Ended only for a status whose RunEnded Runs writes (one list, RunEndedStatuses): its late fact is then a no-op.
                    return RunEndedStatuses.All.Contains(run.Status) ? RunLookup.Ended : RunLookup.Exists;
                case HttpStatusCode.NotFound when await IsRunsAnswerAsync(response, runId, timeout.Token):
                    return RunLookup.NotFound;
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    tokens.Forget();
                    break;
            }

            logger.LogWarning("Runs answered {Status} for run {RunId}: the lock is kept", (int)response.StatusCode, runId);
            return RunLookup.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException
                                       or JsonException or TokenException or InvalidOperationException or NotSupportedException
                                   && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Runs could not be asked about run {RunId}: {Message}", runId, ex.Message);
            return RunLookup.Unavailable;
        }
    }

    /// <summary>Runs' 404 is a problem whose <c>runId</c> extension names the run asked about.</summary>
    private static async Task<bool> IsRunsAnswerAsync(HttpResponseMessage response, Guid runId, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/problem+json")
        {
            return false;
        }

        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return body.RootElement.ValueKind == JsonValueKind.Object && body.RootElement.TryGetProperty("runId", out var id) && id.ValueKind == JsonValueKind.String
               && Guid.TryParse(id.GetString(), out var named) && named == runId;
    }
}

/// <summary>
/// Spec economy-split E8, E13: the account row is <c>accounts</c>, and the run that holds the cards is the player's newest open
/// <c>run_locks</c> row (one per run since PR 4b: taken by its run-start call, released only by its own run's <c>RunEnded</c>; a
/// card acquired at or before any open lock is held, which is the newest one's rule). Economy cannot tell
/// an Active run from a Verifying one, so an open lock reads as <c>Active</c> (user 2026-12-07; the abandon's 409 1410 covers a
/// run being verified).
/// <para><b>The orphan check</b> (<see cref="CheckOrphanAsync"/>) runs before a dust takes the account lock, never inside its
/// transaction: a lock whose <c>RunStarted</c> has not arrived within <see cref="RunsOptions.OrphanAfter"/>, and that would hold
/// the card, is checked with Runs. Runs' 404 (an orphan: Runs failed after Economy answered, F12) or an ended run (its
/// <c>RunEnded</c> is late) releases it; a run in progress confirms it (asked once); Runs unreachable refuses the dust (F13, the
/// safe side). Each outcome is written in a statement of its own, guarded by the run id, so nothing waits on the HTTP call and a
/// start that replaced the lock meanwhile is never touched. Inside the dust's transaction the lock is only read: one still
/// unconfirmed there (a race with a new start) simply holds.</para>
/// <para><b>A run that just ended</b> (review 4b, user 2026-12-07): every other open lock that would refuse the dust is asked
/// about too, and released only when Runs reports a status of <see cref="RunEndedStatuses"/> (Cancel run, then the same dust,
/// before the run's RunEnded arrives); Runs unreachable keeps it, so the dust is the usual 1403.</para>
/// </summary>
public sealed class EconomyAccounts(NpgsqlDataSource dataSource, RunsClient runs, IOptions<RunsOptions> options,
    EconomyMetrics metrics, ILogger<EconomyAccounts> logger) : AccountSchema
{
    public const string ActiveStatus = "Active";

    public override string AccountsTable => "accounts";

    /// <summary>Spec economy-split E15: every account action writes its fact to Economy's outbox.</summary>
    public override string? FactsOutbox => EconomyFactWriter.OutboxTable;

    public override async Task<HeldRun?> HeldRunAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid playerId,
        CancellationToken ct)
    {
        // Review (4b): the hold time is the newest open lock's (a card acquired at or before any open lock is held), but the run
        // named is the newest confirmed one (its RunStarted arrived), so an orphan from a start Runs never wrote is not shown as
        // the player's run; an unconfirmed lock is named only when no confirmed one is open (a first start, seconds old).
        await using var select = new NpgsqlCommand(
            """
            SELECT (SELECT run_id FROM run_locks WHERE player_id = $1 AND ended_at IS NULL
                    ORDER BY (started_seen_at IS NOT NULL) DESC, locked_at DESC, run_id DESC LIMIT 1),
                   (SELECT max(locked_at) FROM run_locks WHERE player_id = $1 AND ended_at IS NULL)
            """, connection, transaction);
        select.Parameters.Add(new NpgsqlParameter { Value = playerId });
        await using var reader = await select.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && !reader.IsDBNull(0)
            ? new HeldRun(reader.GetGuid(0), ActiveStatus, reader.GetFieldValue<DateTimeOffset>(1))
            : null;
    }

    /// <summary>
    /// Before a dust of <paramref name="cardId"/>: checks an unconfirmed old lock that would hold the card. Throws
    /// <see cref="RunsUnavailableException"/> when Runs cannot say (the dust is refused 503 1501). Only for the account's
    /// current <paramref name="session"/>: a request the store will refuse 1412 never asks Runs (review, 4a).
    /// </summary>
    public async Task CheckOrphanAsync(Guid playerId, string cardId, long? session, CancellationToken ct)
    {
        // Every open lock that would refuse this dust (one per run since PR 4b), oldest first, and whether it is an orphan
        // candidate (unconfirmed and older than OrphanAfter) or a lock whose run may simply have ended a moment ago (review 4b:
        // a Cancel run, then the same dust, before the run's RunEnded has come through Kafka).
        var locks = new List<(Guid RunId, bool Orphan)>();
        await using (var select = dataSource.CreateCommand(
            """
            SELECT l.run_id, l.started_seen_at IS NULL AND l.locked_at < clock_timestamp() - $3 FROM run_locks l
            JOIN card_holdings h ON h.player_id = l.player_id AND h.card_id = $2 AND h.acquired_at <= l.locked_at
            JOIN accounts a ON a.player_id = l.player_id AND ($4::bigint IS NULL OR a.account_session = $4)
            WHERE l.player_id = $1 AND l.ended_at IS NULL
            ORDER BY l.locked_at
            """))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = playerId });
            select.Parameters.Add(new NpgsqlParameter { Value = cardId });
            select.Parameters.Add(new NpgsqlParameter { Value = options.Value.OrphanAfter, NpgsqlDbType = NpgsqlDbType.Interval });
            select.Parameters.Add(new NpgsqlParameter { Value = (object?)session ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                locks.Add((reader.GetGuid(0), reader.GetBoolean(1)));
            }
        }

        // None: no lock holds this card (or a stale session's dust, refused 1412 anyway): nothing to ask.
        foreach (var (runId, orphan) in locks)
        {
            if (orphan)
            {
                await CheckOneAsync(playerId, runId, ct);
            }
            else
            {
                await CheckEndedAsync(playerId, runId, ct);
            }
        }
    }

    /// <summary>
    /// Review 4b (user 2026-12-07): a confirmed or young lock that would refuse the dust is released when Runs says its run has
    /// ended (a status of <see cref="RunEndedStatuses"/>: its RunEnded is written, and arrives later as a no-op). Anything else,
    /// Runs unreachable included, keeps it: the dust is then the usual 1403.
    /// </summary>
    private async Task CheckEndedAsync(Guid playerId, Guid runId, CancellationToken ct)
    {
        var answer = await runs.LookUpAsync(runId, ct);
        if (answer == RunLookup.Ended && await SetAsync("ended_at", playerId, runId, ct))
        {
            metrics.OrphanCheck("released_ended");
            logger.LogInformation("Run lock of {Player} released early: run {RunId} has ended in Runs (its RunEnded is on its way)",
                playerId, runId);
        }
        else if (answer != RunLookup.Ended)
        {
            metrics.OrphanCheck(answer == RunLookup.Unavailable ? "ended_check_unavailable" : "ended_check_kept");
        }
    }

    private async Task CheckOneAsync(Guid playerId, Guid runId, CancellationToken ct)
    {
        var answer = await runs.LookUpAsync(runId, ct);
        switch (answer)
        {
            case RunLookup.NotFound or RunLookup.Ended:
                var outcome = answer == RunLookup.Ended ? "ended" : "dropped";
                if (await SetAsync("ended_at", playerId, runId, ct))
                {
                    metrics.OrphanCheck(outcome);
                    logger.LogInformation("Run lock of {Player} released: run {RunId} is {State} in Runs (spec economy-split E8, F12)",
                        playerId, runId, answer == RunLookup.Ended ? "over" : "unknown");
                }

                break;
            case RunLookup.Unavailable:
                metrics.OrphanCheck("runs_unavailable");
                throw new RunsUnavailableException("Runs cannot be reached");
            default:
                // The run exists; its RunStarted is only late. Confirmed for good, so the next dust does not ask again.
                if (await SetAsync("started_seen_at", playerId, runId, ct))
                {
                    metrics.OrphanCheck("kept");
                }

                break;
        }
    }

    /// <summary>One guarded statement (autocommit): only the lock of that very run, only once. True when it changed the row.</summary>
    private async Task<bool> SetAsync(string column, Guid playerId, Guid runId, CancellationToken ct)
    {
        await using var update = dataSource.CreateCommand(
            $"UPDATE run_locks SET {column} = clock_timestamp() WHERE player_id = $1 AND run_id = $2 AND {column} IS NULL AND ended_at IS NULL");
        update.Parameters.Add(new NpgsqlParameter { Value = playerId });
        update.Parameters.Add(new NpgsqlParameter { Value = runId });
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }
}

/// <summary>Runs could not say whether a run lock is an orphan (spec economy-split F13): the dust is refused, the safe side.</summary>
public sealed class RunsUnavailableException(string message) : Exception(message);

public enum RunStartOutcome { Locked, Replayed, SessionReplaced, CharacterLocked, RunIdReused }

/// <summary>A run-start call's outcome: the pool (Locked, Replayed), or the refusal's detail and the current session.</summary>
public sealed record RunStartResult(RunStartOutcome Outcome, RunStartCheckResponse? Response = null, string? Detail = null,
    long? CurrentSession = null);

/// <summary>
/// The internal calls Runs makes (spec economy-split E7, E10): the run start (fence, ownership, pool and the run lock in one
/// transaction under the account lock) and the session fence of an abandon. Their ordering against a dust is the account lock
/// (F15): a dust first takes the card out of the pool; a start first locks the card.
/// </summary>
public sealed class RunLocks(NpgsqlDataSource dataSource, EconomyMigrations migrations, AccountSchema schema, EconomyMetrics metrics)
{
    public async Task<RunStartResult> StartAsync(Guid playerId, RunStartCheckRequest request, DateTimeOffset now, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var result = await StartCoreAsync(playerId, request, now, ct);
        metrics.RunStartCheck(result.Outcome switch
        {
            RunStartOutcome.Locked => "locked",
            RunStartOutcome.Replayed => "replayed",
            RunStartOutcome.SessionReplaced => "session_replaced",
            RunStartOutcome.RunIdReused => "run_id_reused",
            _ => "character_locked",
        }, watch.Elapsed);
        return result;
    }

    private async Task<RunStartResult> StartCoreAsync(Guid playerId, RunStartCheckRequest request, DateTimeOffset now,
        CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Exec(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct, "acct:" + playerId.ToString("D"));
        await Exec(connection, transaction,
            // An account a payout or an admin grant made first has no name yet (review): the first run start that knows it fills it.
            """
            INSERT INTO accounts (player_id, display_name, created_at) VALUES ($1, $2, $3)
            ON CONFLICT (player_id) DO UPDATE SET display_name = EXCLUDED.display_name
              WHERE accounts.display_name = '' AND EXCLUDED.display_name <> ''
            """,
            ct, playerId, request.DisplayName ?? "", now.ToUniversalTime());

        // Idempotent by run id (3.3): a retried call (Runs timed out on the first answer) gets the pool that call locked,
        // whatever the session is now: the first call was fenced when it was made.
        await using (var replay = Cmd(connection, transaction,
                         "SELECT locked_at, unlocked_characters::text, card_pool::text, party::text FROM run_locks WHERE player_id = $1 AND run_id = $2",
                         playerId, request.RunId))
        await using (var reader = await replay.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                // The run id fixes the request, as a request key does (1408): another party under it is a caller's bug.
                if (reader.IsDBNull(3) || !List(reader.GetString(3)).SequenceEqual(Party(request)))
                {
                    return new RunStartResult(RunStartOutcome.RunIdReused,
                        Detail: $"Run {request.RunId:D} was started with another party.");
                }

                return new RunStartResult(RunStartOutcome.Replayed, new RunStartCheckResponse(request.RunId,
                    reader.IsDBNull(1) ? null : List(reader.GetString(1)), reader.IsDBNull(2) ? null : List(reader.GetString(2)),
                    reader.GetFieldValue<DateTimeOffset>(0)));
            }
        }

        // Spec account-session 2.2: a run start is fenced by the session (no version: it is not a decision on the account's
        // contents), under the account lock and before anything changes.
        if (await CardStore.CheckFenceAsync(connection, transaction, playerId, new AccountFence(request.Session, null), ct, schema)
            is { } fenced)
        {
            return new RunStartResult(RunStartOutcome.SessionReplaced, Detail: fenced.Detail, CurrentSession: fenced.Current);
        }

        var snapshot = await CardStore.SnapshotForRunAsync(connection, transaction, playerId, request.CharacterIds, ct);
        if (snapshot.Problem is { } locked)
        {
            return new RunStartResult(RunStartOutcome.CharacterLocked, Detail: locked.Detail);
        }

        // One lock per run (PR 4b, user 2026-12-07): added, never replacing another. The previous run's lock goes with its own
        // RunEnded (Runs writes it in the new run's start transaction); a start Runs never wrote leaves an orphan for the dust's
        // check (F12), and the previous run's lock holding. No order between starts is needed (the 4a guard by run id is gone).
        // clock_timestamp(), inside the account lock: a card acquired at or before it is locked (spec card-collection 2.3).
        DateTimeOffset lockedAt;
        await using (var upsert = Cmd(connection, transaction,
                         """
                         INSERT INTO run_locks (player_id, run_id, locked_at, unlocked_characters, card_pool, party)
                         VALUES ($1, $2, clock_timestamp(), $3, $4, $5)
                         RETURNING locked_at
                         """, playerId, request.RunId, Jsonb(snapshot.Value?.UnlockedCharacterIds), Jsonb(snapshot.Value?.CardPool),
                         Jsonb(Party(request))))
        {
            await using var reader = await upsert.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            lockedAt = reader.GetFieldValue<DateTimeOffset>(0);
        }

        await transaction.CommitAsync(ct);
        return new RunStartResult(RunStartOutcome.Locked, new RunStartCheckResponse(request.RunId, snapshot.Value?.UnlockedCharacterIds,
            snapshot.Value?.CardPool, lockedAt));
    }

    /// <summary>Spec economy-split E10: the session fence of an abandon (session only). Null when it holds, else the refusal.</summary>
    public async Task<CardProblem?> FenceAsync(Guid playerId, long session, CancellationToken ct)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await Exec(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct, "acct:" + playerId.ToString("D"));
        var problem = await CardStore.CheckFenceAsync(connection, transaction, playerId, new AccountFence(session, null), ct, schema);
        await transaction.CommitAsync(ct);
        metrics.Fence(problem is null ? "ok" : "session_replaced");
        return problem;
    }

    /// <summary>The party as stored: sorted by ordinal, so a retry in another order is the same request.</summary>
    private static string[] Party(RunStartCheckRequest request) => [.. request.CharacterIds.Order(StringComparer.Ordinal)];

    private static IReadOnlyList<string> List(string json) => JsonSerializer.Deserialize<string[]>(json, RpgJson.Options) ?? [];

    private static NpgsqlParameter Jsonb(IReadOnlyList<string>? values) => new()
    {
        NpgsqlDbType = NpgsqlDbType.Jsonb,
        Value = values is null ? DBNull.Value : JsonSerializer.Serialize(values, RpgJson.Options),
    };

    private static NpgsqlCommand Cmd(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value });
        }

        return command;
    }

    private static async Task Exec(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct,
        params object[] values)
    {
        await using var command = Cmd(connection, transaction, sql, values);
        await command.ExecuteNonQueryAsync(ct);
    }
}
