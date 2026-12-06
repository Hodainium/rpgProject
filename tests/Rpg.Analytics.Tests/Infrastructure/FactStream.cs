using System.Globalization;
using System.Text;
using System.Text.Json;
using Rpg.Analytics;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;
using Rpg.Verification;

namespace Rpg.Analytics.Tests.Infrastructure;

/// <summary>One fact as Runs would publish it: its topic, key (the player id), id, type and envelope.</summary>
public sealed record StreamFact(string Topic, string Type, Guid EventId, Guid PlayerId, Guid RunId, object Envelope)
{
    public byte[] Value => JsonSerializer.SerializeToUtf8Bytes(Envelope, Envelope.GetType(), RpgJson.Options);

    public IReadOnlyList<KeyValuePair<string, byte[]>> Headers(DateTimeOffset occurredAt) =>
    [
        new(FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(EventId.ToString("D"))),
        new(FactTopics.TypeHeader, Encoding.UTF8.GetBytes(Type)),
        new(FactTopics.SchemaVersionHeader, "1"u8.ToArray()),
        new(FactTopics.OccurredAtHeader,
            Encoding.UTF8.GetBytes(occurredAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))),
    ];

    /// <summary>As the consumer would receive it, at a made-up position (the projector-only tests).</summary>
    public FactMessage Message(int offset = 0) => new("t." + Topic, Topic, 0, offset,
        Encoding.UTF8.GetBytes(PlayerId.ToString("D")), Value, Headers(DateTimeOffset.UtcNow));
}

/// <summary>
/// A small model of Runs' fact writing (spec game-analytics 2, G22, 3.2), so tests can play runs and get the facts Runs would
/// publish, in its order: accepted actions, prefix advances with the verified actions they cover, verified floors, rollbacks
/// that void the tail above the prefix (I2), ends with the G19 precedence, and RunVerified from the one shared check. It is the
/// stand-in for the golden stream captured from the dev stack (spec 6.3), which comes with the Godot step.
/// </summary>
public sealed class FactStream
{
    private DateTimeOffset _now;

    public FactStream(DateTimeOffset? start = null) => _now = start ?? DateTimeOffset.UtcNow.AddHours(-2);

    public List<StreamFact> Facts { get; } = [];

    /// <summary>The server's clock: each fact a little later (microseconds, as Postgres stores them).</summary>
    public DateTimeOffset Tick(TimeSpan? by = null)
    {
        _now += by ?? TimeSpan.FromSeconds(1);
        return _now;
    }

    public RunModel Start(Guid player, IReadOnlyList<string> party, string structure = "run.the_descent",
        string ruleset = "4.7.2.stable.mono+0123456789abcdef")
    {
        var run = new RunModel(this, Guid.NewGuid(), player, party, Tick());
        Add(run, FactTypes.RunStarted, FactIds.Started(run.RunId), new RunStarted(ruleset, structure, party, run.StartedAt));
        run.Ruleset = ruleset;
        return run;
    }

    internal void Add<T>(RunModel run, string type, Guid id, T payload) where T : notnull =>
        Facts.Add(new StreamFact(FactTypes.TopicOf(type), type, id, run.Player, run.RunId,
            new FactEnvelope<T>(id, type, 1, _now, run.Player, run.RunId, payload)));

    public static RunAction Battle(int floor, int cell, string encounter, IReadOnlyList<string> party,
        IReadOnlyList<ActionEntry> moves, BattleOutcome outcome = BattleOutcome.Victory)
    {
        var battleId = $"b/f{floor}/c{cell}";
        var conditions = new BattleSnapshot(2, battleId, "42", encounter,
            party.Select((unit, i) => new PartyMemberSnapshot(i + 1, unit, 1)).ToList(), Depth: floor);
        return new RunAction(RunActionTypes.Battle, floor, Cell: cell,
            Battle: new BattleSubmission(battleId, conditions, new ActionLog(2, moves, outcome, new string('0', 64))));
    }

    public static ActionEntry Move(string actor, string ability, bool extra = false, bool interrupt = false) =>
        new(1, actor, ability, "E1", extra ? true : null, interrupt ? true : null);
}

/// <summary>One run as Runs tracks it.</summary>
public sealed class RunModel(FactStream stream, Guid runId, Guid player, IReadOnlyList<string> party, DateTimeOffset startedAt)
{
    private readonly List<(int Epoch, int Seq, RunActionAccepted Accepted)> _live = [];
    private bool _runVerifiedSent;

    public Guid RunId { get; } = runId;
    public Guid Player { get; } = player;
    public IReadOnlyList<string> Party { get; } = party;
    public DateTimeOffset StartedAt { get; } = startedAt;
    public string Ruleset { get; set; } = "";
    public int Epoch { get; private set; }
    public int LastSeq { get; private set; }
    public int VerifiedSeq { get; private set; }
    public int Floor { get; private set; }
    public RunStatus Status { get; private set; } = RunStatus.Active;

    /// <summary>The live actions, (seq, type), in order: what the derivation must call live.</summary>
    public IEnumerable<(int Epoch, int Seq, RunAction Action)> Live => _live.Select(a => (a.Epoch, a.Seq, a.Accepted.Action));

