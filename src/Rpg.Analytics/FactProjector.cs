using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace Rpg.Analytics;

/// <summary>
/// Spec game-analytics 3.4, G6: stores each fact as it is, idempotent by event id (<c>processed_events</c>) and by natural key.
/// Order-insensitive within a run: every write fills only its own columns, <c>verified_seq</c> only grows (I1, I2), and the
/// end columns follow the status precedence (G19). Whether an action is live or verified is derived by the views (0002).
/// The handler of analytics' <see cref="FactConsumerHost{THandler}"/> (spec economy-split E14).
/// </summary>
public sealed class FactProjector(NpgsqlDataSource dataSource, AnalyticsMigrations migrations, Leaderboards leaderboards)
    : IFactHandler
{
    /// <summary>
    /// Tests only: called before each message is projected, inside its transaction; an exception it throws fails the
    /// projection as that exception would (the classification tests, a database that fails for a while).
    /// </summary>
    public Func<FactMessage, Exception?>? FailureHook { get; set; }

    /// <summary>
    /// Projects a batch in one transaction (G8). Returns each message's result, in order. Throws as a whole. After the commit
    /// the boards the batch touched are written to Redis, best effort (G17; spec 2.1: before the offsets are committed).
    /// </summary>
    Task<IReadOnlyList<string>> IFactHandler.HandleBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct) =>
        ProjectBatchAsync(batch, ct);

    /// <summary>The host's call, with the group's watermark (spec data-retention DR6).</summary>
    Task<IReadOnlyList<string>> IFactHandler.HandleBatchAsync(IReadOnlyList<FactMessage> batch, IFactWatermark watermark,
        CancellationToken ct) => ProjectBatchAsync(batch, ct, watermark);

    /// <summary>The redrive (G8): one message in the caller's transaction; its boards are written after the commit (G17).</summary>
    async Task<FactHandled> IFactHandler.HandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FactMessage message, CancellationToken ct)
    {
        var touches = new LeaderboardTouches();
        var result = await ProjectAsync(connection, transaction, message, ct, touches);
        return new FactHandled(result, (c, token) => leaderboards.WriteTouchesAsync(c, touches, token));
    }

    /// <param name="watermark">The group's (spec data-retention DR6); none for a direct call (tests).</param>
    public async Task<IReadOnlyList<string>> ProjectBatchAsync(IReadOnlyList<FactMessage> batch, CancellationToken ct,
        IFactWatermark? watermark = null)
    {
        await migrations.EnsureMigratedAsync(ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var gate = await (watermark ?? NoFactWatermark.Instance).BeginAsync(connection, transaction, batch, ct);
        var results = new List<string>(batch.Count);
        var touches = new LeaderboardTouches();
        foreach (var message in batch)
        {
            results.Add(gate.Applied(message) ? FactResults.Duplicate : await ProjectAsync(connection, transaction, message, ct, touches));
        }

        await gate.AdvanceAsync(ct);
        await transaction.CommitAsync(ct);
        await leaderboards.WriteTouchesAsync(connection, touches, ct);
        return results;
    }

    /// <summary>
    /// Projects one message inside the caller's transaction: <c>processed</c>, <c>duplicate</c> (its event id is already
    /// processed), <c>ignored</c> (a type this consumer does not know, F13) or <c>unused</c> (<c>ActionVerified</c>, G8). A
    /// processed run fact is added to <paramref name="touches"/> for the boards (G17).
    /// </summary>
    public async Task<string> ProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FactMessage message,
        CancellationToken ct, LeaderboardTouches? touches = null)
    {
        if (FailureHook?.Invoke(message) is { } injected)
        {
            throw injected;
        }

        var id = message.MessageId ?? throw new PoisonFactException("the message-id header is missing or not a uuid");
        var type = message.Type ?? throw new PoisonFactException("the fact-type header is missing");
        if (!FactTypes.All.Contains(type))
        {
            return FactResults.Ignored;   // F13: a newer producer's type; a consumer reads what it knows
        }

        if (type is FactTypes.ActionVerified or FactTypes.RunRejected)
        {
            // G8: the verified split is analytics' own derivation (G22). RunRejected (spec economy-split E19) is the final fact
            // Economy and Challenges read; analytics has the rejection from RunEnded (Rejected) already.
            return FactResults.Unused;
        }

        var fact = Read(type, message.Value);
        await using (var processed = new NpgsqlCommand(
            """
            INSERT INTO processed_events (event_id, topic, type, partition, "offset") VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (event_id) DO NOTHING
            """, connection, transaction))
        {
            processed.Parameters.Add(new NpgsqlParameter { Value = id });
            processed.Parameters.Add(new NpgsqlParameter { Value = message.Name });
            processed.Parameters.Add(new NpgsqlParameter { Value = type });
            processed.Parameters.Add(new NpgsqlParameter { Value = message.Partition });
            processed.Parameters.Add(new NpgsqlParameter { Value = message.Offset });
            if (await processed.ExecuteNonQueryAsync(ct) == 0)
            {
                return FactResults.Duplicate;
            }
        }

        var batch = new NpgsqlBatch(connection, transaction);
        await using (batch)
        {
            Project(batch, fact);
            await batch.ExecuteNonQueryAsync(ct);
        }

        Touch(touches, fact);
        return FactResults.Processed;
    }

    /// <summary>
    /// G17: a RunVerified puts the run on the per-run boards and, when Won, recomputes the player's clears; any RunStarted,
    /// RunEnded or RunVerified recomputes the player's streak.
    /// </summary>
    private static void Touch(LeaderboardTouches? touches, Fact fact)
    {
        if (touches is null)
        {
            return;
        }

        switch (fact.Payload)
        {
            case RunVerified verified:
                touches.Verified.Add((fact.PlayerId, fact.RunId, verified));
                touches.StreakPlayers.Add(fact.PlayerId);
                if (verified.Status == RunStatus.Won)
                {
                    touches.ClearsPlayers.Add(fact.PlayerId);
                }

                break;
            case RunStarted or RunEnded:
                touches.StreakPlayers.Add(fact.PlayerId);
                break;
        }
    }

    /// <summary>A fact read from its envelope: the common fields and the payload.</summary>
    private sealed record Fact(string Type, Guid PlayerId, Guid RunId, object Payload);

    /// <summary>Reads the envelope of a known type at a known version; anything else is poison at once (G8).</summary>
    private static Fact Read(string type, byte[] value)
    {
        return type switch
        {
            FactTypes.RunActionAccepted => Of<RunActionAccepted>(),
            FactTypes.RunStarted => Of<RunStarted>(),
            FactTypes.PrefixAdvanced => Of<PrefixAdvanced>(),
            FactTypes.FloorVerified => Of<FloorVerified>(),
            FactTypes.RunRolledBack => Of<RunRolledBack>(),
            FactTypes.RunEnded => Of<RunEnded>(),
            FactTypes.RunVerified => Of<RunVerified>(),
            _ => throw new NotSupportedException($"no reader for {type}"),
        };

        Fact Of<T>() where T : class
        {
            var envelope = JsonSerializer.Deserialize<FactEnvelope<T>>(value, RpgJson.Options)
                           ?? throw new PoisonFactException("the message value is JSON null");
            if (envelope.Type != type)
            {
                throw new PoisonFactException($"the envelope's type {envelope.Type} is not the header's {type}");
            }

            if (envelope.SchemaVersion != 1)
            {
                throw new NotSupportedException($"{type} v{envelope.SchemaVersion} is not a version this consumer reads");
            }

            if (envelope.Payload is null || envelope.RunId == Guid.Empty || envelope.PlayerId == Guid.Empty)
            {
                throw new PoisonFactException($"{type} has no payload, run id or player id");
            }

            return new Fact(type, envelope.PlayerId, envelope.RunId, envelope.Payload);
        }
    }

    private static void Project(NpgsqlBatch batch, Fact fact)
    {
        switch (fact.Payload)
        {
            case RunActionAccepted accepted:
                Run(batch, fact, accepted.Epoch);
                Action(batch, fact, accepted);
                break;
            case RunStarted started:
                var characters = started.CharacterIds.ToArray();
                Add(batch,
                    """
                    INSERT INTO runs (run_id, player_id, ruleset_version, run_structure_id, character_ids, party_key, started_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7)
                    ON CONFLICT (run_id) DO UPDATE SET ruleset_version = EXCLUDED.ruleset_version,
                      run_structure_id = EXCLUDED.run_structure_id, character_ids = EXCLUDED.character_ids,
                      party_key = EXCLUDED.party_key, started_at = EXCLUDED.started_at
                    """,
                    fact.RunId, fact.PlayerId, started.RulesetVersion, started.RunStructureId, characters,
                    string.Join(',', characters.Distinct().Order(StringComparer.Ordinal)), Utc(started.StartedAt));
                KnownCharacters(batch, characters);
                break;
            case PrefixAdvanced prefix:
                Add(batch,
                    """
                    INSERT INTO runs (run_id, player_id, epoch, verified_seq) VALUES ($1, $2, $3, $4)
                    ON CONFLICT (run_id) DO UPDATE SET epoch = GREATEST(runs.epoch, EXCLUDED.epoch),
                      verified_seq = GREATEST(runs.verified_seq, EXCLUDED.verified_seq)
                    """, fact.RunId, fact.PlayerId, prefix.Epoch, prefix.VerifiedSeq);
                break;
            case FloorVerified floor:
                Run(batch, fact, floor.Epoch);
                Floor(batch, fact, floor);
                break;
            case RunRolledBack rollback:
                Run(batch, fact, rollback.Epoch);
                Add(batch,
                    """
                    INSERT INTO rollbacks (run_id, epoch, rollback_to_seq, reason, terminal, rolled_back_at)
                    VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (run_id, epoch) DO NOTHING
                    """, fact.RunId, rollback.Epoch, rollback.RollbackToSeq, rollback.Reason, rollback.Terminal,
                    Utc(rollback.RolledBackAt));
                break;
            case RunEnded ended:
                if (ended.Status is RunStatus.Active or RunStatus.Verifying)
                {
                    throw new NotSupportedException($"RunEnded with status {ended.Status}");   // never written (G19)
                }

                // G19: the end columns move together, only to a status of equal or higher rank; verified_seq only grows (I1).
                Add(batch,
                    """
                    INSERT INTO runs (run_id, player_id, status, epoch, last_seq, verified_seq, floor_reached, ended_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                    ON CONFLICT (run_id) DO UPDATE SET
                      status = CASE WHEN status_rank(EXCLUDED.status) >= status_rank(runs.status) THEN EXCLUDED.status ELSE runs.status END,
                      last_seq = CASE WHEN status_rank(EXCLUDED.status) >= status_rank(runs.status) THEN EXCLUDED.last_seq ELSE runs.last_seq END,
                      floor_reached = CASE WHEN status_rank(EXCLUDED.status) >= status_rank(runs.status) THEN EXCLUDED.floor_reached ELSE runs.floor_reached END,
                      ended_at = CASE WHEN status_rank(EXCLUDED.status) >= status_rank(runs.status) THEN EXCLUDED.ended_at ELSE runs.ended_at END,
                      epoch = GREATEST(runs.epoch, EXCLUDED.epoch),
                      verified_seq = GREATEST(runs.verified_seq, EXCLUDED.verified_seq)
                    """, fact.RunId, fact.PlayerId, ended.Status.ToString(), ended.Epoch, ended.LastSeq, ended.VerifiedSeq,
                    ended.FloorReached, Utc(ended.EndedAt));
                break;
            case RunVerified verified:
                Run(batch, fact, 0);
                Add(batch,
                    """
                    INSERT INTO verified_runs (run_id, player_id, status, character_ids, floor_reached, party_moves, started_at, verified_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8) ON CONFLICT (run_id) DO NOTHING
                    """, fact.RunId, fact.PlayerId, verified.Status.ToString(), verified.CharacterIds.ToArray(),
                    verified.FloorReached, verified.PartyMoves, Utc(verified.StartedAt), Utc(verified.VerifiedAt));
                KnownCharacters(batch, verified.CharacterIds.ToArray());
                break;
            default:
                throw new NotSupportedException($"no projection for {fact.Type}");
        }
    }

    /// <summary>The leaderboard scopes (3.6): every character of a party, from whichever fact names it first.</summary>
    private static void KnownCharacters(NpgsqlBatch batch, string[] characters) => Add(batch,
        "INSERT INTO known_characters (character_id) SELECT DISTINCT x FROM unnest($1::text[]) AS x ON CONFLICT DO NOTHING",
        (object)characters);   // one array parameter, not params

    /// <summary>Makes sure the run row exists (joins need it before RunStarted arrives) and raises its epoch.</summary>
    private static void Run(NpgsqlBatch batch, Fact fact, int epoch) => Add(batch,
        """
        INSERT INTO runs (run_id, player_id, epoch) VALUES ($1, $2, $3)
        ON CONFLICT (run_id) DO UPDATE SET epoch = GREATEST(runs.epoch, EXCLUDED.epoch)
        """, fact.RunId, fact.PlayerId, epoch);

    private static void Action(NpgsqlBatch batch, Fact fact, RunActionAccepted accepted)
    {
        var action = accepted.Action;
        Add(batch,
            """
            INSERT INTO actions (run_id, epoch, seq, player_id, floor, type, cell, page, choice, item_id, kind, character_id,
              price, chapter, played_at, received_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16)
            ON CONFLICT (run_id, epoch, seq) DO NOTHING
            """, fact.RunId, accepted.Epoch, accepted.Seq, fact.PlayerId, accepted.Floor, action.Type, action.Cell, action.Page,
            action.Choice, action.ItemId, action.Kind?.ToString(), action.CharacterId, action.Price, action.Chapter,
            Utc(accepted.PlayedAt), Utc(accepted.ReceivedAt));

        foreach (var offer in action.Offers ?? [])
        {
            Add(batch,
                """
                INSERT INTO offers (run_id, epoch, seq, placement, item_id, kind, source, price)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8) ON CONFLICT DO NOTHING
                """, fact.RunId, accepted.Epoch, accepted.Seq, offer.Placement, offer.ItemId, offer.Kind.ToString(),
                offer.Source.ToString(), offer.Price);
        }

        if (action.Battle is not { } battle)
        {
            return;
        }

        var party = battle.Conditions.Party.OrderBy(p => p.Slot).ToList();
        Add(batch,
            """
            INSERT INTO battles (run_id, epoch, seq, battle_id, encounter_id, floor, depth, party_unit_ids, claimed_outcome)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) ON CONFLICT (run_id, epoch, seq) DO NOTHING
            """, fact.RunId, accepted.Epoch, accepted.Seq, battle.BattleId, battle.Conditions.EncounterId, accepted.Floor,
            battle.Conditions.Depth, party.Select(p => p.UnitDefId).ToArray(), battle.ActionLog.ClaimedOutcome.ToString());

        var bySlot = party.GroupBy(p => "P" + p.Slot).ToDictionary(g => g.Key, g => g.First().UnitDefId, StringComparer.Ordinal);
        for (var ordinal = 0; ordinal < battle.ActionLog.Actions.Count; ordinal++)
        {
            var entry = battle.ActionLog.Actions[ordinal];
            Add(batch,
                """
                INSERT INTO moves (run_id, epoch, seq, ordinal, unit_id, ability, extra, interrupt)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8) ON CONFLICT DO NOTHING
                """, fact.RunId, accepted.Epoch, accepted.Seq, ordinal, bySlot.GetValueOrDefault(entry.Actor, entry.Actor),
                entry.Ability, entry.Extra == true, entry.Interrupt == true);
        }
    }

    /// <summary>
    /// G15: the digest is opaque to Runs and owned by GDScript; analytics reads only <c>chapter</c> and <c>rooms[].cell</c>,
    /// <c>.kind</c>, <c>.encounter</c>, <c>.event</c>, and skips what it cannot read rather than failing the fact.
    /// </summary>
    private static void Floor(NpgsqlBatch batch, Fact fact, FloorVerified floor)
    {
        var digest = floor.Digest;
        var isObject = digest.ValueKind == JsonValueKind.Object;
        Add(batch,
            """
            INSERT INTO floors (run_id, floor, chapter, end_seq, verified_at, digest) VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (run_id, floor) DO NOTHING
            """, fact.RunId, floor.Floor, isObject ? Text(digest, "chapter") : null, floor.EndSeq, Utc(floor.VerifiedAt),
            new NpgsqlParameter
            {
                // G15: a missing digest is stored as JSON null (GetRawText throws on Undefined).
                NpgsqlDbType = NpgsqlDbType.Jsonb, Value = digest.ValueKind == JsonValueKind.Undefined ? "null" : digest.GetRawText(),
            });

        if (!isObject || !digest.TryGetProperty("rooms", out var rooms) || rooms.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var room in rooms.EnumerateArray())
        {
            if (room.ValueKind != JsonValueKind.Object || !room.TryGetProperty("cell", out var cell)
                || cell.ValueKind != JsonValueKind.Number || !cell.TryGetInt32(out var index))   // TryGetInt32 throws on a non-number
            {
                continue;
            }

            Add(batch,
                """
                INSERT INTO floor_rooms (run_id, floor, cell, kind, encounter_id, event_id) VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (run_id, floor, cell) DO NOTHING
                """, fact.RunId, floor.Floor, index, Text(room, "kind"), Text(room, "encounter"), Text(room, "event"));
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTime Utc(DateTimeOffset time) => time.UtcDateTime;

    private static void Add(NpgsqlBatch batch, string sql, params object?[] values)
    {
        var command = new NpgsqlBatchCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(value as NpgsqlParameter ?? new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        batch.BatchCommands.Add(command);
    }
}
