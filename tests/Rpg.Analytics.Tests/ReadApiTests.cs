using System.Net;
using Rpg.Analytics.Tests.Infrastructure;
using Rpg.Client;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Runs;
using Rpg.GameServerApi.Tests.Infrastructure;

namespace Rpg.Analytics.Tests;

/// <summary>
/// Spec game-analytics 3.6, G13, 6.3 "Read API": each area with verified, from, to and limit through the typed client; 400 on a
/// bad window or limit; 401 without a token; 403 1302 without the role; asOf is the last refresh; the flags need ops-admin.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class ReadApiTests(StackFixture stack)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(AnalyticsFactory Factory, Scenario.Runs Runs)> SeededAsync()
    {
        var factory = await AnalyticsFactory.CreateAsync(stack,
            settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" }, kafkaTopics: false);
        await factory.MigrateAsync();
        var runs = Scenario.Build(start: DateTimeOffset.UtcNow.AddHours(-2));
        await factory.Projector.ProjectBatchAsync(runs.Stream.Facts.Select((f, i) => f.Message(i)).ToList(), Ct);
        Assert.True(await factory.RefreshAsync());
        return (factory, runs);
    }

    private static AnalyticsClient Client(AnalyticsFactory factory, params string[] roles)
    {
        var http = factory.CreateClient();
        return new AnalyticsClient(http, TestTokens.Issue("reader-" + string.Join('-', roles), roles).AccessToken);
    }

    [Fact]
    public async Task EachArea_AnswersInBothSplits_WithAsOfTheLastRefresh()
    {
        var (factory, _) = await SeededAsync();
        await using var _ = factory;
        var reader = Client(factory, PlayerAuth.AnalyticsReaderRole);
        var refreshedAt = (DateTime)(await factory.Data.CreateCommand("SELECT refreshed_at FROM view_refreshes").ExecuteScalarAsync(Ct))!;

        var characters = await reader.GetCharactersAsync(ct: Ct);
        Assert.True(characters.VerifiedOnly);
        Assert.Equal(new DateTimeOffset(refreshedAt, TimeSpan.Zero), characters.AsOf);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow), characters.To);
        Assert.Equal(characters.To.AddDays(-29), characters.From);
        Assert.Equal(new CharacterStat("warrior", 2, 1, 2, 1), characters.Rows[0]);   // most runs first
        Assert.Equal(3, characters.Rows.Count);

        var all = await reader.GetCharactersAsync(verified: false, ct: Ct);
        Assert.Equal(new CharacterStat("cleric", 2, 1, 2, 1), all.Rows.Single(r => r.CharacterId == "cleric"));   // + the abandoned run

        Assert.Equal(["cleric,warrior|1|1|1", "rogue,warrior|1|0|0"], (await reader.GetPartiesAsync(ct: Ct)).Rows
            .Select(p => $"{string.Join(',', p.CharacterIds)}|{p.Runs}|{p.Wins}|{p.FloorsReachedSum}"));
        Assert.Equal(new MoveStat("unit.warrior", "Slash", 4, 1, 0), (await reader.GetMovesAsync(ct: Ct)).Rows[0]);
        var items = (await reader.GetItemsAsync(ct: Ct)).Rows;
        Assert.Contains(new ItemStat("item.coin", "Item", "Treasure", "warrior", 0, 1, 0, 0), items);
        Assert.Contains(new ItemStat("item.coin", "Item", "Treasure", null, 1, 0, 0, 0), items);
        Assert.Equal([new EventDecisionStat("ev.altar", 0, 1, 1)], (await reader.GetEventsAsync(ct: Ct)).Rows);
        Assert.Contains(new RunDepthStat("run.the_descent", "Abandoned", 0, 1), (await reader.GetRunsAsync(verified: false, ct: Ct)).Rows);
        Assert.Equal(3, (await reader.GetEncountersAsync(ct: Ct)).Rows.Count);
        Assert.Single((await reader.GetEncountersAsync(limit: 1, ct: Ct)).Rows);

        // A window before the stream holds nothing.
        var old = await reader.GetCharactersAsync(from: new DateOnly(2025, 1, 1), to: new DateOnly(2025, 1, 31), ct: Ct);
        Assert.Empty(old.Rows);

        var live = await reader.GetLiveAsync(ct: Ct);
        Assert.Equal(1, live.Hours.Sum(h => h.RunsWon));
        Assert.Equal(3, (await reader.GetLiveAsync(verified: false, ct: Ct)).Hours.Sum(h => h.RunsStarted));
    }

    [Theory]
    [InlineData("characters?from=2026-12-05&to=2026-12-01")]   // from after to
    [InlineData("characters?from=2024-01-01&to=2026-01-01")]   // more than 366 days
    [InlineData("characters?from=yesterday")]
    [InlineData("characters?limit=0")]
    [InlineData("characters?limit=501")]
    [InlineData("characters?verified=maybe")]
    [InlineData("live?hours=49")]
    public async Task ABadParameter_Is400(string query)
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack,
            settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" }, kafkaTopics: false);
        using var http = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        using var response = await http.GetAsync("/api/v1/analytics/" + query, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Access_FollowsG13()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack,
            settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" }, kafkaTopics: false);
        using var anonymous = factory.CreateClient();
        using (var response = await anonymous.GetAsync("/api/v1/analytics/characters", Ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var player = factory.ClientWith();
        foreach (var path in new[] { "characters", "live", "flags" })
        {
            using var response = await player.GetAsync("/api/v1/analytics/" + path, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("1302", await response.Content.ReadAsStringAsync(Ct));
        }

        using var reader = factory.ClientWith(PlayerAuth.AnalyticsReaderRole);
        using (var flags = await reader.GetAsync("/api/v1/analytics/flags", Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, flags.StatusCode);   // the flags are ops-admin only
        }

        using (var unknown = await reader.GetAsync("/api/v1/analytics/leaderboards", Ct))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);   // not an area (a board is leaderboards/{board})
        }

        using var ops = factory.ClientWith(PlayerAuth.OpsAdminRole);
        foreach (var path in new[] { "characters", "live", "flags" })
        {
            using var response = await ops.GetAsync("/api/v1/analytics/" + path, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);   // ops-admin reads too
        }
    }

    /// <summary>
    /// Spec player-auth A6 (economy-split PR 2, user 2026-12-06): the verifier's client-credentials token passes the realm's
    /// checks, but it was issued to a service client (azp rpg-verifier), so Analytics refuses it 403 1304 on every endpoint,
    /// the leaderboards any player may read included, and whatever roles it carries. The real Keycloak token is tested in the
    /// API suite (KeycloakAuthTests); this suite has no Keycloak.
    /// </summary>
    [Fact]
    public async Task AServiceClientsToken_IsRefusedEverywhere()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack,
            settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" }, kafkaTopics: false);
        using var service = factory.CreateClient();
        service.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
            TestTokens.Issue("rpg-verifier", [PlayerAuth.RunsInternalRole, PlayerAuth.OpsAdminRole], client: "rpg-verifier").AccessToken);
        foreach (var path in new[] { "characters", "live", "flags", "leaderboards/streak" })
        {
            using var response = await service.GetAsync("/api/v1/analytics/" + path, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("1304", await response.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task TheFlags_ListAFlaggedPlayer_ForOpsAdmin()
    {
        await using var factory = await AnalyticsFactory.CreateAsync(stack,
            settings: new Dictionary<string, string?> { ["Analytics:ConsumerEnabled"] = "false" }, kafkaTopics: false);
        await factory.MigrateAsync();
        var stream = new FactStream(DateTimeOffset.UtcNow.AddHours(-1));
        var player = Guid.NewGuid();
        stream.Start(player, ["warrior"]).Act(RunActionTypes.StartRun, 0).End(RunStatus.Abandoned);
        await factory.Projector.ProjectBatchAsync(stream.Facts.Select((f, i) => f.Message(i)).ToList(), Ct);

        var flags = await Client(factory, PlayerAuth.OpsAdminRole).GetReviewFlagsAsync(ct: Ct);
        Assert.Equal([new ReviewFlagRow(player, 1, 1, 0, 0)], flags.Rows);
    }
}
