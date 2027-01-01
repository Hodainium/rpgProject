using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Rpg.Client;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Internal;
using Rpg.Contracts.Serialization;
using Rpg.EconomyApi.Tests.Infrastructure;
using Rpg.GameServerApi.Tests.Infrastructure;
using static Rpg.EconomyApi.Tests.Infrastructure.EconomyFixtures;

namespace Rpg.EconomyApi.Tests;

/// <summary>
/// The run-start and fence calls Runs makes (spec economy-split E7, E10), the internal role, and dusting while a run is in play
/// (spec remove-run-lock): a start answers the account's pool and stores nothing, so any owned card can be dusted at any time.
/// </summary>
[Collection(StackCollection.Name)]
public class RunStartTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Name([System.Runtime.CompilerServices.CallerMemberName] string test = "") => $"{test}-{Guid.NewGuid():N}";

    private static async Task<EconomyFactory> SeededAsync(StackFixture stack)
    {
        var factory = await EconomyFactory.CreateAsync(stack);
        await SeedAsync(factory);
        return factory;
    }

    private static async Task<HttpResponseMessage> StartAsync(HttpClient service, Guid player, Guid runId, long session,
        params string[] party) =>
        await service.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/run-start",
            new RunStartCheckRequest(runId, session, party.Length == 0 ? ["hero.a"] : party, "Ann"), RpgJson.Options, Ct);

    private static async Task<RunStartCheckResponse> StartedAsync(HttpClient service, Guid player, Guid runId, long session,
        params string[] party)
    {
        using var response = await StartAsync(service, player, runId, session, party);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RunStartCheckResponse>(RpgJson.Options, Ct))!;
    }

    private static async Task<DustResponse> DustAsync(GameServerClient client, long session, string card) =>
        await client.DustCardAsync(card, new AccountActionRequest(Guid.NewGuid(), session,
            (await client.GetCollectionAsync(Ct)).AccountVersion), Ct);

    private static async Task<int?> ProblemCodeAsync(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, Ct);
        return problem?.ErrorCode;
    }

    // ---- the run start ---------------------------------------------------------------------------------------------

    /// <summary>E7: the pool is the core set plus what the player owns at the start.</summary>
    [Fact]
    public async Task RunStart_AnswersThePool_OfWhatTheAccountOwnsNow()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1");
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var runId = RunIds.Next();

        var first = await StartedAsync(service, player, runId, session, "hero.a");
        await OwnAsync(factory, player, "item.k2");
        var next = await StartedAsync(service, player, RunIds.Next(), session, "hero.a");

        Assert.Equal(runId, first.RunId);
        Assert.Equal(new[] { "item.core1", "item.core2", "item.k1" }, first.CardPool!.Order(StringComparer.Ordinal));
        Assert.Contains("hero.a", first.UnlockedCharacterIds!);
        Assert.DoesNotContain("hero.m1", first.UnlockedCharacterIds!);
        Assert.Equal(new[] { "item.core1", "item.core2", "item.k1", "item.k2" }, next.CardPool!.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Spec remove-run-lock RL3, RL4, F5: an accepted start writes no row in any table, so one that Runs then fails to write leaves
    /// nothing behind, and the next start is answered the same. The lock's table is gone.
    /// </summary>
    [Fact]
    public async Task RunStart_LeavesNothingBehind()
    {
        // The relay off: it deletes the session's published fact from economy_outbox, which would move the counts below.
        await using var factory = await EconomyFactory.CreateAsync(stack, new Dictionary<string, string?> { ["Outbox:Enabled"] = "false" });
        await SeedAsync(factory);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1");
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        var before = await RowsAsync(factory);

        var failed = await StartedAsync(service, player, RunIds.Next(), session);   // Runs' transaction fails after this

        Assert.Equal(before, await RowsAsync(factory));
        var next = await StartedAsync(service, player, RunIds.Next(), session);
        Assert.Equal(failed.CardPool, next.CardPool);
        Assert.Equal(before, await RowsAsync(factory));
        Assert.True(await factory.ScalarAsync<bool>("SELECT to_regclass('run_locks') IS NULL"));
    }

    /// <summary>Every table's row count ("accounts=1|cards=20|...").</summary>
    private static async Task<string> RowsAsync(EconomyFactory factory)
    {
        var tables = await factory.ScalarAsync<string[]>(
            "SELECT array_agg(table_name::text ORDER BY table_name) FROM information_schema.tables WHERE table_schema = 'public'");
        var rows = new List<string>();
        foreach (var table in tables)
        {
            rows.Add($"{table}={await factory.ScalarAsync<long>($"SELECT count(*) FROM \"{table}\"")}");
        }

        return string.Join("|", rows);
    }

    [Fact]
    public async Task RunStart_AReplacedSession_Is1412()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var old = (await client.StartAccountSessionAsync(Ct)).Session;
        var current = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();

        using var response = await StartAsync(service, player, RunIds.Next(), old);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, Ct);
        Assert.Equal((ApiErrors.AccountSessionReplaced, current), (problem!.ErrorCode, problem.CurrentSession));
    }

    [Fact]
    public async Task RunStart_ACharacterNotOwned_Is1409()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();

        using var response = await StartAsync(service, player, RunIds.Next(), session, "hero.a", "hero.m1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ApiErrors.CharacterLocked, await ProblemCodeAsync(response));
    }

    /// <summary>E11, F24 (the role half): a player's token, or a service without economy-internal, is 403 1306; no token is 401.</summary>
    [Fact]
    public async Task Internal_RequiresTheEconomyInternalRole()
    {
        await using var factory = await SeededAsync(stack);
        var (_, player) = factory.Player(Name());
        var token = TestTokens.Issue(Name());
        using var asPlayer = factory.CreateClient();
        asPlayer.DefaultRequestHeaders.Authorization = new("Bearer", token.AccessToken);
        using var otherService = factory.Service("rpg-verifier", PlayerAuth.RunsInternalRole);
        using var anonymous = factory.CreateClient();

        foreach (var caller in new[] { asPlayer, otherService })
        {
            using var start = await StartAsync(caller, player, Guid.NewGuid(), 1);
            Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
            Assert.Equal(ApiErrors.EconomyInternalRequired, await ProblemCodeAsync(start));
            using var fence = await caller.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/fence", new SessionFenceRequest(1),
                RpgJson.Options, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, fence.StatusCode);
            Assert.Equal(ApiErrors.EconomyInternalRequired, await ProblemCodeAsync(fence));
        }

        using var none = await StartAsync(anonymous, player, Guid.NewGuid(), 1);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
    }

    /// <summary>A service token is no player's on the public paths (spec player-auth A6, as the API's).</summary>
    [Fact]
    public async Task AServiceToken_IsNoPlayer_OnThePublicPaths()
    {
        await using var factory = await SeededAsync(stack);
        using var service = factory.Service();

        using var wallet = await service.GetAsync("/api/v1/wallet", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, wallet.StatusCode);
        Assert.Equal(ApiErrors.ServiceAccountNotAPlayer, await ProblemCodeAsync(wallet));
    }

    /// <summary>E10: the abandon's fence, session only: 204 while current, 409 1412 with the current session after a new login.</summary>
    [Fact]
    public async Task Fence_HoldsForTheCurrentSession_Only()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        var first = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();

        using (var ok = await service.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/fence", new SessionFenceRequest(first),
                   RpgJson.Options, Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        }

        var second = (await client.StartAccountSessionAsync(Ct)).Session;
        using var stale = await service.PostAsJsonAsync($"/internal/v1/accounts/{player:D}/fence", new SessionFenceRequest(first),
            RpgJson.Options, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var problem = await stale.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, Ct);
        Assert.Equal((ApiErrors.AccountSessionReplaced, second), (problem!.ErrorCode, problem.CurrentSession));
    }

    // ---- a dust while a run is in play -----------------------------------------------------------------------------------

    /// <summary>
    /// Spec remove-run-lock RL1, F1: a card the current run started with is dusted like any other: the same answer and the same
    /// ledger rows as with no run.
    /// </summary>
    [Fact]
    public async Task Dust_DuringARun_Succeeds()
    {
        await using var factory = await SeededAsync(stack);
        using var service = factory.Service();
        var results = new List<(int Gained, int Dust, string[] Ledger)>();
        foreach (var playing in new[] { true, false })
        {
            var (client, player) = factory.Player(Name());
            await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
            var session = (await client.StartAccountSessionAsync(Ct)).Session;
            if (playing)
            {
                Assert.Contains("item.k1", (await StartedAsync(service, player, RunIds.Next(), session)).CardPool!);
            }

            var dust = await DustAsync(client, session, "item.k1");

            Assert.Empty((await client.GetCollectionAsync(Ct)).Owned);
            results.Add(((int)dust.DustGained, (int)dust.Dust, await factory.ScalarAsync<string[]>(
                """
                SELECT array_agg(line ORDER BY line) FROM (
                  SELECT card_id || ' ' || delta || ' ' || reason AS line FROM card_ledger WHERE player_id = $1
                  UNION ALL SELECT currency || ' ' || delta || ' ' || reason FROM wallet_ledger WHERE player_id = $1) AS l
                """, player)));
        }

        Assert.True(results[0].Gained > 0);
        Assert.Equal((results[1].Gained, results[1].Dust), (results[0].Gained, results[0].Dust));
        Assert.Equal(results[1].Ledger, results[0].Ledger);
    }

    /// <summary>
    /// Spec remove-run-lock RL5, F4: Economy calls no other service. It has no <c>Runs</c> settings and no HTTP client to call one
    /// with, so a dust during a run works with Runs down.
    /// </summary>
    [Fact]
    public async Task Dust_NeedsNoOtherService()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1");
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();
        await StartedAsync(service, player, RunIds.Next(), session);

        Assert.True((await DustAsync(client, session, "item.k1")).DustGained > 0);

        Assert.False(factory.Services.GetRequiredService<IConfiguration>().GetSection("Runs").Exists());
        Assert.Null(factory.Services.GetService<IHttpClientFactory>());
    }

    /// <summary>
    /// The premise of Runs' superseded check (a start older than a stored run is 1414): Postgres orders the ids Runs makes
    /// (Guid.CreateVersion7) by the time they were made.
    /// </summary>
    [Fact]
    public async Task RunIds_CompareInCreationOrder_InPostgres()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        await factory.MigrateAsync();
        var start = DateTimeOffset.UtcNow;
        Guid[] made = [.. Enumerable.Range(0, 50).Select(i => Guid.CreateVersion7(start.AddMilliseconds(i)))];
        Guid[] shuffled = [.. made.OrderBy(_ => Random.Shared.Next())];

        var ordered = await factory.ScalarAsync<Guid[]>("SELECT array_agg(id ORDER BY id) FROM unnest($1::uuid[]) AS t(id)", shuffled);

        Assert.Equal(made, ordered);
    }

    /// <summary>
    /// Spec remove-run-lock 2.3, F3: a dust racing a run start. The account lock orders them: the card is in the pool exactly when the
    /// start went first, and the dust succeeds either way.
    /// </summary>
    [Fact]
    public async Task Dust_RacingRunStart()
    {
        await using var factory = await SeededAsync(stack);
        using var service = factory.Service();
        for (var i = 0; i < 8; i++)
        {
            var (client, player) = factory.Player(Name() + i);
            await OwnAsync(factory, player, "item.k1", DateTimeOffset.UtcNow.AddMinutes(-5));
            var session = (await client.StartAccountSessionAsync(Ct)).Session;
            var version = (await client.GetCollectionAsync(Ct)).AccountVersion;

            var dust = Task.Run(() => client.DustCardAsync("item.k1", new AccountActionRequest(Guid.NewGuid(), session, version), Ct), Ct);
            var start = Task.Run(() => StartedAsync(service, player, RunIds.Next(), session), Ct);
            var (dusted, pool) = (await dust, (await start).CardPool!);

            Assert.True(dusted.DustGained > 0);
            Assert.Equal(pool.Contains("item.k1") ? 3 : 2, pool.Count);   // nothing else of the pool moves
            Assert.Empty((await client.GetCollectionAsync(Ct)).Owned);
        }
    }

    /// <summary>The two orders of that race, one at a time: a start before the dust has the card, one after it does not.</summary>
    [Fact]
    public async Task ThePool_HasTheCard_ExactlyWhenTheStartWentFirst()
    {
        await using var factory = await SeededAsync(stack);
        var (client, player) = factory.Player(Name());
        await OwnAsync(factory, player, "item.k1");
        var session = (await client.StartAccountSessionAsync(Ct)).Session;
        using var service = factory.Service();

        var before = await StartedAsync(service, player, RunIds.Next(), session);
        await DustAsync(client, session, "item.k1");
        var after = await StartedAsync(service, player, RunIds.Next(), session);

        Assert.Contains("item.k1", before.CardPool!);
        Assert.DoesNotContain("item.k1", after.CardPool!);
    }

    /// <summary>
    /// Spec remove-run-lock 3.2, F7: migration 0010 drops the lock's table, deletes the lock facts parked from run.facts (whatever the
    /// environment's topic prefix) and that group's offsets, and keeps the payouts parked from run.verified.
    /// </summary>
    [Fact]
    public async Task Migration_DropsParkedLockFacts_KeepsParkedPayouts()
    {
        await using var data = NpgsqlDataSource.Create(await stack.NewDatabaseAsync());
        async Task RunAsync(string sql)
        {
            await using var command = data.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(Ct);
        }

        foreach (var (_, sql) in EconomyMigrations.Scripts.Where(s => string.CompareOrdinal(s.Name, "0010") < 0))
        {
            await RunAsync(sql);
        }

        await RunAsync("""
            INSERT INTO economy_parked_events (event_id, topic, partition, "offset", type, key, value, headers, reason, attempts) VALUES
              (gen_random_uuid(), 'run.facts', 0, 1, 'RunEnded', 'k', '', '[]', 'test', 1),
              (gen_random_uuid(), 'dev.run.facts', 0, 2, 'RunStarted', 'k', '', '[]', 'test', 1),
              (gen_random_uuid(), 'run.verified', 0, 1, 'ActionVerified', 'k', '', '[]', 'test', 1),
              (gen_random_uuid(), 'dev.run.verified', 0, 2, 'ActionVerified', 'k', '', '[]', 'test', 1);
            INSERT INTO economy_consumer_offsets (group_name, topic, partition, applied_offset, updated_at) VALUES
              ('rpg-economy-locks', 'run.facts', 0, 5, now()), ('rpg-economy-runs', 'run.verified', 0, 7, now())
            """);

        await RunAsync(EconomyMigrations.Scripts.Single(s => s.Name.StartsWith("0010", StringComparison.Ordinal)).Sql);

        await using var select = data.CreateCommand(
            """
            SELECT (SELECT array_agg(topic ORDER BY topic) FROM economy_parked_events),
                   (SELECT array_agg(group_name) FROM economy_consumer_offsets), to_regclass('run_locks') IS NULL
            """);
        await using var reader = await select.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(["dev.run.verified", "run.verified"], reader.GetFieldValue<string[]>(0));
        Assert.Equal(["rpg-economy-runs"], reader.GetFieldValue<string[]>(1));
        Assert.True(reader.GetBoolean(2));
    }

    /// <summary>The run start waits for the card seeder's first pass (503 1501) rather than answer a run with no pool.</summary>
    [Fact]
    public async Task RunStart_BeforeTheCatalogIsSeeded_Is503()
    {
        await using var factory = await EconomyFactory.CreateAsync(stack);
        factory.TestServices = services =>   // the seeder still on its first pass: it never runs here
        {
            var seeder = services.Single(d => d.ImplementationType == typeof(CardSeeder));
            services.Remove(seeder);
        };
        await factory.MigrateAsync();
        using var service = factory.Service();

        using var response = await StartAsync(service, Guid.NewGuid(), RunIds.Next(), 1);
        using var ready = await factory.CreateClient().GetAsync("/health/ready", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ApiErrors.ServiceUnavailable, await ProblemCodeAsync(response));
        Assert.True(response.Headers.RetryAfter is not null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);   // not ready while the catalog is not seeded
    }
}
