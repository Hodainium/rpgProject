using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Economy;
using Rpg.Economy.Cards;

namespace Rpg.EconomyApi;

/// <summary>Configuration section <c>EconomyGifts</c> (spec player-inbox 3.7): the text limits of a gift, as the Inbox's mail.</summary>
public sealed class EconomyGiftOptions
{
    public const string Section = "EconomyGifts";

    public int MaxTitle { get; set; } = 80;

    public int MaxBody { get; set; } = 2_000;

    /// <summary>The senders when none are configured.</summary>
    public static readonly string[] DefaultSenders = ["developers", "support"];

    /// <summary>
    /// Who a gift may say it is from (the mailbox shows it). Empty here and <see cref="DefaultSenders"/> after binding when none are
    /// configured: the binder appends to an array's defaults, so configured senders replace them only this way.
    /// </summary>
    public string[] Senders { get; set; } = [];
}

/// <summary>
/// Configuration section <c>EconomyGrants</c> (spec challenges 3.7, player-inbox 3.2): the most gems one grant may pay. 4e's gifts
/// are the first grants; 4j's challenge grants share the cap.
/// </summary>
public sealed class EconomyGrantOptions
{
    public const string Section = "EconomyGrants";

    public int MaxAmount { get; set; } = 1_000;

    /// <summary>
    /// Spec challenges J12: off, the grant consumer (<c>rpg-economy-grants</c> on <c>challenge.facts</c>) does not run (tests that drive
    /// the handler themselves). <c>Settlement:Enabled</c> false pauses it too (one money switch).
    /// </summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Spec player-inbox 2.2, 2.3 (slice 4e): gifts. An operator's send holds gems for each player (<c>gifts</c>, a <c>GiftSent</c>
/// fact each, no wallet change); the player's claim pays them, exactly once, in one transaction under the account lock (the gift
/// row, the ledger, the wallet and its account version, a <c>GemsCredited</c> with the gift's id). The Inbox learns both from
/// <c>economy.facts</c>: it never asks for a payment and never holds an amount (I4, I5).
/// </summary>
public static class Gifts
{
    public const string ClaimKind = "gift_claim";
    public const int MaxIds = 100;
    public const int MaxRequestKey = 100;

    public static void MapGiftEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/admin/economy/gifts", SendAsync).RequireAuthorization();
        app.MapPost("/api/v1/economy/gifts/claim", ClaimAsync).RequireAuthorization();
    }

    /// <summary>The ledger key of a gift's claim: one per gift, ever (wallet_ledger's unique key).</summary>
    public static string LedgerKey(Guid giftId) => $"gift:{giftId:D}";

    /// <summary>A gift's id: one per (request key, player), so a retried send names the same gift.</summary>
    public static Guid GiftId(string requestKey, Guid playerId) => Rpg.Hosting.Facts.DeterministicIds.Of($"gift:{requestKey}:{playerId:D}");

