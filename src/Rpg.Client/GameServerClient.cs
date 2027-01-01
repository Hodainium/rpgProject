using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Auth;
using Rpg.Contracts.Battle;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Inbox;
using Rpg.Contracts.Presence;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace Rpg.Client;

/// <summary>
/// Typed client for Rpg.GameServerApi. The caller owns the <see cref="HttpClient"/> and sets its
/// <see cref="HttpClient.BaseAddress"/> (with a trailing slash); routes here are relative.
/// <paramref name="accessToken"/>: the bearer token sent on every request (spec server-authority 3.2), also settable
/// later through <see cref="AccessToken"/> (a Keycloak access token, spec player-auth; see <c>Rpg.Client.Auth</c>).
/// <paramref name="compression"/>: how request bodies are compressed (spec upload-compression 3); default on.
/// </summary>
public sealed class GameServerClient(HttpClient http, string? accessToken = null, UploadCompression? compression = null)
{
    /// <summary>Sent as <c>Authorization: Bearer …</c> when set.</summary>
    public string? AccessToken { get; set; } = accessToken;

    /// <summary>Request body compression (spec upload-compression 2): Brotli for bodies of
    /// <see cref="UploadCompression.CompressAbove"/> bytes and up. Settable, so a dev tool can turn it off.</summary>
    public UploadCompression Compression { get; set; } = compression ?? new UploadCompression();

    /// <summary>GET /api/v1/auth/config (anonymous, spec player-auth A10): the realm and client the game signs in with.</summary>
    public Task<AuthConfigResponse> GetAuthConfigAsync(CancellationToken ct = default) =>
        RequiredAsync<AuthConfigResponse>(HttpMethod.Get, "api/v1/auth/config", null, ct);

    public Task<ServerInfoResponse> GetInfoAsync(CancellationToken ct = default) =>
        RequiredAsync<ServerInfoResponse>(HttpMethod.Get, "api/v1/info", null, ct);

