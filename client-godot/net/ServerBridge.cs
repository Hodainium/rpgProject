using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using Rpg.Client;
using Rpg.Client.Auth;
#if DEBUG
using Rpg.Client.Testing;
#endif
using Rpg.Contracts.Auth;
using Rpg.Contracts.Cards;
using Rpg.Contracts.Challenges;
using Rpg.Contracts.Economy;
using Rpg.Contracts.Inbox;
using Rpg.Contracts.Presence;
using Rpg.Contracts.Runs;
using Rpg.Contracts.Serialization;

namespace rpgDemo.Net;

/// <summary>
/// The one adapter between GDScript and the server (spec server-authority 3.7, client-godot CLAUDE.md section 1).
/// Wraps <see cref="GameServerClient"/>; every method takes and returns whole Rpg.Contracts records as JSON strings,
/// returns a request id at once, and completes later through the <c>Completed</c> signal on the main thread.
/// No game logic, no retries (ServerLink decides those).
/// <para>Completed(requestId, ok, json): ok → the response record's JSON ("null" for a 204); not ok →
/// <c>{"status": int (0 = no response), "errorCode": int|null, "title": string, "detail": string,
/// "retryAfterSeconds": number|null, "expectedSeq": int|null (1102), "lastSeq": int|null (1103, 1106),
/// "epoch": int|null, "rollbackSeq": int|null, "reason": string|null (1108, spec run-verify 2.4), "runId": string|null,
/// "runStatus": string|null (1403, spec card-collection 2.3)}</c>. A sign-in failure (spec player-auth) sets
/// <c>title</c> "AuthFailure" and <c>reason</c> to the <see cref="AuthFailure"/> name: SignInExpired (status 401),
/// IdentityUnreachable and StoreBusy (status 0: no answer), Cancelled, TimedOut, Rejected (status 400).</para>
/// </summary>
public partial class ServerBridge : Node
{
    [Signal]
    public delegate void CompletedEventHandler(long requestId, bool ok, string json);

    private GameServerClient? _client;
    private long _nextRequest;
    // Spec player-auth 3.6: the identity provider's side. The refresh token lives only in C# (TokenStore); GDScript sees the
    // access token's expiry and the username, never a token.
    private readonly System.Net.Http.HttpClient _identityHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private AuthConfigResponse? _authConfig;
    private OidcClient? _oidc;
    private TokenStore? _store;
    private PendingSignIn? _pending;
    private bool _signInCancelled;
    private bool _completing;
#if DEBUG
    private TestAccounts? _testAccounts;
#endif

    /// <summary>Points the bridge at a server, with no token yet (<see cref="SetToken"/>).</summary>
    public void Configure(string baseUrl, double timeoutSeconds)
    {
        var http = new System.Net.Http.HttpClient
        {
            BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/"),
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
        };
        _client = new GameServerClient(http);
    }

    /// <summary>The bearer token sent from now on ("" for none).</summary>
    public void SetToken(string accessToken)
    {
        if (_client is not null)
        {
            _client.AccessToken = accessToken.Length > 0 ? accessToken : null;
        }
    }

    // ---- Sign-in (spec player-auth 2.1-2.5, 3.6). Every call is async: the token store's waits (up to 15 s for its lock,
    // 10 s for a refresh) never block the main thread. A signed-in call sets the bearer token itself, after the store. --------

    /// <summary>Opens the token file store (an <see cref="OpenTokenStoreRequest"/>: the globalized user://, keyed by the machine id).</summary>
    public void OpenTokenStore(string requestJson)
    {
        var request = Parse<OpenTokenStoreRequest>(requestJson);
        _store?.Dispose();
        _store = new TokenStore(request.Directory, request.MachineId);
        _store.Warning += message => GD.PushWarning("[auth] " + message);
    }

    /// <summary>GET /api/v1/auth/config; completes with an AuthConfigResponse (and remembers it for the calls below).</summary>
    public long GetAuthConfig() => Start(async client =>
    {
        var config = await client.GetAuthConfigAsync();
        if (_authConfig?.Issuer != config.Issuer || _authConfig?.ClientId != config.ClientId)
        {
            _oidc = null;
#if DEBUG
            _testAccounts = null;
#endif
        }

        _authConfig = config;
        return config;
    });

