using System.Globalization;
using Microsoft.Extensions.Options;
using Rpg.Contracts.Api.V1;
using Rpg.Contracts.Inbox;

namespace Rpg.Inbox;

/// <summary>Which parked fact to handle again (its message id; null = every one).</summary>
public sealed record InboxRedriveRequest(Guid? EventId = null);

/// <summary>How many parked facts were handled, and how many are still parked (they failed again).</summary>
public sealed record InboxRedriveResponse(int Rows, int StillParked);

/// <summary>
/// Spec player-inbox 3.6 (slice 4e): the Inbox's API, reached through the API's <c>InboxProxy</c> (the API rate-limits the writes;
/// the service validates the token again and refuses service tokens, I11). A player reads and changes only their own rows;
/// errors are 400 1701 / 1702 and 403 1302, never a verdict.
/// </summary>
public static class InboxEndpoints
{
    public static void MapInboxEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").RequireAuthorization();
        api.MapGet("/inbox/summary", SummaryAsync);
        api.MapGet("/inbox/prompts", PromptsAsync);
        api.MapGet("/inbox/mail", MailAsync);
        api.MapPost("/inbox/prompts/ack", AckAsync);
        api.MapPost("/inbox/mail/read", ReadAsync);
        api.MapPost("/inbox/mail/delete", DeleteAsync);
        api.MapPost("/admin/inbox/mail", SendAsync);
        api.MapPost("/admin/inbox/redrive", RedriveAsync);
    }

    private static IResult RequestInvalid(string detail) => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        title: "Invalid inbox request", detail: detail,
        extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.InboxRequestInvalid });

    private static IResult OpsForbidden(InboxMetrics metrics)
    {
        metrics.AuthForbidden(PlayerAuth.OpsAdminRole);
        return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Ops admin required",
            detail: "This endpoint needs the ops-admin role.",
            extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.AdminRequired });
    }

    private static string? IdsProblem(IReadOnlyList<long>? ids) => ids is { Count: >= 1 and <= InboxStore.MaxIds }
        ? null
        : $"1 to {InboxStore.MaxIds} ids are required.";

    // ---- the player's -------------------------------------------------------------------------------------------------

    private static async Task<IResult> SummaryAsync(HttpContext context, InboxStore store, InboxMetrics metrics, CancellationToken ct)
    {
        var summary = await store.SummaryAsync(context.User.Player().Id, ct);
        metrics.Read("summary", "ok");
        return Results.Ok(summary);
    }

    private static async Task<IResult> PromptsAsync(HttpContext context, InboxStore store, InboxMetrics metrics, CancellationToken ct)
    {
        var prompts = await store.PromptsAsync(context.User.Player().Id, ct);
        metrics.Read("prompts", "ok");
        return Results.Ok(prompts);
    }

    private static async Task<IResult> MailAsync(HttpContext context, string? limit, string? before, InboxStore store,
        IOptions<InboxOptions> options, InboxMetrics metrics, CancellationToken ct)
    {
        var take = InboxStore.MaxIds;
        if (limit is not null && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out take) || take is < 1 or > InboxStore.MaxIds))
        {
            metrics.Read("mail", "invalid");
            return RequestInvalid($"limit must be 1 to {InboxStore.MaxIds}.");
        }

        long? cursor = null;
        if (before is not null)
        {
            if (!long.TryParse(before, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1)
            {
                metrics.Read("mail", "invalid");
                return RequestInvalid("before must be a mail id (a positive whole number).");
            }

            cursor = id;
        }

        var mail = await store.MailAsync(context.User.Player().Id, take, cursor, options.Value.MaxMail, ct);
        metrics.Read("mail", "ok");
        return Results.Ok(mail);
    }

    private static async Task<IResult> AckAsync(HttpContext context, InboxAckRequest? request, InboxStore store, InboxMetrics metrics,
        TimeProvider clock, CancellationToken ct)
    {
        if (request?.Prompts is not { Count: >= 1 and <= InboxStore.MaxIds } prompts || prompts.Any(p => p is null))
        {
            return RequestInvalid($"1 to {InboxStore.MaxIds} prompts (id and version) are required.");
        }

        metrics.PromptsAcked(await store.AckPromptsAsync(context.User.Player().Id, prompts, clock.GetUtcNow(), ct));
        return Results.NoContent();
    }

    private static async Task<IResult> ReadAsync(HttpContext context, InboxIdsRequest? request, InboxStore store, InboxMetrics metrics,
        TimeProvider clock, CancellationToken ct)
    {
        if (IdsProblem(request?.Ids) is { } problem)
        {
            return RequestInvalid(problem);
        }

        metrics.MailRead(await store.MarkReadAsync(context.User.Player().Id, request!.Ids, clock.GetUtcNow(), ct));
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, InboxDeleteRequest? request, InboxStore store,
        InboxMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (request is null)
        {
            return RequestInvalid("A body with ids or allReadAndClaimed is required.");
        }

        if (!request.AllReadAndClaimed && IdsProblem(request.Ids) is { } problem)
        {
            return RequestInvalid(problem);
        }

        if (request.AllReadAndClaimed && request.Ids is { Count: > 0 })
        {
            return RequestInvalid("Either ids or allReadAndClaimed, not both.");
        }

        metrics.MailDeleted(await store.DeleteAsync(context.User.Player().Id, request.AllReadAndClaimed ? null : request.Ids,
            clock.GetUtcNow(), ct));
        return Results.NoContent();
    }

    // ---- operators (ops-admin) ----------------------------------------------------------------------------------------

    /// <summary>The admin send's checks (1702): players, the text limits, the sender, the request key.</summary>
    internal static string? SendProblem(InboxMailSendRequest? request, InboxOptions options)
    {
        if (request is null)
        {
            return "A body is required.";
        }

        if (string.IsNullOrWhiteSpace(request.RequestKey) || request.RequestKey.Length > 100)
        {
            return "A requestKey of 1 to 100 characters is required.";
        }

        if (request.PlayerIds is not { Count: >= 1 and <= InboxStore.MaxIds } || request.PlayerIds.Any(id => id == Guid.Empty))
        {
            return $"1 to {InboxStore.MaxIds} player ids are required.";
        }

        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > options.MaxTitle)
        {
            return $"A title of 1 to {options.MaxTitle} characters is required.";
        }

        if (request.Body is null || request.Body.Length > options.MaxBody)   // as Economy's gifts (spec 3.2: length only)
        {
            return $"A body of at most {options.MaxBody} characters is required.";
        }

        return options.Senders.Contains(request.Sender, StringComparer.Ordinal)
            ? null
            : $"The sender must be one of: {string.Join(", ", options.Senders)}.";
    }

    private static async Task<IResult> SendAsync(HttpContext context, InboxMailSendRequest? request, InboxStore store,
        IOptions<InboxOptions> options, InboxMetrics metrics, TimeProvider clock, CancellationToken ct)
    {
        if (!context.User.IsOpsAdmin())
        {
            metrics.AdminSend("forbidden");
            return OpsForbidden(metrics);
        }

        if (SendProblem(request, options.Value) is { } problem)
        {
            metrics.AdminSend("invalid");
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid mail", detail: problem,
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.InboxSendInvalid });
        }

        if (await store.SendAsync(request!, options.Value.MaxMail, clock.GetUtcNow(), ct) is not var (sent, already, capped))
        {
            metrics.AdminSend("reused");
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Request key reused",
                detail: $"Request key {request!.RequestKey} was used for a message with other text.",
                extensions: new Dictionary<string, object?> { ["errorCode"] = ApiErrors.RequestKeyReused });
        }

        metrics.MailDeleted(capped);
        metrics.AdminSend("sent", sent);
        metrics.AdminSend("duplicate", already);
        return Results.Ok(new InboxSendResponse(sent, already));
    }

    /// <summary>F12: the facts the consumer parked are handled again, each in its own transaction (202 with the counts).</summary>
    private static async Task<IResult> RedriveAsync(HttpContext context, InboxRedriveRequest? request,
        FactRedrive<InboxFactsHandler> redrive, InboxMetrics metrics, CancellationToken ct)
    {
        if (!context.User.IsOpsAdmin())
        {
            return OpsForbidden(metrics);
        }

        var result = await redrive.RunAsync(request?.EventId, ct);
        metrics.Redriven(result.Redriven);
        return Results.Accepted(value: new InboxRedriveResponse(result.Redriven, result.StillParked));
    }
}
