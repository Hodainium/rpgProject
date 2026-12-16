using System.Diagnostics.Metrics;

namespace Rpg.GameServerApi.Observability;

/// <summary>
/// Spec economy-split 5 (PR 4b): Runs' side of the Economy service, its synchronous calls (<c>rpg_economy_call_seconds</c>) and the
/// breaker (<c>rpg_economy_breaker_open</c>). The payout instruments left with the payout consumer for Economy, and the proxy's
/// <c>rpg_proxy_requests_total</c> with the proxy for the gateway (spec api-gateway). Labels are small fixed sets: never a player,
/// card or path with an id in it.
/// </summary>
public sealed partial class RpgMetrics
{
    private Histogram<double> _economyCalls = null!;
    private Func<bool>? _breakerOpen;

    private void CreateEconomyLinkInstruments(Meter meter)
    {
        _economyCalls = meter.CreateHistogram<double>("rpg.economy_call", unit: "s",
            description: "Runs' calls to Economy, by call (run_start | fence) and outcome (ok | refused | unavailable | breaker_open).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 3, 5] });
        meter.CreateObservableGauge("rpg.economy_breaker_open",
            () => _breakerOpen is { } open ? [new Measurement<int>(open() ? 1 : 0)] : Array.Empty<Measurement<int>>(),
            description: "1 while the breaker in front of Economy is open (server run starts are being refused, spec economy-split E9).");
    }

    /// <summary>The breaker the gauge reads (set once at startup).</summary>
    public void WatchEconomyBreaker(Func<bool> isOpen) => _breakerOpen = isOpen;

    /// <param name="call">run_start | fence.</param>
    /// <param name="outcome">ok | refused | unavailable | breaker_open.</param>
    public void EconomyCall(string call, string outcome, TimeSpan elapsed) => _economyCalls.Record(elapsed.TotalSeconds,
        new KeyValuePair<string, object?>("call", call), new KeyValuePair<string, object?>("outcome", outcome));
}
