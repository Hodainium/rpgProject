using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Economy;
using Rpg.Economy;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// Spec economy-rewards (slice 4c): the reward-rule table and its admin path (F4–F6, F8, F9), the lookup the payouts use, and
/// the cycle resets (spec economy-challenges). Ported from the API suite (spec economy-split 4b) onto the Economy service: the
/// admin is a token with the economy-admin role; Economy has no outbox, so the API suite's "no event written" checks on it went
/// with the table (nothing here can write one).
/// </summary>
[Collection(StackCollection.Name)]
public class RewardRuleTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RewardRuleRequest Lich(int amount) => new("boss/enemy.lich", "gems", amount);

    /// <summary>The API suite's <c>ClientAsync(factory, "designer")</c>: the designer holds the economy-admin role.</summary>
    private static GameServerClient Designer(EconomyFactory factory) => factory.Player("designer", PlayerAuth.EconomyAdminRole).Client;

    [Fact]
    public async Task APut_CreatesConsecutiveVersions_AndTheListShowsTheLatest()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);

        var first = await admin.PutRewardRuleAsync(Lich(10), Ct);
        var second = await admin.PutRewardRuleAsync(Lich(25), Ct);
        await admin.PutRewardRuleAsync(new("boss/enemy.golem", "gems", 5), Ct);
        var list = await admin.ListRewardRulesAsync(Ct);

        Assert.Equal((1, 10, "designer"), (first.Version, first.Amount, first.CreatedBy));
        Assert.Equal((2, 25, 0), (second.Version, second.Amount, second.Generation));
        Assert.Equal(["boss/enemy.golem:1:5", "boss/enemy.lich:2:25"], list.Rules.Select(r => $"{r.ChallengeId}:{r.Version}:{r.Amount}"));
        Assert.Equal(3L, await ScalarAsync(factory, "SELECT count(*) FROM reward_rules"));  // append-only
    }

    [Fact]
    public async Task AWeeklyRule_StoresItsCycleAndEnd()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        var ends = DateTimeOffset.UtcNow.AddDays(30);

        var put = await admin.PutRewardRuleAsync(new("demo.challenge.lich_trial.fast", "gems", 10, RewardCycles.Weekly, ends), Ct);
        var list = await admin.ListRewardRulesAsync(Ct);

        Assert.Equal((10, RewardCycles.Weekly), (put.Amount, put.Cycle));
        Assert.Equal(ends.ToUnixTimeMilliseconds(), put.EndsAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal((10, RewardCycles.Weekly), (list.Rules.Single().Amount, list.Rules.Single().Cycle));
        Assert.Equal(ends.ToUnixTimeMilliseconds(), list.Rules.Single().EndsAt!.Value.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task APut_AppendsAVersion_WhoChangedItAndTheAmountBeforeItAreInTheTable()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);

        await admin.PutRewardRuleAsync(Lich(10), Ct);
        await admin.PutRewardRuleAsync(Lich(25), Ct);

        // Spec drop-kafka 3.1: the table is the record of a change (RewardRuleChanged repeated it).
        Assert.Equal(["1|10|designer", "2|25|designer"], await TextsAsync(factory,
            "SELECT version || '|' || amount || '|' || created_by FROM reward_rules WHERE challenge_id = 'boss/enemy.lich' ORDER BY version"));
    }

    [Fact]
    public async Task RetiringARule_IsAPutWithAmountZero()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        await admin.PutRewardRuleAsync(Lich(10), Ct);

        var retired = await admin.PutRewardRuleAsync(Lich(0), Ct);

        Assert.Equal((2, 0), (retired.Version, retired.Amount));
    }

    [Fact]
    public async Task APutWithoutAnAmount_IsRefused_NotTreatedAsRetire()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        using var request = new HttpRequestMessage(HttpMethod.Put, "api/v1/admin/reward-rules")
        {
            Content = new StringContent("""{"challengeId":"boss/enemy.lich","currency":"gems"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", admin.AccessToken);

        using var response = await factory.CreateClient().SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM reward_rules"));
    }

    public static TheoryData<string, string, string, int, int> BadRules() => new()
    {
        { "boss/enemy.lich", "dust", "once", 10, 0 },     // unknown currency
        { "boss/enemy:lich", "gems", "once", 10, 0 },     // ':' in the id
        { "boss/enemy lich", "gems", "once", 10, 0 },     // whitespace
        { "", "gems", "once", 10, 0 },                    // empty id
        { "boss/enemy.lich", "gems", "daily", 10, 0 },    // unknown cycle
        { "boss/enemy.lich", "gems", "once", -1, 0 },
        { "boss/enemy.lich", "gems", "once", 100001, 0 }, // over the cap
        { "boss/enemy.lich", "gems", "once", 10, -1 },    // endsAt one day in the past
    };

    [Theory]
    [MemberData(nameof(BadRules))]
    public async Task InvalidRule_Is400_1301_AndNothingIsWritten(string id, string currency, string cycle, int amount, int endsInDays)  // C15
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        DateTimeOffset? ends = endsInDays == 0 ? null : DateTimeOffset.UtcNow.AddDays(endsInDays);

        var error = await Assert.ThrowsAsync<GameServerApiException>(
            () => admin.PutRewardRuleAsync(new RewardRuleRequest(id, currency, amount, cycle, ends), Ct));

        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.RewardRuleInvalid), (error.StatusCode, error.ErrorCode));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM reward_rules"));
    }

    [Fact]
    public async Task TheCap_IsConfigurable()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack, new Dictionary<string, string?>
        {
            ["Economy:MaxRewardAmount"] = "50",
        });
        var admin = Designer(factory);

        Assert.Equal(50, (await admin.PutRewardRuleAsync(Lich(50), Ct)).Amount);
        var error = await Assert.ThrowsAsync<GameServerApiException>(() => admin.PutRewardRuleAsync(Lich(51), Ct));
        Assert.Equal(ApiErrors.RewardRuleInvalid, error.ErrorCode);
    }

    [Fact]
    public async Task Admin_RequiresTheRole()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var (player, _) = factory.Player("alice");
        var anonymous = new GameServerClient(factory.CreateClient());
        var reset = new RewardCycleResetRequest("boss/enemy.lich");

        var put = await Assert.ThrowsAsync<GameServerApiException>(() => player.PutRewardRuleAsync(Lich(10), Ct));
        var list = await Assert.ThrowsAsync<GameServerApiException>(() => player.ListRewardRulesAsync(Ct));
        var resetDenied = await Assert.ThrowsAsync<GameServerApiException>(() => player.ResetRewardCycleAsync(reset, Ct));  // C19
        var noToken = await Assert.ThrowsAsync<GameServerApiException>(() => anonymous.PutRewardRuleAsync(Lich(10), Ct));
        var resetNoToken = await Assert.ThrowsAsync<GameServerApiException>(() => anonymous.ResetRewardCycleAsync(reset, Ct));

        Assert.Equal((HttpStatusCode.Forbidden, ApiErrors.AdminRequired), (put.StatusCode, put.ErrorCode));
        Assert.Equal((HttpStatusCode.Forbidden, ApiErrors.AdminRequired), (resetDenied.StatusCode, resetDenied.ErrorCode));
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, resetNoToken.StatusCode);
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM reward_rules"));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM reward_cycle_resets"));
    }

    [Fact]
    public async Task ConcurrentPuts_ProduceConsecutiveVersions()  // C17
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);

        var responses = await Task.WhenAll(Enumerable.Range(1, 12).Select(n => admin.PutRewardRuleAsync(Lich(n), Ct)));

        Assert.Equal(Enumerable.Range(1, 12), responses.Select(r => r.Version).Order());
        Assert.Equal(12L, await ScalarAsync(factory, "SELECT count(DISTINCT version) FROM reward_rules"));
        Assert.Equal(12L, await ScalarAsync(factory, "SELECT max(version) FROM reward_rules"));
        // Each version but the first has the one before it, so the amount before it reads from the table.
        Assert.Equal(11L, await ScalarAsync(factory,
            "SELECT count(*) FROM reward_rules r WHERE EXISTS (SELECT 1 FROM reward_rules b WHERE b.challenge_id = r.challenge_id AND b.version = r.version - 1)"));
    }

    [Fact]
    public async Task ARuleChange_IsTheCallersTransaction()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        var data = factory.Data;
        await factory.MigrateAsync();

        // The caller's transaction rolls back after both writes: neither survives.
        await using (var connection = await data.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await RewardRules.InsertVersionAsync(connection, transaction, Lich(10), Guid.NewGuid(), "designer", DateTimeOffset.UtcNow, Ct);
            await transaction.RollbackAsync(Ct);
        }

        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM reward_rules"));
        Assert.Equal(1, (await admin.PutRewardRuleAsync(Lich(10), Ct)).Version);   // the rolled-back version took no number
    }

    [Fact]
    public async Task SeedRules_FillOnlyChallengesWithoutARule_AndNeverOverwriteAnAdminRule()
    {
        var seeds = new Dictionary<string, string?>
        {
            ["Economy:SeedRules:0:ChallengeId"] = "boss/enemy.lich", ["Economy:SeedRules:0:Currency"] = "gems",
            ["Economy:SeedRules:0:Amount"] = "10",
            ["Economy:SeedRules:1:ChallengeId"] = "demo.challenge.lich_trial.fast", ["Economy:SeedRules:1:Currency"] = "gems",
            ["Economy:SeedRules:1:Amount"] = "5", ["Economy:SeedRules:1:Cycle"] = "weekly",
        };
        await using var factory = await EconomyFactory.CreateAsync(stack, seeds);
        var admin = Designer(factory);
        await WaitAsync(async () => await ScalarAsync(factory, "SELECT count(*) FROM reward_rules") == 2);

        await admin.PutRewardRuleAsync(Lich(25), Ct);
        var options = factory.Services.GetRequiredService<IOptions<EconomyOptions>>().Value;
        var created = await RewardRules.SeedAsync(factory.Data, options.SeedRules,  // a restart
            options.MaxRewardAmount, DateTimeOffset.UtcNow, Ct);

        Assert.Equal(0, created);  // F9
        var list = await admin.ListRewardRulesAsync(Ct);
        var lich = list.Rules.Single(r => r.ChallengeId == "boss/enemy.lich");
        var fast = list.Rules.Single(r => r.ChallengeId == "demo.challenge.lich_trial.fast");
        Assert.Equal((2, 25), (lich.Version, lich.Amount));
        Assert.Equal((1, 5, RewardCycles.Weekly), (fast.Version, fast.Amount, fast.Cycle));
        Assert.Equal("seed", (await TextsAsync(factory, "SELECT created_by FROM reward_rules WHERE challenge_id = 'demo.challenge.lich_trial.fast'")).Single());
    }

    [Fact]
    public async Task TheSchema_RefusesBadChallengeIds_AndTheLookupTakesTheLatestVersionInForce()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        await admin.PutRewardRuleAsync(Lich(10), Ct);
        await admin.PutRewardRuleAsync(Lich(25), Ct);
        await ExecuteAsync(factory,
            "INSERT INTO reward_rules (challenge_id, currency, amount, version, effective_from, created_by) VALUES ('boss/enemy.lich','gems',99,3, now() + interval '1 hour','t')");

        foreach (var id in new[] { "a:b", "a b", "a\tb", "" })
        {
            await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(factory,
                $"INSERT INTO reward_rules (challenge_id, currency, amount, version, created_by) VALUES ('{id}','gems',1,1,'t')"));
        }

        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(factory,
            "INSERT INTO reward_rules (challenge_id, currency, amount, version, created_by) VALUES ('boss/enemy.lich','gems',1,2,'t')"));  // UNIQUE (challenge, version)
        await using var connection = await factory.Data.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var rule = await RewardRules.LookupAsync(connection, transaction, "boss/enemy.lich", DateTimeOffset.UtcNow, Ct);
        var none = await RewardRules.LookupAsync(connection, transaction, "boss/enemy.nobody", DateTimeOffset.UtcNow, Ct);

        Assert.Equal((2, 25), (rule!.Version, rule.Amount));  // the version dated in the future is ignored
        Assert.Null(none);
    }

    // ---- Cycle resets (spec economy-challenges 2.2, C18-C20, C24) ----

    private static async Task<Guid> AddPlayerAsync(EconomyFactory factory, string name)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(factory, $"INSERT INTO accounts (player_id, display_name, created_at) VALUES ('{id}', '{name}', now())");
        return id;
    }

    [Fact]
    public async Task AResetForEveryone_RaisesTheGlobalGeneration_ShowsInTheList_AndRecordsItsReason()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        await admin.PutRewardRuleAsync(Lich(10), Ct);

        var first = await admin.ResetRewardCycleAsync(new RewardCycleResetRequest("boss/enemy.lich", Reason: "run it again"), Ct);
        var second = await admin.ResetRewardCycleAsync(new RewardCycleResetRequest("boss/enemy.lich"), Ct);
        var list = await admin.ListRewardRulesAsync(Ct);

        Assert.Equal((1, (Guid?)null, "designer"), (first.Generation, first.PlayerId, first.ResetBy));
        Assert.Equal(2, second.Generation);
        Assert.Equal(2, list.Rules.Single().Generation);
        // Spec drop-kafka 3.1: the resets table is the record (RewardCycleReset repeated it).
        Assert.Equal(["1|designer|run it again", "2|designer|"], await TextsAsync(factory,
            "SELECT generation || '|' || reset_by || '|' || COALESCE(reason, '') FROM reward_cycle_resets WHERE challenge_id = 'boss/enemy.lich' ORDER BY generation"));
    }

    [Fact]
    public async Task AResetForOnePlayer_CountsItsOwnGeneration_AndLeavesTheGlobalOneAlone()  // C24
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        var alice = await AddPlayerAsync(factory, "alice");
        var bob = await AddPlayerAsync(factory, "bob");
        await admin.PutRewardRuleAsync(Lich(10), Ct);

        var a1 = await admin.ResetRewardCycleAsync(new("boss/enemy.lich", alice), Ct);
        var a2 = await admin.ResetRewardCycleAsync(new("boss/enemy.lich", alice), Ct);
        var b1 = await admin.ResetRewardCycleAsync(new("boss/enemy.lich", bob), Ct);
        var everyone = await admin.ResetRewardCycleAsync(new("boss/enemy.lich"), Ct);

        Assert.Equal([1, 2, 1, 1], new[] { a1.Generation, a2.Generation, b1.Generation, everyone.Generation });
        Assert.Equal(alice, a1.PlayerId);
        Assert.Equal(1, (await admin.ListRewardRulesAsync(Ct)).Rules.Single().Generation);  // the list shows the global one
    }

    [Fact]
    public async Task ConcurrentResets_AreConsecutive_InEveryScope()  // C20
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        var alice = await AddPlayerAsync(factory, "alice");
        await admin.PutRewardRuleAsync(Lich(10), Ct);

        var everyone = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => admin.ResetRewardCycleAsync(new("boss/enemy.lich"), Ct)));
        var one = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => admin.ResetRewardCycleAsync(new("boss/enemy.lich", alice), Ct)));

        Assert.Equal(Enumerable.Range(1, 8), everyone.Select(r => r.Generation).Order());
        Assert.Equal(Enumerable.Range(1, 8), one.Select(r => r.Generation).Order());
    }

    [Fact]
    public async Task AResetOfUnknownTargets_Is404_1303_AndABadIdIs400_1301()  // C19
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        await admin.PutRewardRuleAsync(Lich(10), Ct);

        var noRule = await Assert.ThrowsAsync<GameServerApiException>(() => admin.ResetRewardCycleAsync(new("boss/enemy.nobody"), Ct));
        var noPlayer = await Assert.ThrowsAsync<GameServerApiException>(() => admin.ResetRewardCycleAsync(new("boss/enemy.lich", Guid.NewGuid()), Ct));
        var badId = await Assert.ThrowsAsync<GameServerApiException>(() => admin.ResetRewardCycleAsync(new("boss/enemy lich"), Ct));

        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.RewardTargetUnknown), (noRule.StatusCode, noRule.ErrorCode));
        Assert.Equal((HttpStatusCode.NotFound, ApiErrors.RewardTargetUnknown), (noPlayer.StatusCode, noPlayer.ErrorCode));
        Assert.Equal((HttpStatusCode.BadRequest, ApiErrors.RewardRuleInvalid), (badId.StatusCode, badId.ErrorCode));
        Assert.Equal(0L, await ScalarAsync(factory, "SELECT count(*) FROM reward_cycle_resets"));
    }

    [Fact]
    public async Task AResetOfARetiredChallenge_IsAllowed_BecauseItStillHasARule()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        await admin.PutRewardRuleAsync(Lich(10), Ct);
        await admin.PutRewardRuleAsync(Lich(0), Ct);

        var reset = await admin.ResetRewardCycleAsync(new("boss/enemy.lich"), Ct);

        Assert.Equal(1, reset.Generation);
    }

    [Fact]
    public async Task TheResetsUniqueIndex_RefusesATwinGeneration_InTheSameScope()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        var admin = Designer(factory);
        var alice = await AddPlayerAsync(factory, "alice");
        await admin.PutRewardRuleAsync(Lich(10), Ct);
        await admin.ResetRewardCycleAsync(new("boss/enemy.lich"), Ct);
        await admin.ResetRewardCycleAsync(new("boss/enemy.lich", alice), Ct);

        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(factory,
            "INSERT INTO reward_cycle_resets (challenge_id, generation, reset_by) VALUES ('boss/enemy.lich', 1, 't')"));
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(factory,
            $"INSERT INTO reward_cycle_resets (challenge_id, player_id, generation, reset_by) VALUES ('boss/enemy.lich', '{alice}', 1, 't')"));
    }

    private static async Task<long> ScalarAsync(EconomyFactory factory, string sql)
    {
        await factory.MigrateAsync();
        await using var command = factory.Data.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
    }

    private static async Task<List<string>> TextsAsync(EconomyFactory factory, string sql)
    {
        await using var command = factory.Data.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static async Task ExecuteAsync(EconomyFactory factory, string sql)
    {
        await factory.MigrateAsync();
        await factory.ExecuteAsync(sql);
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(100, Ct);
        }
    }
}
