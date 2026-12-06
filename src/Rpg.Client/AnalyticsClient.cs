using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Rpg.Contracts.Analytics;
using Rpg.Contracts.Serialization;

namespace Rpg.Client;

/// <summary>
/// Typed client for Rpg.Analytics' read API (spec game-analytics 3.6), for tools, tests and the dashboard's typed calls. The
/// caller owns the <see cref="HttpClient"/> and sets its <see cref="HttpClient.BaseAddress"/> (with a trailing slash); the
/// bearer token is sent per request, as <see cref="GameServerClient"/> does. A refused call throws
/// <see cref="GameServerApiException"/> with the ProblemDetails.
/// </summary>
public sealed class AnalyticsClient(HttpClient http, string? accessToken = null)
{
    public string? AccessToken { get; set; } = accessToken;

    public Task<AnalyticsPage<CharacterStat>> GetCharactersAsync(bool? verified = null, DateOnly? from = null, DateOnly? to = null,
        int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<CharacterStat>>(Area(AnalyticsAreas.Characters, verified, from, to, limit), ct);

    public Task<AnalyticsPage<PartyStat>> GetPartiesAsync(bool? verified = null, DateOnly? from = null, DateOnly? to = null,
        int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<PartyStat>>(Area(AnalyticsAreas.Parties, verified, from, to, limit), ct);

    public Task<AnalyticsPage<MoveStat>> GetMovesAsync(bool? verified = null, DateOnly? from = null, DateOnly? to = null,
        int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<MoveStat>>(Area(AnalyticsAreas.Moves, verified, from, to, limit), ct);

    public Task<AnalyticsPage<ItemStat>> GetItemsAsync(bool? verified = null, DateOnly? from = null, DateOnly? to = null,
        int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<ItemStat>>(Area(AnalyticsAreas.Items, verified, from, to, limit), ct);

    public Task<AnalyticsPage<EventDecisionStat>> GetEventsAsync(bool? verified = null, DateOnly? from = null,
        DateOnly? to = null, int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<EventDecisionStat>>(Area(AnalyticsAreas.Events, verified, from, to, limit), ct);

    public Task<AnalyticsPage<RunDepthStat>> GetRunsAsync(bool? verified = null, DateOnly? from = null, DateOnly? to = null,
        int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<RunDepthStat>>(Area(AnalyticsAreas.Runs, verified, from, to, limit), ct);

    public Task<AnalyticsPage<EncounterStat>> GetEncountersAsync(bool? verified = null, DateOnly? from = null,
        DateOnly? to = null, int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<EncounterStat>>(Area(AnalyticsAreas.Encounters, verified, from, to, limit), ct);

    /// <summary>GET /api/v1/analytics/live: the hourly tiles of the last <paramref name="hours"/> (1-48, default 24).</summary>
    public Task<LiveTilesResponse> GetLiveAsync(int? hours = null, bool? verified = null, CancellationToken ct = default) =>
        GetAsync<LiveTilesResponse>(Query("api/v1/analytics/live", ("hours", hours?.ToString(CultureInfo.InvariantCulture)),
            ("verified", Bool(verified))), ct);

    /// <summary>
    /// GET /api/v1/analytics/leaderboards/{board} (any signed-in player, G17): <paramref name="board"/> is one of
    /// <see cref="LeaderboardBoards.All"/>; <paramref name="scope"/> is <c>all</c> (the default) or a character id.
    /// </summary>
    public Task<LeaderboardResponse> GetLeaderboardAsync(string board, string? scope = null, int? limit = null,
        CancellationToken ct = default) =>
        GetAsync<LeaderboardResponse>(Query($"api/v1/analytics/leaderboards/{Uri.EscapeDataString(board)}", ("scope", scope),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture))), ct);

    /// <summary>GET /api/v1/analytics/flags (ops-admin): the review flags (G16).</summary>
    public Task<AnalyticsPage<ReviewFlagRow>> GetReviewFlagsAsync(int? limit = null, CancellationToken ct = default) =>
        GetAsync<AnalyticsPage<ReviewFlagRow>>(Query("api/v1/analytics/flags",
            ("limit", limit?.ToString(CultureInfo.InvariantCulture))), ct);

    /// <summary>POST /api/v1/analytics/admin/redrive (ops-admin): projects parked events again (one, or all).</summary>
    public async Task<RedriveResponse> RedriveAsync(Guid? eventId = null, CancellationToken ct = default)
    {
        using var request = Request(HttpMethod.Post, "api/v1/analytics/admin/redrive");
        request.Content = JsonContent.Create(new RedriveRequest(eventId), options: RpgJson.Options);
        return await SendAsync<RedriveResponse>(request, ct).ConfigureAwait(false);
    }

    private static string Area(string area, bool? verified, DateOnly? from, DateOnly? to, int? limit) =>
        Query($"api/v1/analytics/{area}", ("verified", Bool(verified)),
            ("from", from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("to", to?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture)));

    private static string? Bool(bool? value) => value switch { true => "true", false => "false", null => null };

    private static string Query(string route, params (string Name, string? Value)[] parameters)
    {
        var set = parameters.Where(p => p.Value is not null).Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}").ToList();
        return set.Count == 0 ? route : route + "?" + string.Join('&', set);
    }

    private async Task<T> GetAsync<T>(string route, CancellationToken ct) where T : class
    {
        using var request = Request(HttpMethod.Get, route);
        return await SendAsync<T>(request, ct).ConfigureAwait(false);
    }

    private HttpRequestMessage Request(HttpMethod method, string route)
    {
        var request = new HttpRequestMessage(method, route);
        if (AccessToken is { Length: > 0 } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken ct) where T : class
    {
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        await GameServerClient.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<T>(RpgJson.Options, ct).ConfigureAwait(false)
               ?? throw new GameServerApiException(response.StatusCode, null, $"{request.RequestUri} returned an empty body.");
    }
}