    /// <summary>Starts a browser sign-in; completes with <c>{"authorizeUrl": string}</c> to open.</summary>
    public long BeginSignIn() => Start(async _ =>
    {
        Store();   // before the browser round trip: a sign-in with nowhere to keep its token would be lost
        _signInCancelled = false;
        var oidc = await OidcAsync();
        if (_signInCancelled)
        {
            // Cancel pressed while the realm was being looked up (review fix 2026-12-05): no listener, no browser.
            throw new AuthException(AuthFailure.Cancelled, "The sign-in was cancelled.");
        }

        if (_pending is { } previous)
        {
            previous.Cancel();
            previous.Dispose();   // its CompleteSignIn (if any) ends Cancelled
        }

        _pending = NativeSignIn.Begin(oidc, RequireConfig().Scopes);
        return new AuthorizeStart(_pending.AuthorizeUrl);
    });

    /// <summary>Waits for the browser to come back (5 min), stores the refresh token, sets the bearer token; completes with a
    /// <see cref="SignedInSession"/>. A <see cref="CompleteSignInRequest"/> naming the run's account refuses any other account
    /// (WrongAccount): its token is revoked (best effort), never stored or used.</summary>
    public long CompleteSignIn(string requestJson) => Start(async _ =>
    {
        var request = Parse<CompleteSignInRequest>(requestJson);
        var pending = _pending ?? throw new AuthException(AuthFailure.Cancelled, "No sign-in was started (or it was cancelled).");
        _completing = true;
        try
        {
            var tokens = await pending.CompleteAsync();
            if (_signInCancelled)   // Cancel came after the browser's answer was exchanged (review fix 2026-12-05)
            {
                await RevokeRefusedAsync(tokens);
                throw new AuthException(AuthFailure.Cancelled, "Sign-in cancelled.");
            }

            if (request.ExpectedSubject is { Length: > 0 } expected && tokens.Subject != expected)
            {
                await RevokeRefusedAsync(tokens);
                throw new AuthException(AuthFailure.WrongAccount, "This run belongs to another account.");
            }

            await Store().SaveAsync(new StoredToken(tokens.RefreshToken, tokens.Subject, tokens.Username, RequireConfig().Issuer));
            return SignedIn(tokens);
        }
        finally
        {
            _completing = false;
            pending.Dispose();
            if (ReferenceEquals(_pending, pending))
            {
                _pending = null;
            }
        }
    });

