using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Rpg.Hosting.Outbox;

namespace Rpg.EconomyApi;

/// <summary>
/// Economy's instruments (spec economy-split 5). The account, card, reward and payout instruments keep the names they had in the
/// API (<c>rpg_packs_opened</c>, <c>rpg_economy_payouts</c>, …), so a dashboard reads them from whichever service serves them; the
/// new ones are the run locks and their orphan checks. Labels are small fixed sets: never a player, card, boss or challenge id
/// (<c>pack</c> is a configured pack type).
/// </summary>
public sealed class EconomyMetrics : IAuthMetrics, IOutboxMetrics
{
    public const string MeterName = "Rpg.EconomyApi";

    private readonly ConcurrentDictionary<string, HealthStatus> _dependencyHealth = new();
    private readonly Counter<long> _cacheErrors;
    private readonly Counter<long> _authRejected;
    private readonly Counter<long> _authForbidden;
    private readonly Counter<long> _ruleChanges;
    private readonly Counter<long> _cycleResets;
    private readonly Counter<long> _walletReads;
    private readonly Counter<long> _redrives;
    private readonly Counter<long> _packsOpened;
    private readonly Counter<long> _packsBought;
    private readonly Counter<long> _packsRefunded;
    private readonly Counter<long> _packRefundGems;
    private readonly Counter<long> _packRefundFailures;
    private readonly Counter<long> _packCards;
    private readonly Counter<long> _packPity;
    private readonly Counter<long> _cardsDusted;
    private readonly Counter<long> _cardsCrafted;
    private readonly Counter<long> _gemsSpent;
    private readonly Counter<long> _dustMoved;
    private readonly Counter<long> _cardRefusals;
    private readonly Counter<long> _accountReplays;
    private readonly Counter<long> _accountSessions;
    private readonly Histogram<double> _cardActionDuration;
    private readonly Counter<long> _cardCatalogReads;
    private readonly Counter<long> _cardRuleChanges;
    private readonly Counter<long> _rewardRuleLookups;
    private readonly Counter<long> _completionMarks;
    private readonly Counter<long> _payouts;
    private readonly Counter<long> _gemsPaid;
    private readonly Histogram<double> _payoutDelay;
    private readonly Counter<long> _runStartChecks;
    private readonly Histogram<double> _runStartDuration;
    private readonly Counter<long> _fences;
    private readonly Counter<long> _orphanChecks;
    private readonly Counter<long> _runLockFacts;
    private readonly Counter<long> _outboxPublished;
    private readonly Histogram<double> _outboxPublishDuration;
    private readonly Counter<long> _giftsSent;
    private readonly Counter<long> _giftClaims;
    private long _giftsHeldGems = -1;
    private volatile OutboxCounts? _outbox;   // one reference: never read half written
    private long _packsOwned = -1;
    private long _cardsOwned = -1;
    private long _runLocks = -1;

