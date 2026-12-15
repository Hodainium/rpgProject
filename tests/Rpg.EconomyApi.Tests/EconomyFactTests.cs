using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Rpg.Client;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Economy;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.EconomyApi.Tests.Infrastructure.EconomyFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-split E15, 3.4, 6 (PR 5): every economy fact is written to <c>economy_outbox</c> in the transaction of its change,
/// with an id stable under retry (a replayed request or a redelivered payout writes nothing new), and nothing for a refused change;
/// F27: while the relay is down the facts wait and the balances are already right, and once it runs they reach <c>economy.facts</c>.
/// </summary>
[Collection(StackCollection.Name)]
public class EconomyFactTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    /// <summary>The relay off: the rows stay as written (the drain has its own test).</summary>
    private static readonly Dictionary<string, string?> RelayOff = new() { ["Outbox:Enabled"] = "false" };

    private sealed record StoredFact(Guid Id, string Type, string Key, string Topic, JsonElement Envelope)
    {
        public JsonElement Payload => Envelope.GetProperty("payload");
    }

    private static async Task<List<StoredFact>> FactsAsync(EconomyFactory factory, Guid player)
    {
        var facts = new List<StoredFact>();
        await using var command = factory.Data.CreateCommand(
            "SELECT id, type, key, topic, payload::text FROM economy_outbox WHERE key = $1 ORDER BY seq");
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = player.ToString("D") });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            facts.Add(new StoredFact(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                JsonDocument.Parse(reader.GetString(4)).RootElement.Clone()));
        }

        return facts;
    }

    private static async Task<EconomyFactory> SeededAsync(StackFixture stack, IReadOnlyDictionary<string, string?>? settings = null,
        string? database = null)
    {
        var factory = await EconomyFactory.CreateAsync(stack, settings ?? RelayOff, database);
        await SeedAsync(factory);
        return factory;
    }

    /// <summary>
    /// Session, buy (and its replay), craft, dust and open: one fact each, on economy.facts, keyed by the account, named by the
    /// request's key, its envelope v1 with no run, and its balances the ones the response gave.
    /// </summary>
    [Fact]
    public async Task EveryAccountAction_WritesItsFact_Once()
    {
        await using var factory = await SeededAsync(stack);
        var name = Name();
        var (client, player) = factory.Player(name);
        await GrantAsync(factory, player, gems: 1000, dust: 5000);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;

        var buyKey = Guid.NewGuid();
        var version = (await client.GetCollectionAsync(Ct)).AccountVersion;
        var bought = await client.BuyPackAsync(StarterPack, new PackBuyRequest(buyKey, 2, session, version), Ct);
        await client.BuyPackAsync(StarterPack, new PackBuyRequest(buyKey, 2, session, version), Ct);   // a replay: no second fact
        var craftKey = Guid.NewGuid();
        var crafted = await client.CraftCardAsync("item.l1",
            new AccountActionRequest(craftKey, session, (await client.GetCollectionAsync(Ct)).AccountVersion), Ct);
        var dustKey = Guid.NewGuid();
        var dusted = await client.DustCardAsync("item.l1",
            new AccountActionRequest(dustKey, session, (await client.GetCollectionAsync(Ct)).AccountVersion), Ct);
        var openKey = Guid.NewGuid();
        var opened = await client.OpenPackAsync(StarterPack,
            new AccountActionRequest(openKey, session, (await client.GetCollectionAsync(Ct)).AccountVersion), Ct);

        var facts = await FactsAsync(factory, player);
        Assert.Equal([EconomyFactTypes.PlayerSessionStarted, EconomyFactTypes.PackBought, EconomyFactTypes.CardCrafted,
            EconomyFactTypes.CardDusted, EconomyFactTypes.PackOpened], facts.Select(f => f.Type));
        Assert.Equal([EconomyFactIds.PlayerSessionStarted(player, session), EconomyFactIds.PackBought(player, buyKey),
            EconomyFactIds.CardCrafted(player, craftKey), EconomyFactIds.CardDusted(player, dustKey),
            EconomyFactIds.PackOpened(player, openKey)], facts.Select(f => f.Id));
        Assert.All(facts, f =>
        {
            Assert.Equal((EconomyFactTopics.EconomyFacts, player.ToString("D")), (f.Topic, f.Key));
            Assert.Equal(f.Id, f.Envelope.GetProperty("eventId").GetGuid());
            Assert.Equal(f.Type, f.Envelope.GetProperty("type").GetString());
            Assert.Equal(1, f.Envelope.GetProperty("schemaVersion").GetInt32());
            Assert.Equal((player, Guid.Empty), (f.Envelope.GetProperty("playerId").GetGuid(), f.Envelope.GetProperty("runId").GetGuid()));
        });

        var payloads = facts.ToDictionary(f => f.Type, f => f.Payload);
        Assert.Equal(new PlayerSessionStarted(session, name.ToLowerInvariant()),   // the token's name
            Read<PlayerSessionStarted>(payloads[EconomyFactTypes.PlayerSessionStarted]));
        Assert.Equal(new PackBought(StarterPack, bought.PackVersion, 2, 100, bought.Gems, bought.AccountVersion),
            Read<PackBought>(payloads[EconomyFactTypes.PackBought]));
        Assert.Equal(new CardCrafted("item.l1", CardRarities.Legendary, crafted.DustSpent, crafted.Dust, crafted.AccountVersion),
            Read<CardCrafted>(payloads[EconomyFactTypes.CardCrafted]));
        Assert.Equal(new CardDusted("item.l1", CardRarities.Legendary, dusted.DustGained, dusted.Dust, dusted.AccountVersion),
            Read<CardDusted>(payloads[EconomyFactTypes.CardDusted]));
        var open = Read<PackOpened>(payloads[EconomyFactTypes.PackOpened]);
        Assert.Equal((Guid.Parse(opened.OpeningId), StarterPack, opened.PackVersion, opened.Dust, opened.AccountVersion),
            (open.OpeningId, open.PackId, open.PackVersion, open.DustAfter, open.AccountVersion));
        Assert.Equal(opened.Cards.Select(c => new PackCardFact(c.CardId, c.Rarity, c.Duplicate, c.DustGained, c.Pity)), open.Cards);
        // PR 5 (review): the account version orders a player's facts, whatever order they reach a consumer in.
        Assert.Equal([bought.AccountVersion, crafted.AccountVersion, dusted.AccountVersion, opened.AccountVersion],
            new long[] { bought.AccountVersion, crafted.AccountVersion, dusted.AccountVersion, opened.AccountVersion }.Distinct().Order());
    }

    /// <summary>
    /// Spec live-dashboard L17, 6.3: the session fact carries the name the account row holds (from the token's preferred_username
    /// when the session makes the row); for a row whose name is empty (made by a fact consumer before any run start) or stored,
    /// the fact carries the token's name and the row is left as it was (an admin's rename reaches Analytics with the next
    /// session; default names for nameless rows are slice 7a).
    /// </summary>
    [Fact]
    public async Task Session_fact_carries_display_name()
    {
        await using var factory = await SeededAsync(stack);
        var name = Name();
        var (client, player) = factory.Player(name);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        var fact = (await FactsAsync(factory, player)).Single(f => f.Type == EconomyFactTypes.PlayerSessionStarted);
        Assert.Equal(new PlayerSessionStarted(session, name.ToLowerInvariant()), Read<PlayerSessionStarted>(fact.Payload));

        var otherName = Name();
        var (nameless, other) = factory.Player(otherName);
        await factory.ExecuteAsync("INSERT INTO accounts (player_id, display_name) VALUES ($1, '')", other);
        var otherSession = (await nameless.StartAccountSessionAsync(Ct)).Session;
        var filled = (await FactsAsync(factory, other)).Single(f => f.Type == EconomyFactTypes.PlayerSessionStarted);
        Assert.Equal(new PlayerSessionStarted(otherSession, otherName.ToLowerInvariant()), Read<PlayerSessionStarted>(filled.Payload));
        Assert.Equal("", await factory.ScalarAsync<string>("SELECT display_name FROM accounts WHERE player_id = $1", other));

        var renamedName = Name();
        var (renamed, kept) = factory.Player(renamedName);
        await factory.ExecuteAsync("INSERT INTO accounts (player_id, display_name) VALUES ($1, 'stored')", kept);
        var keptSession = (await renamed.StartAccountSessionAsync(Ct)).Session;
        var stored = (await FactsAsync(factory, kept)).Single(f => f.Type == EconomyFactTypes.PlayerSessionStarted);
        Assert.Equal(new PlayerSessionStarted(keptSession, renamedName.ToLowerInvariant()), Read<PlayerSessionStarted>(stored.Payload));
        Assert.Equal("stored", await factory.ScalarAsync<string>("SELECT display_name FROM accounts WHERE player_id = $1", kept));
    }

    /// <summary>A refused change commits nothing, its fact included: too few gems, a card not owned.</summary>
    [Fact]
    public async Task ARefusedAction_WritesNoFact()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await GrantAsync(factory, player, gems: 50);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        var version = (await client.GetCollectionAsync(Ct)).AccountVersion;

        await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 1, session, version), Ct));
        await Assert.ThrowsAsync<GameServerApiException>(() =>
            client.DustCardAsync("item.r1", new AccountActionRequest(Guid.NewGuid(), session, version), Ct));

        Assert.Equal([EconomyFactTypes.PlayerSessionStarted], (await FactsAsync(factory, player)).Select(f => f.Type));
    }

    /// <summary>Spec pack-shop 2.5: a refund's packs and its gems (reason refund) are two facts of one change, written once.</summary>
    [Fact]
    public async Task ARefund_WritesPackRefunded_AndGemsCredited_Once()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var (admin, _) = factory.Player(Name(), PlayerAuth.EconomyAdminRole);
        await GrantAsync(factory, player, gems: 300);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        var version = (await client.GetCollectionAsync(Ct)).AccountVersion;
        await client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 2, session, version), Ct);
        await admin.PutPackTypeAsync(EconomySeed().Packs.Single() with { Retired = true, RefundUnopened = true }, Ct);

        await client.RefundPacksAsync(new PackRefundsRequest(session), Ct);
        await client.RefundPacksAsync(new PackRefundsRequest(session), Ct);   // nothing due: no fact

        var facts = (await FactsAsync(factory, player)).Where(f => f.Type is EconomyFactTypes.PackRefunded or EconomyFactTypes.GemsCredited)
            .ToList();
        Assert.Equal([EconomyFactTypes.PackRefunded, EconomyFactTypes.GemsCredited], facts.Select(f => f.Type));
        var refunded = Read<PackRefunded>(facts[0].Payload);
        Assert.Equal((StarterPack, 2, 200), (refunded.PackId, refunded.Count, refunded.Gems));
        Assert.Equal(new GemsCredited(200, 300, GemsCreditedReasons.Refund, null, null, null, null, null,
            (await client.GetCollectionAsync(Ct)).AccountVersion), Read<GemsCredited>(facts[1].Payload));
        Assert.Equal(EconomyFactIds.GemsCredited($"pack_refund:{player:D}:{StarterPack}:{refunded.PackVersion}:0"), facts[1].Id);
    }

    /// <summary>
    /// A verified boss win pays each party character (two grants): one GemsCredited each, about the battle's run, named by its ledger
    /// key. Redelivered (its processed event gone), the marks hold and no fact is added.
    /// </summary>
    [Fact]
    public async Task APayout_WritesGemsCredited_PerGrant_Once()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack, RelayOff);
        await BossRulesAsync(factory, gems: 10);
        var player = Guid.NewGuid();
        var run = RunIds.Next();
        var fact = KafkaFacts.Verified(player, run, 2, new BattleFacts("enc.boss", ["boss.lich"], ["warrior", "cleric"]));

        await factory.Handler.HandleBatchAsync([fact], Ct);
        await factory.ExecuteAsync("DELETE FROM economy_processed_events");
        await factory.Handler.HandleBatchAsync([fact], Ct);

        var facts = await FactsAsync(factory, player);
        Assert.Equal(2, facts.Count);
        Assert.All(facts, f => Assert.Equal((EconomyFactTypes.GemsCredited, run), (f.Type, f.Envelope.GetProperty("runId").GetGuid())));
        var credits = facts.Select(f => Read<GemsCredited>(f.Payload)).OrderBy(c => c.CharacterId, StringComparer.Ordinal).ToList();
        var battle = $"{run:D}/f1/c2";
        Assert.Equal(["cleric", "warrior"], credits.Select(c => c.CharacterId));
        Assert.All(credits, c => Assert.Equal((10, GemsCreditedReasons.CompletionMark, "boss/boss.lich", battle, 1),
            (c.Amount, c.Reason, c.ChallengeId, c.BattleId, c.RuleVersion)));
        Assert.All(credits, c => Assert.False(string.IsNullOrEmpty(c.CycleKey)));
        Assert.Equal([10L, 20L], credits.Select(c => c.BalanceAfter).Order());
        var byBalance = credits.OrderBy(c => c.BalanceAfter).ToList();   // one wallet change each: the version follows the balance
        Assert.Equal(byBalance[0].AccountVersion + 1, byBalance[1].AccountVersion);
        Assert.Equal(facts.Select(f => f.Id).Order(),
            new[] { "warrior", "cleric" }.Select(c => EconomyFactIds.GemsCredited($"mark:{battle}:{c}:boss/boss.lich")).Order());
    }

    /// <summary>The fact belongs to the payout's transaction: rolled back, neither the money nor the fact exists.</summary>
    [Fact]
    public async Task APayoutRolledBack_LeavesNoFact()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack, RelayOff);
        await BossRulesAsync(factory, gems: 10);
        var player = Guid.NewGuid();
        var run = RunIds.Next();
        var message = KafkaFacts.Verified(player, run, 2, new BattleFacts("enc.boss", ["boss.lich"], ["warrior"]));
        var verified = JsonSerializer.Deserialize<FactEnvelope<ActionVerified>>(message.Value, RpgJson.Options)!.Payload;

        await using (var connection = await factory.Data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            var paid = await factory.Handler.PayBattleAsync(connection, transaction, message.EventId, player, run, $"{run:D}/f1/c2",
                verified, null, Ct);
            Assert.Equal("granted", paid.Payout);
            Assert.Equal(1L, await CountAsync(connection, transaction, player));   // written, inside
            await transaction.RollbackAsync(Ct);
        }

        Assert.Empty(await FactsAsync(factory, player));
        Assert.Equal(0L, await factory.ScalarAsync<long>("SELECT count(*) FROM wallet_ledger"));
    }

    /// <summary>The Development-only grant credits gems too (reason admin_grant), once per request key.</summary>
    [Fact]
    public async Task TheAdminGrant_WritesGemsCredited_Once()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack, RelayOff);
        await using var host = factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        var admin = new GameServerClient(host.CreateClient(), TestTokens.Issue(Name(), [PlayerAuth.EconomyAdminRole]).AccessToken);
        var key = Guid.NewGuid();

        var granted = await admin.GrantGemsAsync(new AdminGemGrantRequest(key, 300), Ct);
        await admin.GrantGemsAsync(new AdminGemGrantRequest(key, 300), Ct);

        var fact = Assert.Single(await FactsAsync(factory, granted.PlayerId));
        Assert.Equal(EconomyFactIds.GemsCredited($"admin-grant:{key:D}"), fact.Id);
        Assert.Equal(new GemsCredited(300, 300, GemsCreditedReasons.AdminGrant, null, null, null, null, null, 1),
            Read<GemsCredited>(fact.Payload));   // the account's first wallet change
    }

    /// <summary>
    /// PR 5 (review): a dead-lettered economy fact goes out again through ops-admin's redrive (a player is refused 403); a published
    /// one is never touched.
    /// </summary>
    [Fact]
    public async Task TheOutboxRedrive_PutsDeadLetteredFactsBack()
    {
        await using var factory = await SeededAsync(stack, RelayOff);
        var (client, player) = factory.Player(Name());
        await client.StartAccountSessionAsync(Ct);
        await GrantAsync(factory, player, gems: 300);
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        await factory.ExecuteAsync(
            """
            UPDATE economy_outbox SET dead_lettered_at = now(), dead_letter_reason = 'topic missing', attempts = 3
            WHERE key = $1 AND payload->'payload'->>'session' = $2::text
            """, player.ToString("D"), session.ToString());
        await factory.ExecuteAsync("DELETE FROM economy_outbox WHERE key = $1 AND dead_lettered_at IS NULL",   // published (DR4)
            player.ToString("D"));

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue(Name(), []).AccessToken);
        using var refused = await http.PostAsync("/api/v1/admin/economy-outbox/redrive", null, Ct);
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue(Name(), [PlayerAuth.OpsAdminRole]).AccessToken);
        using var done = await http.PostAsync("/api/v1/admin/economy-outbox/redrive", null, Ct);

        Assert.Equal((System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.OK), (refused.StatusCode, done.StatusCode));
        Assert.Equal(1, (await done.Content.ReadFromJsonAsync<EconomyOutboxRedriveResponse>(RpgJson.Options, Ct))!.Rows);
        Assert.Equal((0L, 1L, 1L), (   // the redriven row waits again; the rest was published and deleted
            await factory.ScalarAsync<long>("SELECT count(*) FROM economy_outbox WHERE key = $1 AND dead_lettered_at IS NOT NULL", player.ToString("D")),
            await factory.ScalarAsync<long>(
                "SELECT count(*) FROM economy_outbox WHERE key = $1 AND published_at IS NULL AND attempts = 0 AND dead_letter_reason IS NULL",
                player.ToString("D")),
            await factory.ScalarAsync<long>("SELECT count(*) FROM economy_outbox WHERE key = $1", player.ToString("D"))));
    }

    /// <summary>Expected values from Python's <c>uuid.uuid5</c> in the system's namespace (an implementation independent of ours).</summary>
    [Fact]
    public void TheFactIds_MatchUuid5Vectors()
    {
        var player = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01");
        var key = Guid.Parse("019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a55");
        Assert.Equal(Guid.Parse("0b836c27-97db-5695-b27d-b2418b9c8e39"), EconomyFactIds.GemsCredited("mark:r/f1/c2:warrior:boss/boss.lich"));
        Assert.Equal(Guid.Parse("fb46b75d-804d-5842-bf09-08f90e330fa7"), EconomyFactIds.PackBought(player, key));
        Assert.Equal(Guid.Parse("9b887f95-b09a-5457-bdc7-23b33332ef08"), EconomyFactIds.PackOpened(player, key));
        Assert.Equal(Guid.Parse("73c88f75-4f97-5756-8d84-d62d0400ac05"), EconomyFactIds.CardDusted(player, key));
        Assert.Equal(Guid.Parse("cdb9534d-ea70-5839-9a07-178fa4d6e9d6"), EconomyFactIds.CardCrafted(player, key));
        Assert.Equal(Guid.Parse("cc168972-fd1f-5006-b86d-83561dec7ced"), EconomyFactIds.PackRefunded(player, key));
        Assert.Equal(Guid.Parse("ec42ef39-d306-55f4-8716-cec7841902a0"), EconomyFactIds.PlayerSessionStarted(player, 7));
    }

    /// <summary>
    /// F27: Economy's relay down (off): the actions commit and their balances are right, the facts wait in economy_outbox and the
    /// gauges show them. Economy back with its relay: Economy creates economy.facts and every waiting fact reaches it once, keyed by
    /// the account, its headers the envelope's (message-id, fact-type, schema-version).
    /// </summary>
    [Fact]
    public async Task EconomyOutbox_Drains()
    {
        var database = await stack.NewDatabaseAsync();
        var (name, player) = (Name(), Guid.Empty);
        List<Guid> ids;
        await using (var down = await SeededAsync(stack, RelayOff, database))
        {
            GameServerClient client;
            (client, player) = down.Player(name);
            await GrantAsync(down, player, gems: 300);
            var session = (await client.StartAccountSessionAsync(Ct)).Session;
            var version = (await client.GetCollectionAsync(Ct)).AccountVersion;
            await client.BuyPackAsync(StarterPack, new PackBuyRequest(Guid.NewGuid(), 2, session, version), Ct);

            Assert.Equal(100, (await client.GetWalletAsync(Ct)).Gems);   // balances are already right
            Assert.Equal(2L, await down.ScalarAsync<long>("SELECT count(*) FROM economy_outbox WHERE published_at IS NULL"));
            ids = (await FactsAsync(down, player)).Select(f => f.Id).ToList();   // read now: published rows are deleted (DR4)
            using var scrape = down.CreateClient();
            await Eventually.TrueAsync(async () => System.Text.RegularExpressions.Regex.IsMatch(await scrape.GetStringAsync("/metrics", Ct),
                """^rpg_outbox_pending\{[^}]*destination="kafka"[^}]*\} 2( |\r?$)""", System.Text.RegularExpressions.RegexOptions.Multiline),
                "the gauge shows the waiting facts");
        }

        await using var up = await EconomyFactory.CreateAsync(stack, new Dictionary<string, string?> { ["Kafka:FactPartitions"] = "2" },
            database);
        await up.MigrateAsync();
        _ = up.Services;   // starts the host: the relay and the topic owner
        await Eventually.TrueAsync(async () => await up.ScalarAsync<long>("SELECT count(*) FROM economy_outbox") == 0,
            "the waiting facts are published (and deleted, spec data-retention F7)");

        var received = await ConsumeAsync(up.KafkaBootstrap, up.Prefix + EconomyFactTopics.EconomyFacts, ids.Count);
        Assert.Equal(ids, received.Select(m => Guid.Parse(Header(m, FactTopics.MessageIdHeader))));
        Assert.Equal([EconomyFactTypes.PlayerSessionStarted, EconomyFactTypes.PackBought], received.Select(m => Header(m, FactTopics.TypeHeader)));
        Assert.All(received, m =>
        {
            Assert.Equal(player.ToString("D"), m.Key);
            Assert.Equal("1", Header(m, FactTopics.SchemaVersionHeader));
            using var envelope = JsonDocument.Parse(m.Value);
            Assert.Equal(Guid.Parse(Header(m, FactTopics.MessageIdHeader)), envelope.RootElement.GetProperty("eventId").GetGuid());
        });
    }

    private static T Read<T>(JsonElement payload) => payload.Deserialize<T>(RpgJson.Options)!;

    private static async Task<long> CountAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction, Guid player)
    {
        await using var command = new Npgsql.NpgsqlCommand("SELECT count(*) FROM economy_outbox WHERE key = $1", connection, transaction);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = player.ToString("D") });
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static string Header(Message<string, byte[]> message, string name) =>
        Encoding.UTF8.GetString(message.Headers.GetLastBytes(name));

    /// <summary>Reads <paramref name="count"/> messages of <paramref name="topic"/> from the start (its own throwaway group).</summary>
    private static async Task<List<Message<string, byte[]>>> ConsumeAsync(string bootstrap, string topic, int count)
    {
        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = bootstrap, GroupId = "test-" + Guid.NewGuid().ToString("N"), AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).SetLogHandler((_, _) => { }).Build();
        consumer.Subscribe(topic);
        var messages = new List<Message<string, byte[]>>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (messages.Count < count && DateTime.UtcNow < deadline)
        {
            var result = await Task.Run(() => consumer.Consume(TimeSpan.FromMilliseconds(500)), Ct);
            if (result?.Message is { } message)
            {
                messages.Add(message);
            }
        }

        consumer.Close();
        Assert.Equal(count, messages.Count);
        return messages;
    }
}
