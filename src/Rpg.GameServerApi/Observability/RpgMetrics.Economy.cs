using System.Diagnostics.Metrics;

namespace Rpg.GameServerApi.Observability;

/// <summary>
/// Spec economy-split 5 (PR 4b): Runs' side of the Economy service, its synchronous calls (<c>rpg_economy_call_seconds</c>), the
/// breaker (<c>rpg_economy_breaker_open</c>) and the proxy (<c>rpg_proxy_requests_total</c>). The payout instruments left with
/// the payout consumer for Economy. Labels are small fixed sets: never a player, card or path with an id in it.
/// </summary>
public sealed partial class RpgMetrics
{
    private Histogram<double> _economyCalls = null!;
    private Counter<long> _proxyRequests = null!;
    private Func<bool>? _breakerOpen;

    private void CreateEconomyLinkInstruments(Meter meter)
    {
        _economyCalls = meter.CreateHistogram<double>("rpg.economy_call", unit: "s",
            description: "Runs' calls to Economy, by call (run_start | fence) and outcome (ok | refused | unavailable | breaker_open).",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 3, 5] });
        _proxyRequests = meter.CreateCounter<long>("rpg.proxy_requests",
            description: "Requests the API forwarded to another service, by route (economy | inbox | inbox-admin) and status class (2xx | 4xx | 5xx).");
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

    public void ProxyRequest(string route, int status) => _proxyRequests.Add(1, new KeyValuePair<string, object?>("route", route),
        new KeyValuePair<string, object?>("status_class", $"{status / 100}xx"));
}
