using Microsoft.Extensions.Logging;

namespace Rpg.Hosting.Telemetry;

/// <summary>
/// Spec observability O6 (user, 2026-12-12: console logs only for now): every log line written inside a span shows its
/// trace and span id, so a trace can be found from a log line in Tempo, and the other way round. No log backend.
/// </summary>
public static class TraceLogging
{
    /// <summary>The scopes the console prints: the current span's trace and span id (no parent id: one is enough to search).</summary>
    public const ActivityTrackingOptions Tracked = ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId;

    /// <summary>Puts the trace and span id on every console log line written inside a span.</summary>
    public static ILoggingBuilder AddTraceIds(this ILoggingBuilder logging)
    {
        logging.Configure(o => o.ActivityTrackingOptions = Tracked);
        logging.AddSimpleConsole(o => o.IncludeScopes = true);
        return logging;
    }
}