    /// <summary>POST /api/v1/runs: starts a run (abandoning the active one) and returns floor 0's seed.</summary>
    public Task<RunStartResponse> StartRunAsync(RunStartRequest request, CancellationToken ct = default) =>
        RequiredAsync<RunStartResponse>(HttpMethod.Post, "api/v1/runs", JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/runs/{runId}/floors/{floor}: the stairs. Retrying the same floor returns the same seed.</summary>
    public Task<FloorSeedResponse> GetFloorSeedAsync(string runId, int floor, FloorSeedRequest? request = null,
        CancellationToken ct = default) =>
        RequiredAsync<FloorSeedResponse>(HttpMethod.Post, $"api/v1/runs/{Uri.EscapeDataString(runId)}/floors/{floor}",
            JsonContent.Create(request ?? new FloorSeedRequest(), options: RpgJson.Options), ct);

    /// <summary>GET /api/v1/runs/{runId}.</summary>
    public Task<RunSummaryResponse> GetRunAsync(string runId, CancellationToken ct = default) =>
        RequiredAsync<RunSummaryResponse>(HttpMethod.Get, $"api/v1/runs/{Uri.EscapeDataString(runId)}", null, ct);

    /// <summary>GET /api/v1/runs/current: the player's Active or Verifying run, or null (204) when there is none.</summary>
    public Task<RunSummaryResponse?> GetCurrentRunAsync(CancellationToken ct = default) =>
        SendAsync<RunSummaryResponse>(HttpMethod.Get, "api/v1/runs/current", null, ct, allowNoContent: true);

    /// <summary>POST /api/v1/runs/{runId}/actions: uploads 1–50 consecutive actions; a retried batch is a no-op.</summary>
    public Task<RunActionAck> SendActionsAsync(string runId, RunActionBatch batch, CancellationToken ct = default) =>
        RequiredAsync<RunActionAck>(HttpMethod.Post, $"api/v1/runs/{Uri.EscapeDataString(runId)}/actions",
            JsonContent.Create(batch, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/runs/{runId}/end: 202 Verifying for a win, 200 once the status is final.</summary>
    public Task<RunEndResponse> EndRunAsync(string runId, RunEndRequest request, CancellationToken ct = default) =>
        RequiredAsync<RunEndResponse>(HttpMethod.Post, $"api/v1/runs/{Uri.EscapeDataString(runId)}/end",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>GET /api/v1/runs/{runId}/resume: floor seeds, the latest checkpoint and the actions after it.</summary>
    public Task<RunResumeResponse> ResumeAsync(string runId, CancellationToken ct = default) =>
        RequiredAsync<RunResumeResponse>(HttpMethod.Get, $"api/v1/runs/{Uri.EscapeDataString(runId)}/resume", null, ct);

    /// <summary>GET /api/v1/runs/{runId}/battles/{seq}: the battle uploaded with that action.</summary>
    public Task<BattleSessionResponse> GetBattleAsync(string runId, int seq, CancellationToken ct = default) =>
        RequiredAsync<BattleSessionResponse>(HttpMethod.Get,
            $"api/v1/runs/{Uri.EscapeDataString(runId)}/battles/{seq}", null, ct);

    /// <summary>GET /api/v1/runs/{runId}/steps (Development only, spec run-verify 3.7): the run's verification steps.</summary>
    public Task<List<RunStepDto>> GetStepsAsync(string runId, CancellationToken ct = default) =>
        RequiredAsync<List<RunStepDto>>(HttpMethod.Get, $"api/v1/runs/{Uri.EscapeDataString(runId)}/steps", null, ct);

    /// <summary>GET /api/v1/runs/{runId}/floors/{floor} (spec run-verify 2.7): the verified read model of a floor.</summary>
    public Task<FloorDigestResponse> GetFloorDigestAsync(string runId, int floor, CancellationToken ct = default) =>
        RequiredAsync<FloorDigestResponse>(HttpMethod.Get,
            $"api/v1/runs/{Uri.EscapeDataString(runId)}/floors/{floor}", null, ct);

    /// <summary>GET /api/v1/wallet (spec settlement-outbox 2.4): the player's gems.</summary>
    public Task<WalletResponse> GetWalletAsync(CancellationToken ct = default) =>
        RequiredAsync<WalletResponse>(HttpMethod.Get, "api/v1/wallet", null, ct);

    /// <summary>GET /api/v1/wallet/ledger (spec read-optimization RS16): the player's newest ledger rows, for the dev console.</summary>
    public Task<WalletLedgerResponse> GetWalletLedgerAsync(CancellationToken ct = default) =>
        RequiredAsync<WalletLedgerResponse>(HttpMethod.Get, "api/v1/wallet/ledger", null, ct);

    /// <summary>PUT /api/v1/admin/reward-rules (economy-admin, spec economy-rewards 3.6): a new version of one rule.</summary>
    public Task<RewardRuleResponse> PutRewardRuleAsync(RewardRuleRequest request, CancellationToken ct = default) =>
        RequiredAsync<RewardRuleResponse>(HttpMethod.Put, "api/v1/admin/reward-rules",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/admin/gems/grant (economy-admin, Development servers only; spec economy-split PR 4b): gems for a test.</summary>
    public Task<AdminGemGrantResponse> GrantGemsAsync(AdminGemGrantRequest request, CancellationToken ct = default) =>
        RequiredAsync<AdminGemGrantResponse>(HttpMethod.Post, "api/v1/admin/gems/grant",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>GET /api/v1/admin/reward-rules (economy-admin): the latest version per source.</summary>
    public Task<RewardRuleListResponse> ListRewardRulesAsync(CancellationToken ct = default) =>
        RequiredAsync<RewardRuleListResponse>(HttpMethod.Get, "api/v1/admin/reward-rules", null, ct);

    /// <summary>POST /api/v1/admin/reward-cycles/reset (economy-admin, spec economy-challenges 3.6): the next clear pays the ladder again.</summary>
    public Task<RewardCycleResetResponse> ResetRewardCycleAsync(RewardCycleResetRequest request, CancellationToken ct = default) =>
        RequiredAsync<RewardCycleResetResponse>(HttpMethod.Post, "api/v1/admin/reward-cycles/reset",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    // ---- Cards (spec card-collection) ----------------------------------------------------------------------------

    /// <summary>GET /api/v1/cards/catalog: every card with the rates in force.</summary>
    public Task<CatalogResponse> GetCardCatalogAsync(CancellationToken ct = default) =>
        RequiredAsync<CatalogResponse>(HttpMethod.Get, "api/v1/cards/catalog", null, ct);

    /// <summary>GET /api/v1/packs: the packs on sale with their odds, pity rules and card lists.</summary>
    public Task<PackListResponse> GetPacksAsync(CancellationToken ct = default) =>
        RequiredAsync<PackListResponse>(HttpMethod.Get, "api/v1/packs", null, ct);

    /// <summary>GET /api/v1/packs/unopened (spec read-optimization RS20): how many packs the player can open, for the main menu.</summary>
    public Task<UnopenedPacksResponse> GetUnopenedPacksAsync(CancellationToken ct = default) =>
        RequiredAsync<UnopenedPacksResponse>(HttpMethod.Get, "api/v1/packs/unopened", null, ct);

    /// <summary>GET /api/v1/cards/collection: the account's cards (core cards implied), gems, dust and pity counters.</summary>
    public Task<CollectionResponse> GetCollectionAsync(CancellationToken ct = default) =>
        RequiredAsync<CollectionResponse>(HttpMethod.Get, "api/v1/cards/collection", null, ct);

    /// <summary>
    /// POST /api/v1/account/session (spec account-session 2.1): the account login. Returns the player's new session number,
    /// which every account action carries, and the collection read as the session started.
    /// </summary>
    public Task<AccountSessionResponse> StartAccountSessionAsync(CancellationToken ct = default) =>
        RequiredAsync<AccountSessionResponse>(HttpMethod.Post, "api/v1/account/session", null, ct);

    /// <summary>
    /// POST /api/v1/packs/{packId}/open: spends one owned pack (409 1411 when there is none). Retrying with the same key returns
    /// the same cards. The request carries the account session and version (409 1412 / 1413, spec account-session).
    /// </summary>
    public Task<PackOpenResponse> OpenPackAsync(string packId, AccountActionRequest request, CancellationToken ct = default) =>
        RequiredAsync<PackOpenResponse>(HttpMethod.Post, $"api/v1/packs/{Uri.EscapeDataString(packId)}/open",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>
    /// POST /api/v1/packs/refunds (spec pack-shop 2.5): the Open packs page's call when it opens. Pays back unopened packs of a
    /// type retired with a refund and returns what it paid.
    /// </summary>
    public Task<PackRefundsResponse> RefundPacksAsync(PackRefundsRequest request, CancellationToken ct = default) =>
        RequiredAsync<PackRefundsResponse>(HttpMethod.Post, "api/v1/packs/refunds",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>
    /// POST /api/v1/packs/{packId}/buy (spec pack-shop 2.1): spends gems for 1..10 unopened packs. Retrying with the same key
    /// returns the stored response and buys once.
    /// </summary>
    public Task<PackBuyResponse> BuyPackAsync(string packId, PackBuyRequest request, CancellationToken ct = default) =>
        RequiredAsync<PackBuyResponse>(HttpMethod.Post, $"api/v1/packs/{Uri.EscapeDataString(packId)}/buy",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/cards/{cardId}/dust: removes the card for dust, a card the current run uses too (spec remove-run-lock).</summary>
    public Task<DustResponse> DustCardAsync(string cardId, AccountActionRequest request, CancellationToken ct = default) =>
        RequiredAsync<DustResponse>(HttpMethod.Post, $"api/v1/cards/{Uri.EscapeDataString(cardId)}/dust",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/cards/{cardId}/craft: spends dust on a card the account does not own.</summary>
    public Task<CraftResponse> CraftCardAsync(string cardId, AccountActionRequest request, CancellationToken ct = default) =>
        RequiredAsync<CraftResponse>(HttpMethod.Post, $"api/v1/cards/{Uri.EscapeDataString(cardId)}/craft",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>
    /// POST /api/v1/runs/{runId}/abandon: cancels the Active run (204); 409 1410 while it is being verified; 409 1412 from an older
    /// account session (spec account-session).
    /// </summary>
    public Task AbandonRunAsync(string runId, RunAbandonRequest request, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Post, $"api/v1/runs/{Uri.EscapeDataString(runId)}/abandon",
            JsonContent.Create(request, options: RpgJson.Options), ct, allowNoContent: true);

    /// <summary>PUT /api/v1/admin/pack-types (economy-admin): a new version of one pack type.</summary>
    public Task<PackTypeResponse> PutPackTypeAsync(PackTypeRequest request, CancellationToken ct = default) =>
        RequiredAsync<PackTypeResponse>(HttpMethod.Put, "api/v1/admin/pack-types",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>GET /api/v1/admin/pack-types (economy-admin): the latest version of every pack type.</summary>
    public Task<PackTypeListResponse> ListPackTypesAsync(CancellationToken ct = default) =>
        RequiredAsync<PackTypeListResponse>(HttpMethod.Get, "api/v1/admin/pack-types", null, ct);

    /// <summary>PUT /api/v1/admin/card-rates (economy-admin): a new version of one rarity's dust value and craft cost.</summary>
    public Task<CardRateResponse> PutCardRateAsync(CardRateRequest request, CancellationToken ct = default) =>
        RequiredAsync<CardRateResponse>(HttpMethod.Put, "api/v1/admin/card-rates",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>GET /api/v1/admin/card-rates (economy-admin): the latest version of every rarity's rates.</summary>
    public Task<CardRateListResponse> ListCardRatesAsync(CancellationToken ct = default) =>
        RequiredAsync<CardRateListResponse>(HttpMethod.Get, "api/v1/admin/card-rates", null, ct);

    // ---- Inbox (spec player-inbox, slice 4e) -------------------------------------------------------------------------

    /// <summary>GET /api/v1/inbox/summary: how many mails and prompts wait, and the inbox's version (503 1501: Inbox down).</summary>
    public Task<InboxSummaryResponse> GetInboxSummaryAsync(CancellationToken ct = default) =>
        RequiredAsync<InboxSummaryResponse>(HttpMethod.Get, "api/v1/inbox/summary", null, ct);

    /// <summary>GET /api/v1/inbox/prompts: the waiting prompts, oldest first, at most 100.</summary>
    public Task<InboxPromptsResponse> GetInboxPromptsAsync(CancellationToken ct = default) =>
        RequiredAsync<InboxPromptsResponse>(HttpMethod.Get, "api/v1/inbox/prompts", null, ct);

    /// <summary>GET /api/v1/inbox/mail?limit=&amp;before=: a page of mail, newest first (the next page: its <c>NextBefore</c>).</summary>
    public Task<InboxMailResponse> GetInboxMailAsync(int limit = 100, long? before = null, CancellationToken ct = default) =>
        RequiredAsync<InboxMailResponse>(HttpMethod.Get,
            before is { } cursor ? $"api/v1/inbox/mail?limit={limit}&before={cursor}" : $"api/v1/inbox/mail?limit={limit}", null, ct);

    /// <summary>POST /api/v1/inbox/prompts/ack (204): the prompts, at the versions shown, wait no longer.</summary>
    public Task AckInboxPromptsAsync(InboxAckRequest request, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Post, "api/v1/inbox/prompts/ack", JsonContent.Create(request, options: RpgJson.Options), ct,
            allowNoContent: true);

    /// <summary>POST /api/v1/inbox/mail/read (204).</summary>
    public Task MarkMailReadAsync(InboxIdsRequest request, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Post, "api/v1/inbox/mail/read", JsonContent.Create(request, options: RpgJson.Options), ct,
            allowNoContent: true);

    /// <summary>POST /api/v1/inbox/mail/delete (204): read and claimed mail only.</summary>
    public Task DeleteMailAsync(InboxDeleteRequest request, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Post, "api/v1/inbox/mail/delete", JsonContent.Create(request, options: RpgJson.Options), ct,
            allowNoContent: true);

    /// <summary>
    /// POST /api/v1/economy/gifts/claim (Economy, an account action): pays the caller's unclaimed gifts. Retrying with the same key
    /// returns the stored answer and pays once; 409 1704 while claims are paused, 409 1412 from an older session.
    /// </summary>
    public Task<GiftClaimResponse> ClaimGiftsAsync(GiftClaimRequest request, CancellationToken ct = default) =>
        RequiredAsync<GiftClaimResponse>(HttpMethod.Post, "api/v1/economy/gifts/claim",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/admin/inbox/mail (ops-admin): text-only mail to 1..100 players.</summary>
    public Task<InboxSendResponse> SendInboxMailAsync(InboxMailSendRequest request, CancellationToken ct = default) =>
        RequiredAsync<InboxSendResponse>(HttpMethod.Post, "api/v1/admin/inbox/mail",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/admin/economy/gifts (economy-admin): gems held for 1..100 players until they claim them.</summary>
    public Task<GiftSendResponse> SendGiftAsync(GiftSendRequest request, CancellationToken ct = default) =>
        RequiredAsync<GiftSendResponse>(HttpMethod.Post, "api/v1/admin/economy/gifts",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>POST /api/v1/presence: the heartbeat (204).</summary>
    public Task HeartbeatAsync(PresenceRequest request, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Post, "api/v1/presence", JsonContent.Create(request, options: RpgJson.Options), ct,
            allowNoContent: true);

    // ---- challenges (spec challenges 3.7, slice 4j; through the API's ChallengesProxy) ---------------------------------

    /// <summary>GET /api/v1/challenges: this week's set and party, and every challenge with the player's progress.</summary>
    public Task<ChallengesResponse> GetChallengesAsync(CancellationToken ct = default) =>
        RequiredAsync<ChallengesResponse>(HttpMethod.Get, "api/v1/challenges", null, ct);

    /// <summary>PUT /api/v1/admin/challenges/catalog (economy-admin): a new catalog version, in force from now.</summary>
    public Task<ChallengeCatalogResponse> PutChallengeCatalogAsync(ChallengeCatalogRequest request, CancellationToken ct = default) =>
        RequiredAsync<ChallengeCatalogResponse>(HttpMethod.Put, "api/v1/admin/challenges/catalog",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>PUT /api/v1/admin/challenges/rewards/{ruleId} (economy-admin): a new version of a reward rule (0 retires it).</summary>
    public Task<ChallengeRewardRuleResponse> PutChallengeRewardRuleAsync(string ruleId, ChallengeRewardRuleRequest request,
        CancellationToken ct = default) =>
        RequiredAsync<ChallengeRewardRuleResponse>(HttpMethod.Put, $"api/v1/admin/challenges/rewards/{Uri.EscapeDataString(ruleId)}",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>PUT /api/v1/admin/challenges/weeks/{weekKey} (economy-admin): pins a week's set; answers the set now pinned.</summary>
    public Task<ChallengeWeekRequest> PinChallengeWeekAsync(string weekKey, ChallengeWeekRequest request, CancellationToken ct = default) =>
        RequiredAsync<ChallengeWeekRequest>(HttpMethod.Put, $"api/v1/admin/challenges/weeks/{Uri.EscapeDataString(weekKey)}",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>DELETE /api/v1/admin/challenges/weeks/{weekKey} (economy-admin, 204): the week is drawn again.</summary>
    public Task UnpinChallengeWeekAsync(string weekKey, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Delete, $"api/v1/admin/challenges/weeks/{Uri.EscapeDataString(weekKey)}", null, ct,
            allowNoContent: true);

    /// <summary>
    /// PUT /api/v1/admin/challenges/days/{dayKey} (economy-admin): pins a day's set (spec daily-challenges DC5); answers the set now
    /// pinned.
    /// </summary>
    public Task<ChallengeDayRequest> PinChallengeDayAsync(string dayKey, ChallengeDayRequest request, CancellationToken ct = default) =>
        RequiredAsync<ChallengeDayRequest>(HttpMethod.Put, $"api/v1/admin/challenges/days/{Uri.EscapeDataString(dayKey)}",
            JsonContent.Create(request, options: RpgJson.Options), ct);

    /// <summary>DELETE /api/v1/admin/challenges/days/{dayKey} (economy-admin, 204): the day is drawn again.</summary>
    public Task UnpinChallengeDayAsync(string dayKey, CancellationToken ct = default) =>
        SendAsync<object>(HttpMethod.Delete, $"api/v1/admin/challenges/days/{Uri.EscapeDataString(dayKey)}", null, ct,
            allowNoContent: true);

    private async Task<T> RequiredAsync<T>(HttpMethod method, string route, HttpContent? content, CancellationToken ct)
        where T : class =>
        (await SendAsync<T>(method, route, content, ct).ConfigureAwait(false))!;  // null only with allowNoContent

    private async Task<T?> SendAsync<T>(HttpMethod method, string route, HttpContent? content, CancellationToken ct,
        bool allowNoContent = false) where T : class
    {
        using var request = new HttpRequestMessage(method, route)
        {
            // Off the caller's thread (Godot calls in on its main thread): serializing and compressing a large batch is real work.
            Content = content is null ? null : await Task.Run(() => EncodeAsync(content, ct)).ConfigureAwait(false),
        };
        if (AccessToken is { Length: > 0 } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        if (allowNoContent && response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        return await response.Content.ReadFromJsonAsync<T>(RpgJson.Options, ct).ConfigureAwait(false)
               ?? throw new GameServerApiException(response.StatusCode, null, $"{route} returned an empty body.");
    }

    /// <summary>
    /// Spec upload-compression 2.2: a body of <see cref="UploadCompression.CompressAbove"/> bytes and up goes as Brotli
    /// (<c>CompressionLevel.Optimal</c>) with <c>Content-Encoding: br</c>; a smaller one, or any with compression off, goes
    /// plain. Either way the body is buffered, so it has a <c>Content-Length</c>. The content headers (the JSON content type)
    /// are kept.
    /// </summary>
    private async Task<HttpContent> EncodeAsync(HttpContent content, CancellationToken ct)
    {
        var options = Compression;
        byte[] body;
        try
        {
            body = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            content.Dispose();
            throw;
        }

        if (!options.Enabled || body.Length < options.CompressAbove)
        {
            return content;  // ReadAsByteArrayAsync buffered it: it is sent from the buffer with its length
        }

        byte[] compressed;
        try
        {
            using var packed = new MemoryStream(body.Length / 8 + 64);
            using (var brotli = new BrotliStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            {
                brotli.Write(body);
            }

            compressed = packed.ToArray();
        }
        catch
        {
            content.Dispose();
            throw;
        }

        var encoded = new ByteArrayContent(compressed);
        foreach (var header in content.Headers)
        {
            if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                encoded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        encoded.Headers.ContentEncoding.Add("br");
        content.Dispose();
        return encoded;
    }

    /// <summary>Throws <see cref="GameServerApiException"/> with the ProblemDetails of a failed response (also used by <see cref="AnalyticsClient"/>).</summary>
    internal static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        ApiProblem? problem = null;
        if (response.Content.Headers.ContentType?.MediaType == "application/problem+json")
        {
            problem = await response.Content.ReadFromJsonAsync<ApiProblem>(RpgJson.Options, ct).ConfigureAwait(false);
        }

        var retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => (TimeSpan?)null,
        };
        throw new GameServerApiException(response.StatusCode, problem,
            $"{(int)response.StatusCode} {problem?.Title ?? response.ReasonPhrase} for {response.RequestMessage?.RequestUri}",
            retryAfter);
    }
}

/// <summary>
/// Spec upload-compression 3: request body compression. <see cref="Enabled"/> on by default; bodies smaller than
/// <see cref="CompressAbove"/> bytes go plain (a few hundred bytes gain nothing).
/// </summary>
public sealed record UploadCompression(bool Enabled = true, int CompressAbove = 1024);