    public EconomyMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        meter.CreateObservableGauge("rpg.dependency_health",
            () => _dependencyHealth.Select(kv => new Measurement<double>(
                kv.Value switch { HealthStatus.Healthy => 1.0, HealthStatus.Degraded => 0.5, _ => 0.0 },
                new KeyValuePair<string, object?>("dependency", kv.Key))),
            description: "1 healthy, 0.5 degraded, 0 unhealthy. Updated by the health-check publisher.");
        _cacheErrors = meter.CreateCounter<long>("rpg.cache_errors", description: "Redis operations that failed and were treated as a miss, by operation.");
        _authRejected = meter.CreateCounter<long>("rpg.auth_rejected", description: "Requests refused 401, by reason (spec player-auth 5).");
        _authForbidden = meter.CreateCounter<long>("rpg.auth_forbidden", description: "Requests refused 403 by the role they lacked.");
        _ruleChanges = meter.CreateCounter<long>("rpg.reward_rule_changes", description: "Reward-rule admin writes, by result.");
        _cycleResets = meter.CreateCounter<long>("rpg.reward_cycle_resets", description: "Reward cycle resets, by result (spec economy-challenges 5).");
        _walletReads = meter.CreateCounter<long>("rpg.wallet_reads", description: "Wallet reads by where the answer came from.");
        _redrives = meter.CreateCounter<long>("rpg.redrives", description: "Parked rows put back to work by an operator, by target.");
        _packsOpened = meter.CreateCounter<long>("rpg.packs_opened", description: "Packs opened, by pack type.");
        _packsBought = meter.CreateCounter<long>("rpg.packs_bought", description: "Packs bought, by pack type (spec pack-shop 5).");
        _packsRefunded = meter.CreateCounter<long>("rpg.packs_refunded",
            description: "Unopened packs paid back in gems when their type was retired with a refund, by pack type (spec pack-shop 2.5).");
        _packRefundGems = meter.CreateCounter<long>("rpg.pack_refund_gems", description: "Gems paid back for refunded packs.");
        _packRefundFailures = meter.CreateCounter<long>("rpg.pack_refund_failures",
            description: "Refunds not paid, by pack type and reason: held (packs no buy row prices, waiting for a support check) or error.");
        meter.CreateObservableGauge("rpg.packs_owned",
            () => Interlocked.Read(ref _packsOwned) is var count and >= 0 ? [new Measurement<long>(count)] : Array.Empty<Measurement<long>>(),
            description: "Unopened packs across all players (SUM of pack_inventory.count), recomputed every Monitors:Interval.");
        _packCards = meter.CreateCounter<long>("rpg.pack_cards", description: "Cards drawn from packs, by rarity and whether they were duplicates.");
        _packPity = meter.CreateCounter<long>("rpg.pack_pity_triggers", description: "Cards forced by a pity timer, by rarity.");
        _cardsDusted = meter.CreateCounter<long>("rpg.cards_dusted", description: "Cards dusted.");
        _cardsCrafted = meter.CreateCounter<long>("rpg.cards_crafted", description: "Cards crafted.");
        _gemsSpent = meter.CreateCounter<long>("rpg.gems_spent", description: "Gems spent, by reason.");
        _dustMoved = meter.CreateCounter<long>("rpg.dust", description: "Dust moved: direction in (faucet) or out (sink), by reason.");
        _cardRefusals = meter.CreateCounter<long>("rpg.card_actions_refused", description: "Account actions refused, by action and reason.");
        _accountReplays = meter.CreateCounter<long>("rpg.account_request_replays", description: "Account requests answered from the request log, by action.");
        _accountSessions = meter.CreateCounter<long>("rpg.account_sessions_started",
            description: "Account sessions started (spec account-session: each login fences the older ones).");
        _cardActionDuration = meter.CreateHistogram<double>("rpg.account_action_duration", unit: "s",
            description: "The whole transaction of one account action.");
        _cardCatalogReads = meter.CreateCounter<long>("rpg.card_catalog_reads", description: "Catalog reads by where the answer came from.");
        _cardRuleChanges = meter.CreateCounter<long>("rpg.card_rule_changes", description: "Pack-type and card-rate admin writes, by kind.");
        meter.CreateObservableGauge("rpg.cards_owned",
            () => Interlocked.Read(ref _cardsOwned) is var count and >= 0 ? [new Measurement<long>(count)] : Array.Empty<Measurement<long>>(),
            description: "Card holdings across all players (rows of card_holdings), recomputed every Monitors:Interval.");
        _rewardRuleLookups = meter.CreateCounter<long>("rpg.reward_rule_lookups",
            description: "Reward-rule lookups of the payouts, by result (found | missing | retired | expired).");
        _completionMarks = meter.CreateCounter<long>("rpg.completion_marks", description: "Completion marks claimed by the payouts, by result (new | existing).");
        _payouts = meter.CreateCounter<long>("rpg.economy_payouts",
            description: "Verified battles the payout consumer looked at, by result (granted | already_marked | no_rule | retired | expired | bad_id | no_facts | no_reward).");
        _gemsPaid = meter.CreateCounter<long>("rpg.economy_gems_paid", description: "Gems paid: for verified battles, and for claimed gifts (spec player-inbox 5; rpg_economy_gift_claims_total tells them apart).");
        _payoutDelay = meter.CreateHistogram<double>("rpg.economy_payout_delay", unit: "s",
            description: "From a battle's ActionVerified (its occurred-at) to its payout committed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300] });
        _runStartChecks = meter.CreateCounter<long>("rpg.economy_run_starts",
            description: "Run-start calls from Runs, by result (locked | replayed | session_replaced | character_locked) (spec economy-split E7).");
        _runStartDuration = meter.CreateHistogram<double>("rpg.economy_run_start_duration", unit: "s",
            description: "The run-start call's transaction (fence, ownership, pool, lock).");
        _fences = meter.CreateCounter<long>("rpg.economy_fences", description: "Session fence calls from Runs, by result (ok | session_replaced) (spec economy-split E10).");
        _orphanChecks = meter.CreateCounter<long>("rpg.economy_orphan_checks",
            description: "Run locks checked with Runs before a dust they would refuse, by outcome (orphans: kept | dropped | ended | runs_unavailable; a run that may have just ended: released_ended | ended_check_kept | ended_check_unavailable) (spec economy-split E8).");
        _runLockFacts = meter.CreateCounter<long>("rpg.economy_run_lock_facts",
            description: "Run facts applied to the run locks, by type and result (seen | released | no_lock).");
        meter.CreateObservableGauge("rpg.economy_run_locks",
            () => Interlocked.Read(ref _runLocks) is var count and >= 0 ? [new Measurement<long>(count)] : Array.Empty<Measurement<long>>(),
            description: "Open run locks (a run that holds its player's cards), recomputed every Monitors:Interval.");
        meter.CreateObservableGauge("rpg.economy_consumer_lag",
            () => _consumerLag.Select(kv => new Measurement<long>(kv.Value, new KeyValuePair<string, object?>("group", kv.Key))),
            description: "End offset minus the group's committed offset, summed over the topic's partitions, per consumer group (rpg-economy-runs on run.verified, rpg-economy-locks on run.facts).");
        meter.CreateObservableGauge("rpg.economy_payouts_paused",
            () => _payoutsPaused is { } paused ? [new Measurement<int>(paused() ? 1 : 0)] : Array.Empty<Measurement<int>>(),
            description: "1 while settlement (or EconomyRuns:Enabled) pauses the payout consumer: rpg-economy-runs' lag then grows by design (spec economy-split PR 4b alerts).");
        meter.CreateObservableGauge("rpg.economy_grants_paused",
            () => _grantsPaused is { } paused ? [new Measurement<int>(paused() ? 1 : 0)] : Array.Empty<Measurement<int>>(),
            description: "1 while settlement (or EconomyGrants:Enabled) pauses the challenge grant consumer: rpg-economy-grants' lag then grows by design (spec challenges).");
        // Spec economy-split E15, F27: Economy's outbox, under the shared relay's names (Runs' are the same: the job label tells them apart).
        _outboxPublished = meter.CreateCounter<long>("rpg.outbox_published",
            description: "Outbox rows the relay tried to publish, by destination, type and result (economy facts onto economy.facts).");
        _outboxPublishDuration = meter.CreateHistogram<double>("rpg.outbox_publish_duration", unit: "s",
            description: "Time to publish one outbox row (to the confirm), by destination.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10] });
        meter.CreateObservableGauge("rpg.outbox_pending",
            () => _outbox is { } o ? [new Measurement<long>(o.Pending, Kafka)] : Array.Empty<Measurement<long>>(),
            description: "economy_outbox rows not yet published and not dead-lettered, recomputed from Postgres every Monitors:Interval.");
        meter.CreateObservableGauge("rpg.outbox_oldest_unpublished_age",
            () => _outbox is { } o ? [new Measurement<double>(o.OldestAge, Kafka)] : Array.Empty<Measurement<double>>(),
            unit: "s", description: "Age of the oldest unpublished economy_outbox row: how long economy facts have been waiting (0 when none).");
        meter.CreateObservableGauge("rpg.outbox_dead_lettered",
            () => _outbox is { } o ? [new Measurement<long>(o.Dead, Kafka)] : Array.Empty<Measurement<long>>(),
            description: "economy_outbox rows dead-lettered (a missing topic, an unreadable row) and waiting for a human.");
        // Spec player-inbox 5: gifts held until claimed. Claims add their gems to rpg_economy_gems_paid.
        _giftsSent = meter.CreateCounter<long>("rpg.economy_gifts_sent", description: "Gifts held for a player by an operator's send, by result (sent | duplicate | invalid).");
        _giftClaims = meter.CreateCounter<long>("rpg.economy_gift_claims", description: "Gifts claimed by players, by result (paid | already | paused).");
        meter.CreateObservableGauge("rpg.economy_gifts_held_gems",
            () => Interlocked.Read(ref _giftsHeldGems) is var gems and >= 0 ? [new Measurement<long>(gems)] : Array.Empty<Measurement<long>>(),
            description: "Gems held in gifts not claimed yet.");
        RunFacts = new RunFactsConsumerMetrics(meter);
        // Spec challenges 5 (slice 4j): the grants of ChallengeCompleted. Their events count in rpg_economy_consumer_* (topic
        // challenge.facts); their parked rows have their own table and gauge (never the payouts' alert, F12, F26).
        _grants = meter.CreateCounter<long>("rpg.economy_grants", description: "ChallengeCompleted grants, by result (paid | duplicate | parked).");
        _grantDelay = meter.CreateHistogram<double>("rpg.economy_grant_delay", unit: "s",
            description: "From a ChallengeCompleted's change (its occurred-at) to its grant committed.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60, 300] });
        meter.CreateObservableGauge("rpg.economy_grants_parked",
            () => Interlocked.Read(ref _grantsParked) is var rows and >= 0 ? [new Measurement<long>(rows)] : Array.Empty<Measurement<long>>(),
            description: "Rows in economy_grant_parked_events (challenge grants waiting for an operator: money).");
        Grants = new GrantConsumerMetrics(RunFacts, this);
    }

    private readonly Counter<long> _grants;
    private readonly Histogram<double> _grantDelay;
    private long _grantsParked = -1;

    /// <summary>The grant consumer's shared-host instruments: the run facts' (by topic), with its own parked gauge.</summary>
    public IFactConsumerMetrics Grants { get; }

    /// <param name="result">paid | duplicate | parked.</param>
    public void Grant(string result, long gems, TimeSpan? delay)
    {
        _grants.Add(1, new KeyValuePair<string, object?>("result", result));
        if (gems > 0)
        {
            _gemsPaid.Add(gems);
        }

        if (delay is { } d)
        {
            _grantDelay.Record(Math.Max(0, d.TotalSeconds));
        }
    }

    public void SetGrantsParked(long rows) => Interlocked.Exchange(ref _grantsParked, rows);

    /// <summary>The shared host's calls for the grant group: everything as the run facts', but parking counts as a grant result too.</summary>
    private sealed class GrantConsumerMetrics(IFactConsumerMetrics inner, EconomyMetrics owner) : IFactConsumerMetrics
    {
        public void Event(string topic, string type, string result)
        {
            inner.Event(topic, type, result);
            if (result == FactResults.Parked)
            {
                owner.Grant("parked", 0, null);
            }
        }

        public void Process(string mode, TimeSpan elapsed) => inner.Process(mode, elapsed);

        public void BatchSize(int messages) => inner.BatchSize(messages);

        public void EndToEnd(string topic, TimeSpan delay) => inner.EndToEnd(topic, delay);

        public void CommitFailure() => inner.CommitFailure();

        public void DlqFailure() => inner.DlqFailure();

        public void SetParked(long rows) => owner.SetGrantsParked(rows);
    }

    /// <param name="result">sent | duplicate | invalid | reused.</param>
    public void GiftSent(string result, int gifts)
    {
        if (gifts > 0 || result is "invalid" or "reused")
        {
            _giftsSent.Add(Math.Max(1, gifts), new KeyValuePair<string, object?>("result", result));
        }
    }

    /// <param name="result">paid | already | paused | expired (spec data-retention DR15: a claim refused 1705).</param>
    public void GiftClaim(string result, int gifts, int gems)
    {
        if (gifts > 0 || result is "paused" or "expired")
        {
            _giftClaims.Add(Math.Max(1, gifts), new KeyValuePair<string, object?>("result", result));
        }

        if (gems > 0)
        {
            _gemsPaid.Add(gems);
        }
    }

    public void SetGiftsHeldGems(long gems) => Interlocked.Exchange(ref _giftsHeldGems, gems);

    private static readonly KeyValuePair<string, object?> Kafka = new("destination", OutboxDestination.Kafka);

    /// <summary>destination: kafka; type: an economy fact type; result: ok | failed.</summary>
    public void OutboxPublished(string destination, string type, string result) => _outboxPublished.Add(1,
        new KeyValuePair<string, object?>("destination", destination), new KeyValuePair<string, object?>("type", type),
        new KeyValuePair<string, object?>("result", result));

    public void OutboxPublishDuration(string destination, TimeSpan duration) => _outboxPublishDuration.Record(
        duration.TotalSeconds, new KeyValuePair<string, object?>("destination", destination));

    /// <summary>Set by <c>EconomyMonitor</c> (one destination: kafka).</summary>
    public void SetOutbox(long pending, double oldestAgeSeconds, long deadLettered) =>
        _outbox = new OutboxCounts(pending, Math.Max(0, oldestAgeSeconds), deadLettered);

    private sealed record OutboxCounts(long Pending, double OldestAge, long Dead);

    private Func<bool>? _payoutsPaused;

    /// <summary>Wires <c>rpg_economy_payouts_paused</c> (read from the options at startup: settlement is a deployment setting).</summary>
    public void WatchPayoutsPaused(Func<bool> paused) => _payoutsPaused = paused;

    private Func<bool>? _grantsPaused;

    /// <summary>Wires <c>rpg_economy_grants_paused</c> (read from the options at startup, as the payouts').</summary>
    public void WatchGrantsPaused(Func<bool> paused) => _grantsPaused = paused;

    private readonly ConcurrentDictionary<string, long> _consumerLag = new();

    /// <param name="group">The unprefixed group name (three values): never an id.</param>
    public void SetConsumerLag(string group, long messages) => _consumerLag[group] = messages;

    /// <summary>The run-facts consumer's shared-host instruments (spec economy-split E14), <c>rpg_economy_consumer_*</c>.</summary>
    public IFactConsumerMetrics RunFacts { get; }

    public void SetDependencyHealth(string dependency, HealthStatus status) => _dependencyHealth[dependency] = status;

    /// <summary>operation: get | set | delete.</summary>
    public void CacheError(string operation) => _cacheErrors.Add(1, new KeyValuePair<string, object?>("operation", operation));

    public void AuthRejected(string reason) => _authRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void AuthForbidden(string role) => _authForbidden.Add(1, new KeyValuePair<string, object?>("role", role));

    /// <summary>result: ok | invalid | forbidden.</summary>
    public void RewardRuleChange(string result) => _ruleChanges.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>result: ok | unknown | forbidden | invalid.</summary>
    public void RewardCycleReset(string result) => _cycleResets.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>source: redis | postgres.</summary>
    public void WalletRead(string source) => _walletReads.Add(1, new KeyValuePair<string, object?>("source", source));

    public void Redriven(string target, long rows) => _redrives.Add(rows, new KeyValuePair<string, object?>("target", target));

    public void PackOpened(string pack) => _packsOpened.Add(1, new KeyValuePair<string, object?>("pack", pack));

    public void PacksBought(string pack, int count, int gems)
    {
        _packsBought.Add(count, new KeyValuePair<string, object?>("pack", pack));
        _gemsSpent.Add(gems, new KeyValuePair<string, object?>("reason", "pack"));
    }

    public void SetPacksOwned(long count) => Interlocked.Exchange(ref _packsOwned, count);

    /// <summary>reason: held | error.</summary>
    public void PackRefundFailed(string pack, string reason) => _packRefundFailures.Add(1,
        new KeyValuePair<string, object?>("pack", pack), new KeyValuePair<string, object?>("reason", reason));

    public void PacksRefunded(string pack, int count, int gems)
    {
        _packsRefunded.Add(count, new KeyValuePair<string, object?>("pack", pack));
        _packRefundGems.Add(gems);
    }

    public void PackCard(string rarity, bool duplicate, bool pity, int dust)
    {
        _packCards.Add(1, new KeyValuePair<string, object?>("rarity", rarity),
            new KeyValuePair<string, object?>("duplicate", duplicate ? "true" : "false"));
        if (pity)
        {
            _packPity.Add(1, new KeyValuePair<string, object?>("rarity", rarity));
        }

        if (dust > 0)
        {
            _dustMoved.Add(dust, new KeyValuePair<string, object?>("direction", "in"), new KeyValuePair<string, object?>("reason", "duplicate"));
        }
    }

    public void CardDusted(int dust)
    {
        _cardsDusted.Add(1);
        _dustMoved.Add(dust, new KeyValuePair<string, object?>("direction", "in"), new KeyValuePair<string, object?>("reason", "dust"));
    }

    public void CardCrafted(int dust)
    {
        _cardsCrafted.Add(1);
        _dustMoved.Add(dust, new KeyValuePair<string, object?>("direction", "out"), new KeyValuePair<string, object?>("reason", "craft"));
    }

    public void CardActionRefused(string action, string reason) => _cardRefusals.Add(1,
        new KeyValuePair<string, object?>("action", action), new KeyValuePair<string, object?>("reason", reason));

    public void AccountReplay(string action) => _accountReplays.Add(1, new KeyValuePair<string, object?>("action", action));

    public void AccountSessionStarted() => _accountSessions.Add(1);

    public void CardActionDuration(string action, TimeSpan duration) => _cardActionDuration.Record(duration.TotalSeconds,
        new KeyValuePair<string, object?>("action", action));

    public void CardCatalogRead(string source) => _cardCatalogReads.Add(1, new KeyValuePair<string, object?>("source", source));

    public void CardRuleChange(string kind) => _cardRuleChanges.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public void SetCardsOwned(long count) => Interlocked.Exchange(ref _cardsOwned, count);

    /// <summary>result: found | missing | retired | expired.</summary>
    public void RewardRuleLookups(string result, int count)
    {
        if (count > 0)
        {
            _rewardRuleLookups.Add(count, new KeyValuePair<string, object?>("result", result));
        }
    }

    /// <summary>result: new | existing.</summary>
    public void CompletionMarks(string result, int count)
    {
        if (count > 0)
        {
            _completionMarks.Add(count, new KeyValuePair<string, object?>("result", result));
        }
    }

    /// <param name="result">granted | already_marked | no_rule | retired | expired | bad_id | no_facts | no_reward.</param>
    public void Payout(string result, long gems, TimeSpan? delay)
    {
        _payouts.Add(1, new KeyValuePair<string, object?>("result", result));
        if (gems > 0)
        {
            _gemsPaid.Add(gems);
        }

        if (delay is { } elapsed)
        {
            _payoutDelay.Record(Math.Max(0, elapsed.TotalSeconds));
        }
    }

    /// <param name="result">locked | replayed | session_replaced | character_locked.</param>
    public void RunStartCheck(string result, TimeSpan elapsed)
    {
        _runStartChecks.Add(1, new KeyValuePair<string, object?>("result", result));
        _runStartDuration.Record(elapsed.TotalSeconds);
    }

    /// <param name="result">ok | session_replaced.</param>
    public void Fence(string result) => _fences.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <param name="outcome">kept | dropped | ended | runs_unavailable (orphans); released_ended | ended_check_kept |
    /// ended_check_unavailable (a lock that would refuse a dust, its run possibly just ended, review 4b).</param>
    public void OrphanCheck(string outcome) => _orphanChecks.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <param name="type">RunStarted | RunEnded.</param>
    /// <param name="result">seen | released | no_lock.</param>
    public void RunLockFact(string type, string result) => _runLockFacts.Add(1,
        new KeyValuePair<string, object?>("type", type), new KeyValuePair<string, object?>("result", result));

    public void SetRunLocks(long count) => Interlocked.Exchange(ref _runLocks, count);

    private sealed class RunFactsConsumerMetrics : IFactConsumerMetrics
    {
        private readonly Counter<long> _events;
        private readonly Histogram<double> _process;
        private readonly Histogram<int> _batch;
        private readonly Histogram<double> _delay;
        private readonly Counter<long> _commitFailures;
        private readonly Counter<long> _dlqFailures;
        private long _parked = -1;

        public RunFactsConsumerMetrics(Meter meter)
        {
            _events = meter.CreateCounter<long>("rpg.economy_consumer_events",
                description: "Run facts the consumer handled, by topic, type and result.");
            _process = meter.CreateHistogram<double>("rpg.economy_consumer_process", unit: "s",
                description: "One handled batch of run facts, by mode (batch | single).");
            _batch = meter.CreateHistogram<int>("rpg.economy_consumer_batch_size", description: "Run facts per handled batch.");
            _delay = meter.CreateHistogram<double>("rpg.economy_consumer_delay", unit: "s",
                description: "From a run fact's change to its handling by the consumer.");
            _commitFailures = meter.CreateCounter<long>("rpg.economy_consumer_commit_failures",
                description: "Offset commits of the consumer that failed.");
            _dlqFailures = meter.CreateCounter<long>("rpg.economy_consumer_dlq_failures",
                description: "Parked run facts whose copy on economy-runs.dlq was not produced (economy_parked_events holds them).");
            meter.CreateObservableGauge("rpg.economy_runs_parked",
                () => Interlocked.Read(ref _parked) is var rows and >= 0 ? [new Measurement<long>(rows)] : Array.Empty<Measurement<long>>(),
                description: "Rows in economy_parked_events (run facts waiting for a redrive).");
        }

        public void Event(string topic, string type, string result) => _events.Add(1, new KeyValuePair<string, object?>("topic", topic),
            new KeyValuePair<string, object?>("type", type), new KeyValuePair<string, object?>("result", result));

        public void Process(string mode, TimeSpan elapsed) => _process.Record(elapsed.TotalSeconds,
            new KeyValuePair<string, object?>("mode", mode));

        public void BatchSize(int messages) => _batch.Record(messages);

        public void EndToEnd(string topic, TimeSpan delay) => _delay.Record(Math.Max(0, delay.TotalSeconds));

        public void CommitFailure() => _commitFailures.Add(1);

        public void DlqFailure() => _dlqFailures.Add(1);

        public void SetParked(long rows) => Interlocked.Exchange(ref _parked, rows);
    }
}