    /// <summary>A sign-in the game refuses (cancelled, or another account than the run's): its token is revoked, best effort,
    /// and never stored or used.</summary>
    private async Task RevokeRefusedAsync(TokenSet tokens)
    {
        try
        {
            await (await OidcAsync()).RevokeAsync(tokens.RefreshToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            GD.PushWarning("[auth] could not revoke a refused sign-in's token: " + e.Message);
        }
    }

    /// <summary>The player pressed Cancel on the waiting screen.</summary>
    public void CancelSignIn()
    {
        _signInCancelled = true;   // a BeginSignIn still looking up the realm stops before it listens
        if (_pending is { } pending)
        {
            pending.Cancel();
            if (!_completing)
            {
                pending.Dispose();   // nobody waits on it: close its loopback listener now
            }
        }

        _pending = null;
    }

    /// <summary>The quit path (review fix 2026-12-05): a refresh token kept in memory after a busy save is written before the
    /// game exits, waiting at most 3 s for the file's lock. Run off Godot's thread so the wait cannot deadlock on it.</summary>
    public override void _ExitTree()
    {
        if (_store is not { } store)
        {
            return;
        }

        try
        {
            if (!Task.Run(() => store.FlushAsync()).Wait(TimeSpan.FromSeconds(3)))
            {
                GD.PushWarning("[auth] the sign-in could not be saved before quitting (the token file stayed busy)");
            }
        }
        catch (AggregateException e)
        {
            GD.PushWarning("[auth] the sign-in could not be saved before quitting: " + e.InnerException?.Message);
        }
    }

    /// <summary>Who the stored sign-in belongs to; completes with <c>{"subject", "username"}</c> or "null" (none, or a file that
    /// does not decrypt).</summary>
    public long LoadStoredAccount() => Start(async _ =>
        await Store().LoadAsync() is { } stored ? new StoredAccount(stored.Subject, stored.Username) : null);

    /// <summary>Refreshes the stored sign-in under the token file's lock and sets the bearer token; completes like
    /// <see cref="CompleteSignIn"/>. A refresh already in flight is shared.</summary>
    public long Refresh() => Start(async _ =>
    {
        // The token goes back only to the issuer that gave it: a server naming another realm gets the sign-in screen, not the
        // token (security review 2026-12-05). The file is untouched until the player signs in there (one sign-in per install).
        if (await Store().LoadAsync() is { } stored && stored.Issuer != RequireConfig().Issuer)
        {
            throw new AuthException(AuthFailure.SignInExpired, "The stored sign-in belongs to another realm.");
        }

        var oidc = await OidcAsync();
        return SignedIn(await Store().RefreshUnderLockAsync(oidc.RefreshAsync));
    });

    /// <summary>Sign out (spec player-auth 2.4): drop the bearer token, read the token, clear the store, then revoke it (best
    /// effort, 10 s). Clearing first (review fix 2026-12-05): a sign-out that can't delete the file fails before anything is
    /// revoked, so the player stays signed in with a working token. Completes with "true".</summary>
    public long SignOut() => Start(async _ =>
    {
        SetToken("");   // first: whatever the store does below, this game stops calling as that player
        var stored = await Store().LoadAsync();
        await Store().ClearAsync();
        if (stored is not null && _authConfig is not null && stored.Issuer == _authConfig.Issuer)
        {
            try
            {
                await (await OidcAsync()).RevokeAsync(stored.RefreshToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Unreachable or a broken discovery answer: the token then dies at its idle expiry (spec player-auth F7).
                GD.PushWarning("[auth] the sign-out could not revoke the token: " + e.Message);
            }
        }

        return true;
    });

    /// <summary>Writes a sign-in kept in memory after a failed save (on quit). Completes with "true".</summary>
    public long FlushTokenStore() => Start(async _ =>
    {
        if (_store is not null)
        {
            await _store.FlushAsync();
        }

        return true;
    });

#if DEBUG
    /// <summary>
    /// Debug builds only (spec player-auth A6): signs in the test realm's account of a <see cref="TestAccountRequest"/> (created
    /// if missing, with exactly its realm roles) and sets the bearer token; nothing is stored. Completes like
    /// <see cref="CompleteSignIn"/>.
    /// </summary>
    public long SignInTestAccount(string requestJson) => Start(async _ =>
    {
        var request = Parse<TestAccountRequest>(requestJson);
        _testAccounts ??= new TestAccounts(_identityHttp, RequireConfig().Issuer);
        return SignedIn(await _testAccounts.SignInAsync(request.Name, request.Roles));
    });
#endif

    /// <summary>POST /api/v1/runs with a RunStartRequest; completes with a RunStartResponse.</summary>
    public long StartRun(string requestJson) =>
        Start(client => client.StartRunAsync(Parse<RunStartRequest>(requestJson)));

    /// <summary>POST /api/v1/runs/{runId}/floors/{floor} with a FloorSeedRequest; completes with a FloorSeedResponse.</summary>
    public long GetFloorSeed(string runId, int floor, string requestJson) =>
        Start(client => client.GetFloorSeedAsync(runId, floor, Parse<FloorSeedRequest>(requestJson)));

    /// <summary>GET /api/v1/runs/{runId}; completes with a RunSummaryResponse.</summary>
    public long GetRun(string runId) => Start(client => client.GetRunAsync(runId));

    /// <summary>GET /api/v1/runs/current; completes with a RunSummaryResponse or "null" (no active run).</summary>
    public long GetCurrentRun() => Start(client => client.GetCurrentRunAsync());

    /// <summary>POST /api/v1/runs/{runId}/actions with a RunActionBatch; completes with a RunActionAck.</summary>
    public long SendActions(string runId, string batchJson) =>
        Start(client => client.SendActionsAsync(runId, Parse<RunActionBatch>(batchJson)));

    /// <summary>POST /api/v1/runs/{runId}/end with a RunEndRequest; completes with a RunEndResponse.</summary>
    public long EndRun(string runId, string requestJson) =>
        Start(client => client.EndRunAsync(runId, Parse<RunEndRequest>(requestJson)));

    /// <summary>GET /api/v1/runs/{runId}/resume; completes with a RunResumeResponse.</summary>
    public long Resume(string runId) => Start(client => client.ResumeAsync(runId));

    /// <summary>GET /api/v1/runs/{runId}/battles/{seq}; completes with a BattleSessionResponse.</summary>
    public long GetBattle(string runId, int seq) => Start(client => client.GetBattleAsync(runId, seq));

    /// <summary>GET /api/v1/runs/{runId}/steps (Development servers only); completes with a list of RunStepDto.</summary>
    public long GetSteps(string runId) => Start(client => client.GetStepsAsync(runId));

    /// <summary>GET /api/v1/runs/{runId}/floors/{floor}; completes with a FloorDigestResponse.</summary>
    public long GetFloorDigest(string runId, int floor) => Start(client => client.GetFloorDigestAsync(runId, floor));

    /// <summary>GET /api/v1/wallet; completes with a WalletResponse.</summary>
    public long GetWallet() => Start(client => client.GetWalletAsync());

    // ---- Cards (spec card-collection): the account lives on the server; these are the player's calls. -------------------

    /// <summary>GET /api/v1/cards/catalog; completes with a CatalogResponse.</summary>
    public long GetCardCatalog() => Start(client => client.GetCardCatalogAsync());

    /// <summary>GET /api/v1/packs; completes with a PackListResponse.</summary>
    public long GetPacks() => Start(client => client.GetPacksAsync());

    /// <summary>GET /api/v1/packs/unopened (spec read-optimization RS20); completes with an UnopenedPacksResponse.</summary>
    public long GetUnopenedPacks() => Start(client => client.GetUnopenedPacksAsync());

    /// <summary>GET /api/v1/cards/collection; completes with a CollectionResponse.</summary>
    public long GetCollection() => Start(client => client.GetCollectionAsync());

    /// <summary>
    /// POST /api/v1/packs/{packId}/open with an AccountActionRequest; completes with a PackOpenResponse. Spends one owned pack
    /// (spec pack-shop; 409 1411 when none is owned).
    /// </summary>
    public long OpenPack(string packId, string requestJson) =>
        Start(client => client.OpenPackAsync(packId, Parse<AccountActionRequest>(requestJson)));

    /// <summary>POST /api/v1/account/session (spec account-session 2.1); completes with an AccountSessionResponse.</summary>
    public long StartAccountSession() => Start(client => client.StartAccountSessionAsync());

    /// <summary>POST /api/v1/packs/refunds, the Open packs page's call when it opens; completes with a PackRefundsResponse (spec pack-shop 2.5).</summary>
    public long RefundPacks(string requestJson) => Start(client => client.RefundPacksAsync(Parse<PackRefundsRequest>(requestJson)));

    /// <summary>POST /api/v1/packs/{packId}/buy with a PackBuyRequest; completes with a PackBuyResponse (spec pack-shop 3.1).</summary>
    public long BuyPack(string packId, string requestJson) =>
        Start(client => client.BuyPackAsync(packId, Parse<PackBuyRequest>(requestJson)));

    /// <summary>POST /api/v1/cards/{cardId}/dust with an AccountActionRequest; completes with a DustResponse.</summary>
    public long DustCard(string cardId, string requestJson) =>
        Start(client => client.DustCardAsync(cardId, Parse<AccountActionRequest>(requestJson)));

    /// <summary>POST /api/v1/cards/{cardId}/craft with an AccountActionRequest; completes with a CraftResponse.</summary>
    public long CraftCard(string cardId, string requestJson) =>
        Start(client => client.CraftCardAsync(cardId, Parse<AccountActionRequest>(requestJson)));

    /// <summary>POST /api/v1/runs/{runId}/abandon with a RunAbandonRequest (spec account-session); completes with "null" (204).</summary>
    public long AbandonRun(string runId, string requestJson) =>
        Start<object?>(async client =>
        {
            await client.AbandonRunAsync(runId, Parse<RunAbandonRequest>(requestJson));
            return null;
        });

    // --- The inbox (spec player-inbox 3.8): reads and the player's own marks through the API's InboxProxy; the claim at Economy. ---

    /// <summary>GET /api/v1/inbox/summary; completes with an InboxSummaryResponse (the counts and the version the main menu polls).</summary>
    public long GetInboxSummary() => Start(client => client.GetInboxSummaryAsync());

    /// <summary>GET /api/v1/inbox/prompts; completes with an InboxPromptsResponse (the waiting prompts, at most 100).</summary>
    public long GetInboxPrompts() => Start(client => client.GetInboxPromptsAsync());

    /// <summary>GET /api/v1/inbox/mail (before &lt;= 0: from the newest); completes with an InboxMailResponse.</summary>
    public long GetInboxMail(int limit, long before) =>
        Start(client => client.GetInboxMailAsync(limit, before > 0 ? before : null));

    /// <summary>POST /api/v1/inbox/prompts/ack with an InboxAckRequest (ids and the versions shown); completes with "null" (204).</summary>
    public long AckInboxPrompts(string requestJson) =>
        Start<object?>(async client =>
        {
            await client.AckInboxPromptsAsync(Parse<InboxAckRequest>(requestJson));
            return null;
        });

    /// <summary>POST /api/v1/inbox/mail/read with an InboxIdsRequest; completes with "null" (204).</summary>
    public long MarkMailRead(string requestJson) =>
        Start<object?>(async client =>
        {
            await client.MarkMailReadAsync(Parse<InboxIdsRequest>(requestJson));
            return null;
        });

    /// <summary>POST /api/v1/inbox/mail/delete with an InboxDeleteRequest; completes with "null" (204).</summary>
    public long DeleteMail(string requestJson) =>
        Start<object?>(async client =>
        {
            await client.DeleteMailAsync(Parse<InboxDeleteRequest>(requestJson));
            return null;
        });

    /// <summary>POST /api/v1/economy/gifts/claim with a GiftClaimRequest (an account action); completes with a GiftClaimResponse.</summary>
    public long ClaimGifts(string requestJson) => Start(client => client.ClaimGiftsAsync(Parse<GiftClaimRequest>(requestJson)));

    /// <summary>GET /api/v1/challenges (spec challenges 3.7, through the API's ChallengesProxy); completes with a ChallengesResponse.</summary>
    public long GetChallenges() => Start(client => client.GetChallengesAsync());

#if DEBUG  // admin calls exist only in debug builds (dev, full, editor, tests); the player export is a release build
    /// <summary>
    /// Spec upload-compression 3: request bodies of 1 KB and up go as Brotli (on from <see cref="Configure"/>). Off sends every
    /// body plain, as an old client would; the dev console's <c>server compression off</c>, never a player setting.
    /// </summary>
    public void SetCompression(bool enabled)
    {
        if (_client is not null)
        {
            _client.Compression = _client.Compression with { Enabled = enabled };
        }
    }

    /// <summary>GET /api/v1/wallet/ledger (spec read-optimization RS16), for the dev console; completes with a WalletLedgerResponse.</summary>
    public long GetWalletLedger() => Start(client => client.GetWalletLedgerAsync());

    /// <summary>PUT /api/v1/admin/reward-rules with a RewardRuleRequest (economy-admin, spec economy-rewards); completes with a RewardRuleResponse.</summary>
    public long PutRewardRule(string requestJson) =>
        Start(client => client.PutRewardRuleAsync(Parse<RewardRuleRequest>(requestJson)));

    /// <summary>GET /api/v1/admin/reward-rules (economy-admin); completes with a RewardRuleListResponse.</summary>
    public long ListRewardRules() => Start(client => client.ListRewardRulesAsync());

    /// <summary>POST /api/v1/admin/reward-cycles/reset with a RewardCycleResetRequest (economy-admin, spec economy-challenges); completes with a RewardCycleResetResponse.</summary>
    public long ResetRewardCycle(string requestJson) =>
        Start(client => client.ResetRewardCycleAsync(Parse<RewardCycleResetRequest>(requestJson)));

    /// <summary>PUT /api/v1/admin/pack-types with a PackTypeRequest (economy-admin, spec card-collection 2.7); completes with a PackTypeResponse.</summary>
    public long PutPackType(string requestJson) =>
        Start(client => client.PutPackTypeAsync(Parse<PackTypeRequest>(requestJson)));

    /// <summary>GET /api/v1/admin/pack-types (economy-admin); completes with a PackTypeListResponse.</summary>
    public long ListPackTypes() => Start(client => client.ListPackTypesAsync());

    /// <summary>PUT /api/v1/admin/card-rates with a CardRateRequest (economy-admin); completes with a CardRateResponse.</summary>
    public long PutCardRate(string requestJson) =>
        Start(client => client.PutCardRateAsync(Parse<CardRateRequest>(requestJson)));

    /// <summary>GET /api/v1/admin/card-rates (economy-admin); completes with a CardRateListResponse.</summary>
    public long ListCardRates() => Start(client => client.ListCardRatesAsync());

    /// <summary>
    /// POST /api/v1/admin/gems/grant with an AdminGemGrantRequest (economy-admin; spec economy-split PR 4b: the Economy service maps it
    /// in Development only, elsewhere 404); completes with an AdminGemGrantResponse.
    /// </summary>
    public long GrantGems(string requestJson) =>
        Start(client => client.GrantGemsAsync(Parse<AdminGemGrantRequest>(requestJson)));

    /// <summary>POST /api/v1/admin/inbox/mail with an InboxMailSendRequest (ops-admin, spec player-inbox 2.2); completes with an InboxSendResponse.</summary>
    public long SendInboxMail(string requestJson) =>
        Start(client => client.SendInboxMailAsync(Parse<InboxMailSendRequest>(requestJson)));

    /// <summary>POST /api/v1/admin/economy/gifts with a GiftSendRequest (economy-admin, spec player-inbox 2.2); completes with a GiftSendResponse.</summary>
    public long SendGift(string requestJson) => Start(client => client.SendGiftAsync(Parse<GiftSendRequest>(requestJson)));

    // Spec challenges 3.10: the admin calls (economy-admin), behind the API's ChallengesProxy.

    /// <summary>PUT /api/v1/admin/challenges/catalog with a ChallengeCatalogRequest (the export); completes with a ChallengeCatalogResponse.</summary>
    public long PutChallengeCatalog(string requestJson) =>
        Start(client => client.PutChallengeCatalogAsync(Parse<ChallengeCatalogRequest>(requestJson)));

    /// <summary>PUT /api/v1/admin/challenges/rewards/{ruleId} with a ChallengeRewardRuleRequest; completes with a ChallengeRewardRuleResponse.</summary>
    public long PutChallengeRewardRule(string ruleId, string requestJson) =>
        Start(client => client.PutChallengeRewardRuleAsync(ruleId, Parse<ChallengeRewardRuleRequest>(requestJson)));

    /// <summary>PUT /api/v1/admin/challenges/weeks/{weekKey} with a ChallengeWeekRequest; completes with the pinned set.</summary>
    public long PinChallengeWeek(string weekKey, string requestJson) =>
        Start(client => client.PinChallengeWeekAsync(weekKey, Parse<ChallengeWeekRequest>(requestJson)));

    /// <summary>
    /// PUT /api/v1/admin/challenges/days/{dayKey} with a ChallengeDayRequest (spec daily-challenges DC5); completes with the pinned
    /// set.
    /// </summary>
    public long PinChallengeDay(string dayKey, string requestJson) =>
        Start(client => client.PinChallengeDayAsync(dayKey, Parse<ChallengeDayRequest>(requestJson)));

    /// <summary>DELETE /api/v1/admin/challenges/days/{dayKey}: the day is drawn again; completes with "null" (204).</summary>
    public long UnpinChallengeDay(string dayKey) =>
        Start(async client =>
        {
            await client.UnpinChallengeDayAsync(dayKey);
            return (object?)null;
        });
#endif

    /// <summary>POST /api/v1/presence with a PresenceRequest; completes with "null" (204).</summary>
    public long Heartbeat(string requestJson) =>
        Start<object?>(async client =>
        {
            await client.HeartbeatAsync(Parse<PresenceRequest>(requestJson));
            return null;
        });

    private AuthConfigResponse RequireConfig() =>
        _authConfig ?? throw new AuthException(AuthFailure.Rejected, "GetAuthConfig was not called.");

    private TokenStore Store() =>
        _store ?? throw new AuthException(AuthFailure.Rejected, "OpenTokenStore was not called.");

    private async Task<OidcClient> OidcAsync()
    {
        if (_oidc is null)
        {
            var config = RequireConfig();
            var endpoints = await OidcClient.DiscoverAsync(_identityHttp, config.Issuer);
            _oidc = new OidcClient(_identityHttp, endpoints, config.ClientId);
        }

        return _oidc;
    }

    private SignedInSession SignedIn(TokenSet tokens)
    {
        SetToken(tokens.AccessToken);
        // Seconds, not a time: GDScript counts them on its own monotonic clock (a wrong system clock can't confuse it).
        var seconds = Math.Max(0, (tokens.AccessExpiresAt - DateTimeOffset.UtcNow).TotalSeconds);
        return new SignedInSession(Math.Round(seconds), tokens.Subject, tokens.Username);
    }




    private long Start<T>(Func<GameServerClient, Task<T>> call)
    {
        var id = ++_nextRequest;
        _ = RunAsync(id, call);
        return id;
    }

    private async Task RunAsync<T>(long id, Func<GameServerClient, Task<T>> call)
    {
        bool ok;
        string json;
        try
        {
            var client = _client ?? throw new InvalidOperationException("ServerBridge.Configure was not called.");
            json = JsonSerializer.Serialize(await call(client), RpgJson.Options);
            ok = true;
        }
        catch (GameServerApiException ex)
        {
            ok = false;
            json = Error((int)ex.StatusCode, ex.ErrorCode, ex.Problem?.Title ?? ex.Message, ex.Problem?.Detail ?? "",
                ex.RetryAfter?.TotalSeconds, ex.Problem?.ExpectedSeq, ex.Problem?.LastSeq, ex.Problem?.Epoch,
                ex.Problem?.RollbackSeq, ex.Problem?.Reason, ex.Problem?.RunId, ex.Problem?.RunStatus, ex.Problem?.CurrentSession,
                ex.Problem?.CurrentAccountVersion);
        }
        catch (AuthException ex)
        {
            ok = false;
            var status = ex.Failure switch
            {
                AuthFailure.SignInExpired => 401,
                AuthFailure.IdentityUnreachable or AuthFailure.StoreBusy => 0,
                _ => 400,
            };
            json = Error(status, null, "AuthFailure", ex.Message, null, null, null, null, null, ex.Failure.ToString(), null, null,
                null, null);
        }
        catch (Exception ex)
        {
            // No response at all: network down, timeout, refused connection, unreadable body.
            ok = false;
            json = Error(0, null, ex.GetType().Name, ex.Message, null, null, null, null, null, null, null, null, null, null);
        }

        // The game may be quitting (a heartbeat still in flight): a disposed bridge has no one to tell.
        Callable.From(() =>
        {
            if (IsInstanceValid(this))
            {
                EmitSignal(SignalName.Completed, id, ok, json);
            }
        }).CallDeferred();
    }

    private static T Parse<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, RpgJson.Options)
        ?? throw new ArgumentException($"Expected a {typeof(T).Name} JSON object.");

    private static string Error(int status, int? errorCode, string title, string detail, double? retryAfterSeconds,
        int? expectedSeq, int? lastSeq, int? epoch, int? rollbackSeq, string? reason, string? runId, string? runStatus,
        long? currentSession, long? currentAccountVersion) =>
        JsonSerializer.Serialize(new
        {
            status, errorCode, title, detail, retryAfterSeconds, expectedSeq, lastSeq, epoch, rollbackSeq, reason,
            runId, runStatus,   // a 1403 CardLockedByRun names the run that holds the card (spec card-collection 2.3)
            currentSession, currentAccountVersion,   // a 1412 / 1413 (spec account-session 2.3)
        }, RpgJson.Options);
}