    private static IResult Invalid(string detail) => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        title: "Invalid gift", detail: detail, extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.GiftInvalid });

    /// <summary>The send's checks (1703): players, gems, the text limits, the sender.</summary>
    internal static string? SendProblem(GiftSendRequest? request, EconomyGiftOptions gifts, int maxAmount)
    {
        if (request is null)
        {
            return "A body is required.";
        }

        if (string.IsNullOrWhiteSpace(request.RequestKey) || request.RequestKey.Length > MaxRequestKey)
        {
            return $"A requestKey of 1 to {MaxRequestKey} characters is required.";
        }

        if (request.PlayerIds is not { Count: >= 1 and <= MaxIds } || request.PlayerIds.Any(id => id == Guid.Empty))
        {
            return $"1 to {MaxIds} player ids are required.";
        }

        if (request.Gems < 1 || request.Gems > maxAmount)
        {
            return $"A gift is 1 to {maxAmount} gems; {request.Gems} was asked.";
        }

        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > gifts.MaxTitle)
        {
            return $"A title of 1 to {gifts.MaxTitle} characters is required.";
        }

        if (request.Body is null || request.Body.Length > gifts.MaxBody)   // as the Inbox's text mail (spec 3.2: length only)
        {
            return $"A body of at most {gifts.MaxBody} characters is required.";
        }

        return gifts.Senders.Contains(request.Sender, StringComparer.Ordinal)
            ? null
            : $"The sender must be one of: {string.Join(", ", gifts.Senders)}.";
    }

    // ---- send (2.2, economy-admin) -----------------------------------------------------------------------------------

    private static async Task<IResult> SendAsync(HttpContext context, GiftSendRequest? request, NpgsqlDataSource data,
        EconomyMigrations migrations, IOptions<EconomyGiftOptions> gifts, IOptions<EconomyGrantOptions> grants, EconomyMetrics metrics,
        TimeProvider clock, CancellationToken ct)
    {
        if (!context.User.IsEconomyAdmin())
        {
            return EconomyResults.AdminForbidden(metrics);
        }

        if (SendProblem(request, gifts.Value, grants.Value.MaxAmount) is { } problem)
        {
            metrics.GiftSent("invalid", 0);
            return Invalid(problem);
        }

        await migrations.EnsureMigratedAsync(ct);
        var now = clock.GetUtcNow();
        var admin = context.User.Player().Name;
        var sent = 0;
        var already = 0;
        await using (var connection = await data.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            foreach (var playerId in request!.PlayerIds.Distinct().Order())
            {
                var giftId = GiftId(request.RequestKey, playerId);
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO gifts (gift_id, player_id, gems, request_key, title, body, sender, created_by, created_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) ON CONFLICT DO NOTHING
                    """, connection, transaction);
                foreach (var value in new object[] { giftId, playerId, request.Gems, request.RequestKey, request.Title, request.Body,
                             request.Sender, admin, now.ToUniversalTime() })
                {
                    insert.Parameters.Add(new NpgsqlParameter { Value = value });
                }

                if (await insert.ExecuteNonQueryAsync(ct) == 0)
                {
                    // An idempotency key names one request: the same key with other gems or text is a mistake, not a retry.
                    if (!await SameGiftAsync(connection, transaction, giftId, request, ct))
                    {
                        metrics.GiftSent("reused", 0);
                        return KeyReused(request.RequestKey);   // nothing committed: the transaction is disposed
                    }

                    already++;
                    continue;
                }

                // The fact in the same transaction: the Inbox's mail exists exactly when the gift is held.
                await EconomyFactWriter.WriteAsync(connection, transaction, EconomyFactWriter.OutboxTable, EconomyFactIds.GiftSent(giftId),
                    EconomyFactTypes.GiftSent, playerId, Guid.Empty,
                    new GiftSent(giftId, request.Gems, request.Title, request.Body, request.Sender), now, ct);
                sent++;
            }

            await transaction.CommitAsync(ct);
        }

        metrics.GiftSent("sent", sent);
        metrics.GiftSent("duplicate", already);
        return Results.Ok(new GiftSendResponse(sent, already));
    }

    private static async Task<bool> SameGiftAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid giftId,
        GiftSendRequest request, CancellationToken ct)
    {
        await using var select = new NpgsqlCommand(
            "SELECT gems = $2 AND title = $3 AND body = $4 AND sender = $5 FROM gifts WHERE gift_id = $1", connection, transaction);
        foreach (var value in new object[] { giftId, request.Gems, request.Title, request.Body, request.Sender })
        {
            select.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await select.ExecuteScalarAsync(ct) is true;
    }

    private static IResult KeyReused(string requestKey) => Results.Problem(statusCode: StatusCodes.Status409Conflict,
        title: "Request key reused", detail: $"Request key {requestKey} was used for a gift with other gems or text.",
        extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RequestKeyReused });

    // ---- claim (2.3, the player) -------------------------------------------------------------------------------------

    private static async Task<IResult> ClaimAsync(HttpContext context, GiftClaimRequest? request, NpgsqlDataSource data,
        EconomyMigrations migrations, EconomyAccounts accounts, WalletCache wallets, IOptions<SettlementOptions> settlement,
        IOptions<EconomyOptions> economy, EconomyMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (request is null || request.RequestKey == Guid.Empty || request.Session is null or < 1)
        {
            return Invalid("A body with a requestKey (a non-empty GUID) and the account session (session, 1 or more) is required.");
        }

        if (request.GiftIds is not { Count: >= 1 and <= MaxIds } || request.GiftIds.Any(id => id == Guid.Empty))
        {
            return Invalid($"1 to {MaxIds} gift ids are required.");
        }

        var player = context.User.Player();
        Activity.Current?.SetTag("rpg.account_session", request.Session);
        var watch = Stopwatch.StartNew();
        await migrations.EnsureMigratedAsync(ct);
        var result = await ClaimInAsync(data, accounts, player.Id, player.Name, request, clock.GetUtcNow(), ct,
            paused: !settlement.Value.Enabled, giftExpiry: economy.Value.GiftExpiry);
        metrics.CardActionDuration(ClaimKind, watch.Elapsed);
        if (result is null)
        {
            // The one money switch (as 4h's payouts): nothing new is claimed while it is off; the gifts stay held. A claim that was
            // paid before the pause still replays its answer (checked first, inside ClaimInAsync).
            metrics.GiftClaim("paused", 0, 0);
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Claims paused",
                detail: "Claiming is paused right now.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.ClaimsPaused });
        }

        if (result.Problem is { } problem)
        {
            if (problem.Failure == CardFailure.GiftExpired)
            {
                metrics.GiftClaim("expired", 0, 0);
            }

            metrics.CardActionRefused(ClaimKind, problem.Failure.ToString());
            return CardEndpoints.Problem(context, problem);
        }

        var response = result.Value!;
        if (result.Replayed)
        {
            metrics.AccountReplay(ClaimKind);
        }
        else
        {
            metrics.GiftClaim("paid", response.Claimed.Count, response.Gems);
            metrics.GiftClaim("already", response.AlreadyClaimed.Count, 0);
        }

        // On a replay too: the first request may have committed and died before it got here.
        await wallets.InvalidateAsync(player.Id);
        return Results.Ok(response);
    }

    /// <summary>
    /// One transaction under the account lock: the replay by request key, the session fence, the expiry, then each gift paid once
    /// (<c>claimed_at IS NULL</c> and the caller's, then the ledger key). <paramref name="paused"/> (settlement off): a stored answer
    /// still replays, anything new returns null and changes nothing. Spec data-retention DR15: when one of the caller's unclaimed gifts
    /// asked for is older than <paramref name="giftExpiry"/> (or already marked expired), the whole claim is refused 1705 and nothing
    /// is paid; the expiry is decided here, from the gift's sending time and Economy's clock, never by the Inbox (F13). Public for the
    /// tests.
    /// </summary>
    public static async Task<CardResult<GiftClaimResponse>?> ClaimInAsync(NpgsqlDataSource data, AccountSchema accounts, Guid playerId,
        string playerName, GiftClaimRequest request, DateTimeOffset now, CancellationToken ct, bool paused = false,
        TimeSpan? giftExpiry = null)
    {
        var expiredBefore = (now - (giftExpiry ?? new EconomyOptions().GiftExpiry)).ToUniversalTime();
        var ids = request.GiftIds.Distinct().Order().ToList();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            ClaimKind + "|" + string.Join(",", ids.Select(id => id.ToString("D"))))));
        await using var connection = await data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await ExecAsync(connection, transaction, "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", ct, "acct:" + playerId.ToString("D"));
        await ExecAsync(connection, transaction,
            "INSERT INTO accounts (player_id, display_name, created_at) VALUES ($1, $2, $3) ON CONFLICT (player_id) DO NOTHING", ct,
            playerId, playerName, now.ToUniversalTime());

        await using (var replay = new NpgsqlCommand(
                         "SELECT kind, request_hash, response::text FROM account_requests WHERE player_id = $1 AND request_key = $2",
                         connection, transaction))
        {
            replay.Parameters.Add(new NpgsqlParameter { Value = playerId });
            replay.Parameters.Add(new NpgsqlParameter { Value = request.RequestKey });
            await using var reader = await replay.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                return reader.GetString(0) == ClaimKind && reader.GetString(1) == hash
                    ? CardResult<GiftClaimResponse>.Ok(JsonSerializer.Deserialize<GiftClaimResponse>(reader.GetString(2), RpgJson.Options)!,
                        replayed: true)
                    : CardResult<GiftClaimResponse>.Fail(CardFailure.RequestKeyReused, "This request key was used for a different action.");
            }
        }

        if (await CardStore.CheckFenceAsync(connection, transaction, playerId, new AccountFence(request.Session!.Value, null), ct,
                accounts) is { } fenced)
        {
            return CardResult<GiftClaimResponse>.Fail(fenced);   // a replaced session is told so, paused or not
        }

        if (paused)
        {
            return null;   // rolled back with the transaction: not even the account row is left
        }

        // DR15, F13: every unclaimed gift of the caller asked for, locked, young or not (the gift_expiry rule locks them too, with SKIP
        // LOCKED), so a gift ends either claimed or expired, never both, and one young now cannot be expired under the claim. One past its expiry refuses the whole claim: nothing is paid, nothing is stored
        // under the request key (a retry is refused the same way). Gifts claimed before, unknown or someone else's are not looked at
        // here: they stay "already" below (F15).
        await using (var expired = new NpgsqlCommand(
                         """
                         SELECT count(*) FILTER (WHERE e.past) FROM (
                           SELECT (expired_at IS NOT NULL OR created_at <= $3) AS past FROM gifts
                           WHERE gift_id = ANY($1) AND player_id = $2 AND claimed_at IS NULL
                           FOR UPDATE) AS e
                         """, connection, transaction))
        {
            expired.Parameters.Add(new NpgsqlParameter { Value = ids.ToArray() });
            expired.Parameters.Add(new NpgsqlParameter { Value = playerId });
            expired.Parameters.Add(new NpgsqlParameter { Value = expiredBefore });
            if (await expired.ExecuteScalarAsync(ct) is > 0L)
            {
                return CardResult<GiftClaimResponse>.Fail(CardFailure.GiftExpired,
                    "A gift asked for has expired (gifts can be claimed for 30 days after they are sent); nothing was claimed.");
            }
        }

        var claimed = new List<Guid>();
        var already = new List<Guid>();
        var gems = 0;
        long? balance = null;
        long accountVersion = 0;
        foreach (var giftId in ids)
        {
            int amount;
            await using (var take = new NpgsqlCommand(
                             """
                             UPDATE gifts SET claimed_at = $3
                             WHERE gift_id = $1 AND player_id = $2 AND claimed_at IS NULL AND expired_at IS NULL AND created_at > $4
                             RETURNING gems
                             """,
                             connection, transaction))
            {
                take.Parameters.Add(new NpgsqlParameter { Value = giftId });
                take.Parameters.Add(new NpgsqlParameter { Value = playerId });
                take.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
                take.Parameters.Add(new NpgsqlParameter { Value = expiredBefore });
                if (await take.ExecuteScalarAsync(ct) is not int held)
                {
                    already.Add(giftId);   // claimed before, unknown, or someone else's: never told apart (F15)
                    continue;
                }

                amount = held;
            }

            var key = LedgerKey(giftId);
            await ExecAsync(connection, transaction,
                """
                INSERT INTO wallet_ledger (player_id, currency, delta, reason, idempotency_key, created_at, status, released_at)
                VALUES ($1, 'gems', $2, $3, $4, $5, 'released', $5)
                """, ct, playerId, amount, GemsCreditedReasons.GiftClaim, key, now.ToUniversalTime());
            await using (var wallet = new NpgsqlCommand(
                             """
                             INSERT INTO wallets (player_id, gems, account_version, updated_at) VALUES ($1, $2, 1, $3)
                             ON CONFLICT (player_id) DO UPDATE
                               SET gems = wallets.gems + EXCLUDED.gems, account_version = wallets.account_version + 1,
                                   updated_at = EXCLUDED.updated_at
                             RETURNING gems, account_version
                             """, connection, transaction))
            {
                wallet.Parameters.Add(new NpgsqlParameter { Value = playerId });
                wallet.Parameters.Add(new NpgsqlParameter { Value = (long)amount });
                wallet.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime() });
                await using var reader = await wallet.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                balance = reader.GetInt64(0);
                accountVersion = reader.GetInt64(1);
            }

            // Spec economy-split E15: every gem credit has its fact; this one names its gift, so the Inbox marks the mail claimed.
            await EconomyFactWriter.WriteAsync(connection, transaction, EconomyFactWriter.OutboxTable, EconomyFactIds.GemsCredited(key),
                EconomyFactTypes.GemsCredited, playerId, Guid.Empty,
                new GemsCredited(amount, balance.Value, GemsCreditedReasons.GiftClaim, null, null, null, null, null, accountVersion, giftId),
                now, ct);
            claimed.Add(giftId);
            gems += amount;
        }

        if (balance is null)
        {
            await using var read = new NpgsqlCommand("SELECT gems, account_version FROM wallets WHERE player_id = $1", connection,
                transaction);
            read.Parameters.Add(new NpgsqlParameter { Value = playerId });
            await using var reader = await read.ExecuteReaderAsync(ct);
            (balance, accountVersion) = await reader.ReadAsync(ct) ? (reader.GetInt64(0), reader.GetInt64(1)) : (0L, 0L);
        }

        // The account version after the claim (spec account-session 3.1, as every account action's answer): CardAccount keeps it, so
        // its next decision is not refused 1413.
        var response = new GiftClaimResponse(claimed, already, gems, balance.Value, accountVersion);
        await ExecAsync(connection, transaction,
            "INSERT INTO account_requests (player_id, request_key, kind, request_hash, response, created_at) VALUES ($1, $2, $3, $4, $5, $6)",
            ct, playerId, request.RequestKey, ClaimKind, hash,
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(response, RpgJson.Options) },
            now.ToUniversalTime());
        await transaction.CommitAsync(ct);
        return CardResult<GiftClaimResponse>.Ok(response);
    }

    private static async Task ExecAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken ct,
        params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }
}
