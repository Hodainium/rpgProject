using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec analytics-economy 6.2, projector level (the handlers called directly with built envelopes): every economy fact type lands in
/// its table with every column, the challenge grant's id and tier apart (AE12), an empty run id stored as null,
/// PlayerSessionStarted and a GiftSent's text not kept (AE9); F1, F2, F3, F4, F8; and the reconciliation of balances and flows (F7).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class EconomyProjectionTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset At = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    private async Task<AnalyticsFactory> NewAsync()
    {
        var factory = await AnalyticsFactory.CreateAsync(stack, settings: new Dictionary<string, string?>
        {
            ["Analytics:ConsumerEnabled"] = "false",
            ["Analytics:EconomyConsumerEnabled"] = "false",
            ["Analytics:ChallengesConsumerEnabled"] = "false",
        }, kafkaTopics: false);
        await factory.MigrateAsync();
        return factory;
    }

    /// <summary>Projects each fact through its own projector, one batch per topic, in order.</summary>
    private static async Task<List<string>> ProjectAsync(AnalyticsFactory factory, IEnumerable<StreamFact> facts)
    {
        var results = new List<string>();
        foreach (var fact in facts)
        {
            results.AddRange(await Projector(factory, fact).ProjectBatchAsync([fact.Message()], Ct));
        }

        return results;
    }

    private static TableFactProjector Projector(AnalyticsFactory factory, StreamFact fact) =>
        fact.Topic == ChallengeFactTopics.ChallengeFacts ? factory.ChallengeProjector : factory.EconomyProjector;

    private static Task<List<string>> Rows(AnalyticsFactory factory, string sql, params object[] values) =>
        ViewSnapshot.RowsAsync(factory.Data, sql, values);

    private static Task<long> Count(AnalyticsFactory factory, string sql, params object[] values) =>
        ViewSnapshot.CountAsync(factory.Data, sql, values);

    [Fact]
    public async Task GemsCredited_IsStoredWithEveryColumn_AndItsBalance_AndAnEmptyRunIdAsNull()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var run = Guid.NewGuid();
        var mark = stream.Credit(player, 25, GemsCreditedReasons.CompletionMark, "boss/lich", cycleKey: "w:2026-49", runId: run,
            characterId: "warrior");
        var refund = stream.Credit(player, 300, GemsCreditedReasons.Refund);
        Assert.Equal([FactResults.Processed, FactResults.Processed], await ProjectAsync(factory, stream.Facts));

        Assert.Equal(new[]
            {
                $"{mark.EventId}|{player}|{run}|completion_mark|25|boss/lich||warrior|w:2026-49||2026-12-10 08:00:01+00",
                $"{refund.EventId}|{player}||refund|300||||||2026-12-10 08:00:02+00",
            }.Order(StringComparer.Ordinal),
            await Rows(factory,
                """
                SELECT concat_ws('|', event_id, player_id, coalesce(run_id::text, ''), reason, amount, coalesce(challenge_id, ''),
                  coalesce(tier::text, ''), coalesce(character_id, ''), coalesce(cycle_key, ''), coalesce(gift_id::text, ''),
                  to_char(occurred_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS') || '+00')
                FROM gem_credits
                """));
        Assert.Equal([$"{player}|325|2||"], await Rows(factory,
            "SELECT concat_ws('|', player_id, gems, gems_version, coalesce(dust::text, ''), coalesce(dust_version::text, '')) FROM wallet_balances"));
    }

    /// <summary>AE12: a grant's challenge id and tier as sent, two columns; a grant from before AE12 keeps its combined id, tier null.</summary>
    [Fact]
    public async Task ChallengeGrant_StoresTheChallengeAndTheTierApart()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        stream.Grant(player, "slime_slayer", 2, 150, "2026-W50");
        stream.Credit(player, 100, GemsCreditedReasons.ChallengeGrant, "slime_slayer/t1", cycleKey: "once");   // before AE12
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal(["slime_slayer/t1|", "slime_slayer|2"], await Rows(factory,
            "SELECT concat_ws('|', challenge_id, coalesce(tier::text, '')) FROM gem_credits"));
    }

    [Fact]
    public async Task PackBought_PackOpened_PackRefunded_AreStoredWithEveryColumn()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var opening = Guid.NewGuid();
        stream.Credit(player, 500);
        var buy = stream.Buy(player, "descent-pack", 3, 100, packVersion: 4);
        var open = stream.Open(player, "descent-pack",
            [EconomyStream.Card("item.ember_ring", "Rare"), EconomyStream.Card("item.lucky_coin", dust: 5), EconomyStream.Card("hero.lich", "Mythic", pity: true)],
            opening, packVersion: 4);
        var refund = stream.Refund(player, "descent-pack", 1, 100, packVersion: 5);
        Assert.All(await ProjectAsync(factory, stream.Facts), r => Assert.Equal(FactResults.Processed, r));

        Assert.Equal([$"{buy.EventId}|{player}|descent-pack|4|3|100"], await Rows(factory,
            "SELECT concat_ws('|', event_id, player_id, pack_id, pack_version, count, price_each) FROM pack_buys"));
        Assert.Equal([$"{opening}|{open.EventId}|{player}|descent-pack|4"], await Rows(factory,
            "SELECT concat_ws('|', opening_id, event_id, player_id, pack_id, pack_version) FROM pack_openings"));
        Assert.Equal(["0|item.ember_ring|Rare|f|0|f", "1|item.lucky_coin|Common|t|5|f", "2|hero.lich|Mythic|f|0|t"],
            await Rows(factory, "SELECT concat_ws('|', ordinal, card_id, rarity, auto_dusted, dust_gained, pity) FROM pack_cards"));
        Assert.Equal([$"{refund.EventId}|{player}|descent-pack|5|1|100"], await Rows(factory,
            "SELECT concat_ws('|', event_id, player_id, pack_id, pack_version, count, gems) FROM pack_refunds"));
        // Gems: 500 - 300 + 100 (the refund's own credit, version 4); dust: 5 as of the opening (version 3).
        Assert.Equal([$"{player}|300|4|5|3"], await Rows(factory,
            "SELECT concat_ws('|', player_id, gems, gems_version, dust, dust_version) FROM wallet_balances"));
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM gem_credits WHERE reason = 'refund' AND amount = 100"));
    }

    [Fact]
    public async Task CardDusted_AndCardCrafted_AreStoredWithEveryColumn()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var dusted = stream.Dusted(player, "item.ember_ring", "Rare", 20);
        var crafted = stream.Crafted(player, "hero.lich", "Mythic", 15);
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal([$"{dusted.EventId}|{player}|item.ember_ring|Rare|20"], await Rows(factory,
            "SELECT concat_ws('|', event_id, player_id, card_id, rarity, dust) FROM card_dusts"));
        Assert.Equal([$"{crafted.EventId}|{player}|hero.lich|Mythic|15"], await Rows(factory,
            "SELECT concat_ws('|', event_id, player_id, card_id, rarity, cost) FROM card_crafts"));
        Assert.Equal([$"{player}||5|2"], await Rows(factory,
            "SELECT concat_ws('|', player_id, coalesce(gems::text, ''), dust, dust_version) FROM wallet_balances"));
    }

    /// <summary>
    /// AE9: a gift's gems and id are kept, never its text. A session start without a name (written before live-dashboard L17) is
    /// processed and keeps nothing.
    /// </summary>
    [Fact]
    public async Task GiftSent_KeepsNoText_AndASessionWithoutAName_KeepsNothing()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var giftId = Guid.NewGuid();
        stream.Gift(player, 50, giftId);
        stream.Session(player);
        Assert.Equal([FactResults.Processed, FactResults.Processed], await ProjectAsync(factory, stream.Facts));

        Assert.Equal([$"{giftId}|{player}|50"], await Rows(factory, "SELECT concat_ws('|', gift_id, player_id, gems) FROM gifts_sent"));
        Assert.Equal(["gems", "gift_id", "occurred_at", "player_id"], await Rows(factory,
            "SELECT column_name::text FROM information_schema.columns WHERE table_name = 'gifts_sent'"));
        Assert.Equal(2, await Count(factory, "SELECT count(*) FROM processed_events"));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM players"));            // no name, nothing kept
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM wallet_balances"));    // a gift changes no wallet
    }

    /// <summary>Spec data-retention DR15: a GiftExpired is kept once by its gift id; the same expiry again adds nothing.</summary>
    [Fact]
    public async Task GiftExpired_IsKeptOnceByItsGiftId()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var giftId = Guid.NewGuid();
        stream.Gift(player, 50, giftId, At.AddDays(-30));
        stream.Expired(player, giftId, 50, At.AddDays(-30), At);
        stream.Expired(player, giftId, 50, At.AddDays(-30), At.AddMinutes(10));   // another event id, same gift: the first stays

        Assert.Equal([FactResults.Processed, FactResults.Processed, FactResults.Processed], await ProjectAsync(factory, stream.Facts));
        Assert.Equal([$"{giftId}|{player}|50"], await Rows(factory, "SELECT concat_ws('|', gift_id, player_id, gems) FROM gifts_expired"));
        Assert.Equal(1, await Count(factory,
            $"SELECT count(*) FROM gifts_expired WHERE expired_at = '{At.UtcDateTime:O}'::timestamptz"));
    }

    /// <summary>Spec data-retention DR6, F5: redelivered after its processed row was purged, a fact is skipped by the group's watermark.</summary>
    [Fact]
    public async Task AFactRedeliveredAfterThePurge_IsSkippedByTheWatermark()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var gift = stream.Gift(Guid.NewGuid(), 50).Message(offset: 12) with { HighWatermark = 100, TopicId = "ZWNvbm9teS1mYWN0cy0wMQ" };
        var watermark = factory.Services.GetRequiredService<FactWatermark<EconomyFactProjector>>();

        Assert.Equal([FactResults.Processed], await factory.EconomyProjector.ProjectBatchAsync([gift], Ct, watermark));
        await Count(factory, "WITH gone AS (DELETE FROM processed_events RETURNING 1) SELECT count(*) FROM gone");
        await Count(factory, "WITH gone AS (DELETE FROM gifts_sent RETURNING 1) SELECT count(*) FROM gone");   // only the watermark stops it now
        var again = await factory.EconomyProjector.ProjectBatchAsync([gift], Ct, watermark);

        Assert.Equal([FactResults.Duplicate], again);
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM gifts_sent"));
        Assert.Equal(12, await Count(factory, "SELECT applied_offset FROM consumer_offsets"));
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM consumer_offsets WHERE topic_id = 'ZWNvbm9teS1mYWN0cy0wMQ'"));   // spec topic-ids 6.3
    }

    [Fact]
    public async Task ChallengeCompleted_IsStoredWithEveryColumn()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var run = Guid.NewGuid();
        var completed = stream.Completed(player, "slime_slayer", 2, 150, "2026-W50", tierCount: 5, runId: run);
        await ProjectAsync(factory, stream.Facts);

        Assert.Equal([$"{completed.EventId}|{player}|slime_slayer|2|2026-W50|{run}|5|gems|150|standard|2|2026-12-10 08:00:01"],
            await Rows(factory,
                """
                SELECT concat_ws('|', event_id, player_id, challenge_id, tier, cycle_key, run_id, tier_count, currency, amount, reward_rule,
                  rule_version, to_char(completed_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS'))
                FROM challenge_completions
                """));
    }

    /// <summary>F1: redelivered in one batch, in another batch, and with its processed row gone (the natural keys hold).</summary>
    [Fact]
    public async Task EconomyProjector_SameFactTwice_CountsOnce()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var opening = Guid.NewGuid();
        var open = stream.Open(player, "descent-pack", [EconomyStream.Card("a"), EconomyStream.Card("b", dust: 5)], opening);
        var buy = stream.Buy(player, "descent-pack", 1, 100);

        Assert.Equal([FactResults.Processed, FactResults.Duplicate, FactResults.Processed],
            await factory.EconomyProjector.ProjectBatchAsync([open.Message(0), open.Message(1), buy.Message(2)], Ct));
        Assert.Equal([FactResults.Duplicate, FactResults.Duplicate],
            await factory.EconomyProjector.ProjectBatchAsync([open.Message(0), buy.Message(2)], Ct));

        await using (var forget = factory.Data.CreateCommand("DELETE FROM processed_events"))
        {
            await forget.ExecuteNonQueryAsync(Ct);
        }

        // The same opening under a new event id (no processed row can catch it): its key is the opening.
        var again = new StreamFact(open.Topic, open.Type, Guid.NewGuid(), player, Guid.Empty, open.Envelope);
        await factory.EconomyProjector.ProjectBatchAsync([open.Message(0), again.Message(3), buy.Message(2)], Ct);
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM pack_openings"));
        Assert.Equal(2, await Count(factory, "SELECT count(*) FROM pack_cards"));
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM pack_buys"));
    }

    /// <summary>F1: one completion per event and per (player, challenge, tier, cycle).</summary>
    [Fact]
    public async Task Challenges_SameFactTwice_CountsOnce()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var completed = stream.Completed(player, "slime_slayer", 1, 100);
        Assert.Equal([FactResults.Processed, FactResults.Duplicate],
            await factory.ChallengeProjector.ProjectBatchAsync([completed.Message(0), completed.Message(1)], Ct));

        var sameTier = new StreamFact(completed.Topic, completed.Type, Guid.NewGuid(), player, completed.RunId, completed.Envelope);
        Assert.Equal([FactResults.Processed], await factory.ChallengeProjector.ProjectBatchAsync([sameTier.Message(2)], Ct));
        Assert.Equal(1, await Count(factory, "SELECT count(*) FROM challenge_completions"));
    }

    /// <summary>F2: a redriven old fact after newer ones never rolls a balance back.</summary>
    [Fact]
    public async Task WalletBalance_OlderFactAfterNewer_KeepsNewer()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        stream.Credit(player, 100);                       // v1: 100
        stream.Buy(player, "descent-pack", 1, 60);        // v2: 40
        stream.Credit(player, 10);                        // v3: 50
        stream.Dusted(player, "a", "Common", 5);          // v4: dust 5
        stream.Crafted(player, "b", "Common", 3);         // v5: dust 2

        await ProjectAsync(factory, Enumerable.Reverse(stream.Facts));   // newest first: every older one arrives late
        Assert.Equal([$"50|3|2|5"], await Rows(factory, "SELECT concat_ws('|', gems, gems_version, dust, dust_version) FROM wallet_balances"));
        Assert.Equal((50, 2), (stream.Gems(player), stream.Dust(player)));
    }

    /// <summary>F2: a gems fact never moves dust and the other way round, whatever the versions.</summary>
    [Fact]
    public async Task WalletBalance_GemsAndDustVersionsAreSeparate()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        stream.Dusted(player, "a", "Common", 20);    // v1: dust 20
        stream.Credit(player, 100);                  // v2: gems 100
        stream.Crafted(player, "b", "Common", 5);    // v3: dust 15
        var late = stream.Credit(player, 1);         // v4: gems 101

        await ProjectAsync(factory, [late, stream.Facts[0], stream.Facts[2], stream.Facts[1]]);
        // Gems as of v4 kept against the older v2; dust as of v3 over v1, though gems' version is above both.
        Assert.Equal([$"101|4|15|3"], await Rows(factory, "SELECT concat_ws('|', gems, gems_version, dust, dust_version) FROM wallet_balances"));
    }

    /// <summary>F3: another schemaVersion, a type the envelope contradicts, no message id, no player: poison at once (parked by the host).</summary>
    [Fact]
    public async Task EconomyProjector_UnreadableFacts_ArePoisonAtOnce()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        var buy = stream.Buy(player, "descent-pack", 1, 100);
        var envelope = (FactEnvelope<PackBought>)buy.Envelope;

        FactMessage[] unreadable =
        [
            (buy with { Envelope = envelope with { SchemaVersion = 2 } }).Message(),
            (buy with { Envelope = envelope with { Type = EconomyFactTypes.PackOpened } }).Message(),
            (buy with { Envelope = envelope with { PlayerId = Guid.Empty } }).Message(),
            buy.Message() with { Headers = [.. buy.Message().Headers.Where(h => h.Key != FactTopics.MessageIdHeader)] },
            buy.Message() with { Value = "{not json"u8.ToArray() },
            (buy with { Envelope = envelope with { Payload = envelope.Payload with { PackId = "" } } }).Message(),
        ];
        foreach (var message in unreadable)
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => factory.EconomyProjector.ProjectBatchAsync([message], Ct));
            Assert.Equal(FailureClass.PoisonNow, FactFailure.Classify(failure, Ct));
        }

        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM processed_events"));
    }

    /// <summary>F4: a newer Economy's type is ignored (its offset is committed), and so is a challenge type this build does not know.</summary>
    [Fact]
    public async Task EconomyProjector_UnknownType_Ignored()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var buy = stream.Buy(Guid.NewGuid(), "descent-pack", 1, 100);
        var unknown = buy.Message() with
        {
            Headers = [.. buy.Message().Headers.Where(h => h.Key != FactTopics.TypeHeader), new(FactTopics.TypeHeader, "WalletFrozen"u8.ToArray())],
        };
        Assert.Equal([FactResults.Ignored], await factory.EconomyProjector.ProjectBatchAsync([unknown], Ct));
        Assert.Equal([FactResults.Ignored], await factory.ChallengeProjector.ProjectBatchAsync([unknown], Ct));
        Assert.Equal(0, await Count(factory, "SELECT count(*) FROM processed_events"));
    }

    /// <summary>F8: a grant parked in Economy: the completion counts, the gems granted do not until Economy pays it.</summary>
    [Fact]
    public async Task Challenges_GrantedLagsCompletionWhileParked()
    {
        await using var factory = await NewAsync();
        var stream = new EconomyStream(At);
        var player = Guid.NewGuid();
        stream.Completed(player, "slime_slayer", 1, 100);
        await ProjectAsync(factory, stream.Facts);
        Assert.True(await factory.RefreshAsync());
        Assert.Equal(["slime_slayer|1|1|100|0"], await Rows(factory,
            "SELECT concat_ws('|', challenge_id, tier, completions, amount, granted) FROM agg_challenges"));

        var grant = stream.Grant(player, "slime_slayer", 1, 100);   // Economy redrives it, and pays
        await ProjectAsync(factory, [grant]);
        Assert.True(await factory.RefreshAsync());
        Assert.Equal(["slime_slayer|1|1|100|100"], await Rows(factory,
            "SELECT concat_ws('|', challenge_id, tier, completions, amount, granted) FROM agg_challenges"));
    }

    /// <summary>
    /// F7: for accounts whose facts start at version 1, the balance snapshot equals Σ in − Σ out of the flows, per currency, and both
    /// agree with the sequence's own totals (Economy's wallets), however the facts arrived.
    /// </summary>
    [Fact]
    public async Task Reconcile_BalanceEqualsFlows()
    {
        var stream = new EconomyStream(At);
        var random = new Random(4242);
        var players = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        foreach (var player in players)
        {
            stream.Credit(player, 500);
            for (var step = 0; step < 12; step++)
            {
                switch (random.Next(8))
                {
                    case 0:
                        stream.Buy(player, "descent-pack", random.Next(1, 3), 100);
                        break;
                    case 1:
                        stream.Open(player, "descent-pack",
                            [EconomyStream.Card("a"), EconomyStream.Card("b", "Rare", dust: random.Next(0, 3) * 5),
                             EconomyStream.Card("c", dust: 5)]);
                        break;
                    case 2:
                        stream.Dusted(player, "d", "Rare", 20);
                        break;
                    case 3:
                        stream.Crafted(player, "e", "Common", random.Next(1, 10));
                        break;
                    case 4:
                        stream.Refund(player, "old-pack", 1, random.Next(0, 2) * 100);
                        break;
                    case 5:
                        stream.Credit(player, 25, GemsCreditedReasons.CompletionMark, "boss/lich", characterId: "warrior");
                        break;
                    case 6:
                        stream.Grant(player, "slime_slayer", random.Next(1, 4), 150, $"2026-W{random.Next(40, 52)}");
                        break;
                    default:
                        var gift = Guid.NewGuid();
                        stream.Gift(player, 50, gift);
                        stream.Claim(player, gift, 50);
                        break;
                }
            }
        }

        var expectedGems = players.Sum(stream.Gems);
        var expectedDust = players.Sum(stream.Dust);
        foreach (var seed in new[] { 0, 1, 2 })
        {
            await using var factory = await NewAsync();
            await ProjectAsync(factory, seed == 0 ? stream.Facts : stream.Facts.ShuffledBy(new Random(seed)));
            Assert.True(await factory.RefreshAsync());

            foreach (var (currency, expected) in new[] { ("gems", expectedGems), ("dust", expectedDust) })
            {
                var held = await Count(factory, "SELECT COALESCE((SELECT held FROM agg_balances WHERE currency = $1), 0)", currency);
                var flows = await Count(factory,
                    "SELECT COALESCE(sum(CASE direction WHEN 'in' THEN amount ELSE -amount END), 0) FROM agg_currency WHERE currency = $1",
                    currency);
                Assert.Equal((expected, expected), (held, flows));
            }

            foreach (var player in players)
            {
                Assert.Equal([$"{stream.Gems(player)}|{stream.Dust(player)}"], await Rows(factory,
                    "SELECT concat_ws('|', gems, coalesce(dust, 0)) FROM wallet_balances WHERE player_id = $1", player));
            }
        }
    }
}

internal static class ShuffleExtensions
{
    public static List<T> ShuffledBy<T>(this IEnumerable<T> items, Random random)
    {
        var list = items.ToList();
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }

        return list;
    }
}
