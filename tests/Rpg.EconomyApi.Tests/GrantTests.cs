using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Rpg.Contracts.Facts;
using Rpg.Contracts.Serialization;
using Rpg.Economy;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec challenges 2.3, J12 (slice 4j): Economy's grant consumer (rpg-economy-grants on challenge.facts). One payment per
/// ChallengeCompleted (F3, F4), its GemsCredited and the wallet cache, the cap (F12), poison and its own redrive (F11, F26), the money
/// switch (F25), and a topic created after Economy started (F28).
/// </summary>
[Collection(StackCollection.Name)]
public class GrantTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> GrantsOn = new() { ["EconomyGrants:Enabled"] = "true" };

    private static Task<long> WalletAsync(EconomyFactory factory, Guid player) =>
        factory.ScalarAsync<long>("SELECT COALESCE((SELECT gems FROM wallets WHERE player_id = $1), 0)", player);

    private static Task<long> CountAsync(EconomyFactory factory, string sql, params object[] values) => factory.ScalarAsync<long>(sql, values);

    /// <summary>A ChallengeCompleted as Challenges' relay publishes it (event id = the completion's id), on challenge.facts.</summary>
    private static FactMessage Completed(Guid player, int amount = 100, string currency = "gems", string challenge = "slime_slayer", int tier = 1,
        string cycle = "once", Guid? eventId = null, Guid? runId = null)
    {
        var id = eventId ?? Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        var value = JsonSerializer.SerializeToUtf8Bytes(new FactEnvelope<ChallengeCompleted>(id, ChallengeFactTypes.ChallengeCompleted, 1, at,
            player, runId ?? Guid.NewGuid(), new ChallengeCompleted(challenge, tier, 3, cycle, currency, amount, "standard", 2, at)), RpgJson.Options);
        return new FactMessage("t." + ChallengeFactTopics.ChallengeFacts, ChallengeFactTopics.ChallengeFacts, 0, 0,
            Encoding.UTF8.GetBytes(player.ToString("D")), value,
            [
                new(FactTopics.MessageIdHeader, Encoding.UTF8.GetBytes(id.ToString("D"))),
                new(FactTopics.TypeHeader, Encoding.UTF8.GetBytes(ChallengeFactTypes.ChallengeCompleted)),
                new(FactTopics.SchemaVersionHeader, "1"u8.ToArray()),
                new(FactTopics.OccurredAtHeader, Encoding.UTF8.GetBytes(at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))),
            ]);
    }

    private static async Task CreateTopicAsync(string bootstrap, string prefix)
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build();
        try
        {
            await admin.CreateTopicsAsync([new TopicSpecification { Name = prefix + ChallengeFactTopics.ChallengeFacts, NumPartitions = 2, ReplicationFactor = 1 }]);
        }
        catch (CreateTopicsException ex) when (ex.Results.All(r => r.Error.Code is ErrorCode.TopicAlreadyExists or ErrorCode.NoError))
        {
            // Already there.
        }
    }

    private static Task ProduceAsync(EconomyFactory factory, params FactMessage[] messages) =>
        KafkaFacts.ProduceAsync(factory.KafkaBootstrap, factory.Prefix, messages);

    private static HttpClient Ops(EconomyFactory factory)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("ops-" + Guid.NewGuid(), [PlayerAuth.OpsAdminRole]).AccessToken);
        return http;
    }

    /// <summary>
    /// 2.3: a grant is one ledger row (reason challenge_grant, its rule reference, its key), the wallet and its account version, and
    /// one GemsCredited named by the ledger key; the player's cached wallet is dropped.
    /// </summary>
    [Fact]
    public async Task AGrant_PaysTheLedgerTheWalletAndItsFact()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var (client, player) = factory.Player("grant-" + Guid.NewGuid());
        Assert.Equal(0, (await client.GetWalletAsync(Ct)).Gems);   // cached now
        var eventId = Guid.NewGuid();

        var handler = factory.Services.GetRequiredService<ChallengeGrantsHandler>();
        Assert.Equal([FactResults.Processed], await handler.HandleBatchAsync([Completed(player, 150, tier: 2, cycle: "2026-W50", eventId: eventId)], Ct));

        Assert.Equal(150, (await client.GetWalletAsync(Ct)).Gems);
        await using var row = factory.Data.CreateCommand(
            "SELECT reason, delta, challenge_id, cycle_key, rule_ref, rule_version IS NULL, status, idempotency_key FROM wallet_ledger WHERE player_id = $1");
        row.Parameters.Add(new Npgsql.NpgsqlParameter { Value = player });
        await using (var reader = await row.ExecuteReaderAsync(Ct))
        {
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal(("challenge_grant", 150, "slime_slayer/t2", "2026-W50", "standard@v2", true, "released", $"challenge:{eventId:D}"),
                (reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetBoolean(5),
                 reader.GetString(6), reader.GetString(7)));
        }

        Assert.Equal(1, await CountAsync(factory, "SELECT count(*) FROM economy_outbox WHERE id = $1",
            EconomyFactIds.GemsCredited(ChallengeGrantsHandler.LedgerKey(eventId))));
        var credited = await factory.ScalarAsync<string>("SELECT payload::text FROM economy_outbox WHERE type = $1", EconomyFactTypes.GemsCredited);
        var fact = JsonSerializer.Deserialize<FactEnvelope<GemsCredited>>(credited, RpgJson.Options)!.Payload;
        Assert.Equal((150, 150L, GemsCreditedReasons.ChallengeGrant, "slime_slayer", 2, "2026-W50"),
            (fact.Amount, fact.BalanceAfter, fact.Reason, fact.ChallengeId, fact.Tier, fact.CycleKey));
    }

    /// <summary>
    /// Spec analytics-economy AE12, 6.1a: the grant's GemsCredited carries the plain challenge id and the tier as two fields, while
    /// Economy's own ledger keeps its combined key.
    /// </summary>
    [Fact]
    public async Task Grant_FactCarriesChallengeAndTierApart()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var player = Guid.NewGuid();
        var handler = factory.Services.GetRequiredService<ChallengeGrantsHandler>();
        Assert.Equal([FactResults.Processed], await handler.HandleBatchAsync([Completed(player, 90, tier: 3, cycle: "once")], Ct));

        Assert.Equal("slime_slayer/t3", await factory.ScalarAsync<string>(
            "SELECT challenge_id FROM wallet_ledger WHERE player_id = $1", player));
        var json = await factory.ScalarAsync<string>("SELECT payload::text FROM economy_outbox WHERE type = $1", EconomyFactTypes.GemsCredited);
        var payload = JsonDocument.Parse(json).RootElement.GetProperty("payload");
        Assert.Equal(("slime_slayer", 3), (payload.GetProperty("challengeId").GetString(), payload.GetProperty("tier").GetInt32()));
    }

    /// <summary>F3 (acceptance 1): a ChallengeCompleted delivered twice pays once; without its processed row, the ledger key still holds.</summary>
    [Fact]
    public async Task DuplicateGrant_PaysOnce()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var handler = factory.Services.GetRequiredService<ChallengeGrantsHandler>();
        var player = Guid.NewGuid();
        var grant = Completed(player);

        Assert.Equal([FactResults.Processed, FactResults.Duplicate], await handler.HandleBatchAsync([grant, grant], Ct));
        await factory.ExecuteAsync("DELETE FROM economy_processed_events");
        Assert.Equal([FactResults.Duplicate], await handler.HandleBatchAsync([grant], Ct));

        Assert.Equal(100, await WalletAsync(factory, player));
        Assert.Equal(1, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(1, await CountAsync(factory, "SELECT count(*) FROM economy_outbox WHERE type = $1", EconomyFactTypes.GemsCredited));
    }

    /// <summary>F4 (acceptance 2): Economy dies after its commit, before its offset commit: the grant comes again and is not paid twice.</summary>
    [Fact]
    public async Task GrantKilledAfterCommit_PaysOnce()
    {
        var prefix = $"e{Guid.NewGuid():N}.";
        await CreateTopicAsync(stack.KafkaBootstrap, prefix);
        await using var factory = new EconomyFactory(await stack.NewDatabaseAsync(), stack.RedisConnectionString, stack.KafkaBootstrap, prefix, GrantsOn);
        var handler = factory.Services.GetRequiredService<ChallengeGrantsHandler>();
        var kills = 0;
        handler.AfterCommitHook = () => Interlocked.Increment(ref kills) == 1
            ? throw new InvalidOperationException("killed after the commit")
            : Task.CompletedTask;
        var player = Guid.NewGuid();

        await ProduceAsync(factory, Completed(player, 40), Completed(player, 60, tier: 2));

        await Eventually.TrueAsync(async () => Volatile.Read(ref kills) >= 2 && await WalletAsync(factory, player) == 100, "the batch read again");
        Assert.Equal(2, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger"));
        Assert.Equal(0, await CountAsync(factory, "SELECT count(*) FROM economy_grant_parked_events"));
    }

    /// <summary>
    /// F12: a grant above EconomyGrants:MaxAmount, or in a currency that is not gems, is parked in the grants' own table and never
    /// paid: no ledger row, no wallet, no GemsCredited, never in the payouts' table. The partition moves on.
    /// </summary>
    [Fact]
    public async Task GrantOverCap_IsParked_NeverPaid()
    {
        var prefix = $"e{Guid.NewGuid():N}.";
        await CreateTopicAsync(stack.KafkaBootstrap, prefix);
        await using var factory = new EconomyFactory(await stack.NewDatabaseAsync(), stack.RedisConnectionString, stack.KafkaBootstrap, prefix,
            new Dictionary<string, string?>(GrantsOn) { ["EconomyGrants:MaxAmount"] = "500" });
        _ = factory.Services;
        var (player, other) = (Guid.NewGuid(), Guid.NewGuid());

        await ProduceAsync(factory, Completed(player, 501), Completed(player, 10, currency: "dust"), Completed(other, 500));

        await Eventually.TrueAsync(async () => await CountAsync(factory, "SELECT count(*) FROM economy_grant_parked_events") == 2
                                               && await WalletAsync(factory, other) == 500, "both parked and the grant after them paid");
        Assert.Equal(0, await WalletAsync(factory, player));
        Assert.Equal(0, await CountAsync(factory, "SELECT count(*) FROM wallet_ledger WHERE player_id = $1", player));
        Assert.Equal(1, await CountAsync(factory, "SELECT count(*) FROM economy_outbox WHERE type = $1", EconomyFactTypes.GemsCredited));
        Assert.Equal(0, await CountAsync(factory, "SELECT count(*) FROM economy_parked_events"));
    }

    /// <summary>
    /// F11, F26: poison is parked in the grants' table; the grants' redrive (ops-admin, 202) handles only that table and pays a grant
    /// once its cause is gone; the payouts' redrive never reads it, and the grants' never reads the payouts'.
    /// </summary>
    [Fact]
    public async Task GrantsAndPayouts_ParkAndRedriveApart()
    {
        var prefix = $"e{Guid.NewGuid():N}.";
        await CreateTopicAsync(stack.KafkaBootstrap, prefix);
        await using var factory = new EconomyFactory(await stack.NewDatabaseAsync(), stack.RedisConnectionString, stack.KafkaBootstrap, prefix,
            new Dictionary<string, string?>(GrantsOn) { ["EconomyRuns:Enabled"] = "true" });
        await factory.MigrateAsync();
        var player = Guid.NewGuid();
        // A grant the ledger cannot take yet: a server-side failure, parked after the attempts. And an unreadable one.
        await factory.ExecuteAsync("ALTER TABLE wallet_ledger ADD CONSTRAINT test_blocked CHECK (cycle_key IS DISTINCT FROM 'blocked')");
        var blocked = Completed(player, 70, cycle: "blocked");
        var unreadable = Completed(player) with { Value = "{not json"u8.ToArray() };
        // A payout parked by the payout group (an unreadable run fact).
        var payout = Guid.NewGuid();
        await factory.ExecuteAsync("""
            INSERT INTO economy_parked_events (event_id, topic, partition, "offset", type, key, value, headers, reason, attempts)
            VALUES ($1, 'run.verified', 0, 0, 'ActionVerified', 'k', '\x7b6e6f74'::bytea, '[]'::jsonb, 'test', 3)
            """, payout);

        await ProduceAsync(factory, blocked, unreadable);
        await Eventually.TrueAsync(async () => await CountAsync(factory, "SELECT count(*) FROM economy_grant_parked_events") == 2, "both parked");

        using var http = Ops(factory);
        using (var payouts = await http.PostAsJsonAsync("/api/v1/admin/economy-runs/redrive", new EconomyRedriveRequest(), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, payouts.StatusCode);   // 4h's payouts redrive answers 200
            var result = (await payouts.Content.ReadFromJsonAsync<EconomyRedriveResponse>(Ct))!;
            Assert.Equal((0, 1), (result.Rows, result.StillParked));   // its own row only, still unreadable
        }

        Assert.Equal(2, await CountAsync(factory, "SELECT count(*) FROM economy_grant_parked_events"));
        await factory.ExecuteAsync("ALTER TABLE wallet_ledger DROP CONSTRAINT test_blocked");
        using (var player403 = factory.CreateClient())
        {
            player403.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.Issue("not-ops-" + Guid.NewGuid()).AccessToken);
            using var refused = await player403.PostAsJsonAsync("/api/v1/admin/economy-grants/redrive", new EconomyRedriveRequest(), Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        using var grants = await http.PostAsJsonAsync("/api/v1/admin/economy-grants/redrive", new EconomyRedriveRequest(), Ct);
        Assert.Equal(HttpStatusCode.Accepted, grants.StatusCode);
        var redriven = (await grants.Content.ReadFromJsonAsync<EconomyRedriveResponse>(Ct))!;
        Assert.Equal((1, 1), (redriven.Rows, redriven.StillParked));   // the blocked grant paid; the unreadable one stays
        Assert.Equal(70, await WalletAsync(factory, player));
        Assert.Equal(1, await CountAsync(factory, "SELECT count(*) FROM economy_parked_events"));
    }

    /// <summary>
    /// F25: Settlement:Enabled false pauses the grants (the one money switch): the facts wait on challenge.facts and the grants'
    /// redrive answers 409; once it is back on, each is paid once.
    /// </summary>
    [Fact]
    public async Task SettlementSwitchedOff_PausesTheGrants_PaidOnceBackOn()
    {
        var prefix = $"e{Guid.NewGuid():N}.";
        await CreateTopicAsync(stack.KafkaBootstrap, prefix);
        var database = await stack.NewDatabaseAsync();
        await using var off = new EconomyFactory(database, stack.RedisConnectionString, stack.KafkaBootstrap, prefix,
            new Dictionary<string, string?>(GrantsOn) { ["Settlement:Enabled"] = "false" });
        await off.MigrateAsync();
        var player = Guid.NewGuid();
        await ProduceAsync(off, Completed(player, 30), Completed(player, 20, tier: 2));

        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(0, await WalletAsync(off, player));
        using (var http = Ops(off))
        using (var redrive = await http.PostAsJsonAsync("/api/v1/admin/economy-grants/redrive", new EconomyRedriveRequest(), Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, redrive.StatusCode);
        }

        // Back on: a host with settlement on (the same database and topics) reads the waiting facts.
        await using var on = new EconomyFactory(database, stack.RedisConnectionString, stack.KafkaBootstrap, prefix, GrantsOn);
        _ = on.Services;
        await Eventually.TrueAsync(async () => await WalletAsync(on, player) == 50, "paid once back on");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(50, await WalletAsync(on, player));
        Assert.Equal(2, await CountAsync(on, "SELECT count(*) FROM wallet_ledger"));
    }

    /// <summary>F28, 3.6: Economy started before Challenges created challenge.facts: the grant consumer reads the topic once it exists.</summary>
    [Fact]
    public async Task GrantConsumer_TopicCreatedLater_Reads()
    {
        var prefix = $"e{Guid.NewGuid():N}.";
        await using var factory = new EconomyFactory(await stack.NewDatabaseAsync(), stack.RedisConnectionString, stack.KafkaBootstrap, prefix, GrantsOn);
        await factory.MigrateAsync();
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);   // the consumer subscribed to a topic that does not exist yet
        var player = Guid.NewGuid();

        await CreateTopicAsync(stack.KafkaBootstrap, prefix);
        await ProduceAsync(factory, Completed(player, 25));

        await Eventually.TrueAsync(async () => await WalletAsync(factory, player) == 25, "the grant read from the new topic", TimeSpan.FromSeconds(90));
    }
}