    /// <summary>An accepted upload of one action. <paramref name="gap"/>: how long after the previous action it was played.</summary>
    public RunModel Act(RunAction action, TimeSpan? gap = null)
    {
        LastSeq++;
        Floor = action.Floor;
        var received = stream.Tick(gap);
        var accepted = new RunActionAccepted(Epoch, LastSeq, action.Floor, action, received, received);
        _live.Add((Epoch, LastSeq, accepted));
        stream.Add(this, FactTypes.RunActionAccepted, FactIds.Action(RunId, Epoch, LastSeq), accepted);
        return this;
    }

    public RunModel Act(string type, int floor, string? item = null, string? character = null, int? cell = null, int? page = null,
        int? choice = null, int? price = null, IReadOnlyList<ItemOffer>? offers = null, ItemKind? kind = null,
        TimeSpan? gap = null) =>
        Act(new RunAction(type, floor, Cell: cell, Page: page, Choice: choice, ItemId: item, Kind: kind, CharacterId: character,
            Price: price, Offers: offers), gap);

    /// <summary>The verifier verified everything up to <paramref name="to"/>: PrefixAdvanced and the verified actions (G22).</summary>
    public RunModel Verify(int to)
    {
        if (to <= VerifiedSeq)
        {
            return this;
        }

        var verifiedAt = stream.Tick();
        stream.Add(this, FactTypes.PrefixAdvanced, FactIds.Prefix(RunId, Epoch, to), new PrefixAdvanced(Epoch, to));
        foreach (var (epoch, seq, accepted) in _live.Where(a => a.Seq > VerifiedSeq && a.Seq <= to))
        {
            stream.Add(this, FactTypes.ActionVerified, FactIds.Verified(RunId, seq), new ActionVerified(epoch, seq,
                accepted.Floor, accepted.Action, accepted.PlayedAt, accepted.ReceivedAt, verifiedAt));
        }

        VerifiedSeq = to;
        if (Status == RunStatus.Verifying && VerifiedSeq >= LastSeq)
        {
            Status = RunStatus.Won;
            stream.Add(this, FactTypes.RunEnded, FactIds.Ended(RunId, nameof(RunStatus.Won)),
                new RunEnded(RunStatus.Won, Epoch, LastSeq, VerifiedSeq, Floor, stream.Tick()));
        }

        return VerifiedIfComplete();
    }

    public RunModel FloorVerified(int floor, JsonElement digest)
    {
        stream.Add(this, FactTypes.FloorVerified, FactIds.Floor(RunId, floor),
            new FloorVerified(Epoch, floor, LastSeq, stream.Tick(), digest));
        return this;
    }

    /// <summary>A rejected step: back to the prefix (I2), the tail voided; terminal for an ended run (G19).</summary>
    public RunModel Reject(StepMismatchReason reason = StepMismatchReason.StateHashMismatch)
    {
        var terminal = Status != RunStatus.Active && Status != RunStatus.Verifying;
        Epoch++;
        var voided = _live.RemoveAll(a => a.Seq > VerifiedSeq);
        stream.Add(this, FactTypes.RunRolledBack, FactIds.Rollback(RunId, Epoch),
            new RunRolledBack(Epoch, VerifiedSeq, 1, reason.ToString(), voided, 0, terminal, stream.Tick()));
        LastSeq = VerifiedSeq;
        if (terminal)
        {
            Status = RunStatus.Rejected;
            stream.Add(this, FactTypes.RunEnded, FactIds.Ended(RunId, nameof(RunStatus.Rejected)),
                new RunEnded(RunStatus.Rejected, Epoch, LastSeq, VerifiedSeq, Floor, stream.Tick()));
        }

        return this;
    }

    /// <summary>The player's end: Lost or Abandoned now; Won becomes Verifying until the prefix reaches the last seq.</summary>
    public RunModel End(RunStatus status)
    {
        if (status == RunStatus.Won)
        {
            Act(new RunAction(RunActionTypes.End, Floor));
            Status = RunStatus.Verifying;
            return VerifiedSeq >= LastSeq ? Verify(LastSeq) : this;
        }

        if (status == RunStatus.Lost)
        {
            Act(new RunAction(RunActionTypes.End, Floor));
        }

        Status = status;
        stream.Add(this, FactTypes.RunEnded, FactIds.Ended(RunId, status.ToString()),
            new RunEnded(status, Epoch, LastSeq, VerifiedSeq, Floor, stream.Tick()));
        return VerifiedIfComplete();
    }

    /// <summary>The party moves of the live battles: their action-log entries (G22).</summary>
    public long PartyMoves => _live.Sum(a => (long)(a.Accepted.Action.Battle?.ActionLog.Actions.Count ?? 0));

    /// <summary><c>RunFacts.RunVerifiedIfComplete</c>: Won, or Lost / Abandoned with every action verified; once.</summary>
    private RunModel VerifiedIfComplete()
    {
        var complete = Status == RunStatus.Won
                       || (Status is RunStatus.Lost or RunStatus.Abandoned && VerifiedSeq >= LastSeq && LastSeq > 0);
        if (complete && !_runVerifiedSent)
        {
            _runVerifiedSent = true;
            stream.Add(this, FactTypes.RunVerified, FactIds.RunVerified(RunId), new RunVerified(Status, Ruleset, Party,
                LastSeq, Floor, PartyMoves, StartedAt, stream.Tick()));
        }

        return this;
    }
}
