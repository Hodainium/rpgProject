using System.Globalization;
using System.Text;

namespace Rpg.Hosting.Tests.Observability;

/// <summary>
/// Spec observability 6.2 (<c>Overview_queries_return_series</c>): a synthetic scrape of the series the Overview reads, a load
/// spike and its recovery over 30 minutes, written as OpenMetrics with timestamps for <c>promtool tsdb create-blocks-from
/// openmetrics</c>. Generated here rather than kept as a file: the shape is in code (a baseline, five times the load from minute
/// 10 to 20, back to the baseline), and a new Overview series is one line. Labels are what the services and exporters publish.
/// </summary>
public static class SpikeScrape
{
    /// <summary>2026-01-01T00:00:00Z: a fixed start, so every run backfills the same blocks.</summary>
    public const long Start = 1_767_225_600;

    public const int StepSeconds = 15;

    public const int Samples = 121;   // 30 minutes

    /// <summary>Inside the spike (minute 18): every rate window of the Overview sees it.</summary>
    public static long QueryTime => Start + 18 * 60;

    private const string Api = "job=\"rpg-game-server-api\"";
    private const string Worker = "job=\"rpg-verifier-worker\"";
    private const string Gateway = "job=\"rpg-gateway\"";

    /// <summary>The load factor at sample <paramref name="i"/>: 1, then 5 from minute 10 to 20.</summary>
    private static double Load(int i) => i is >= 40 and < 80 ? 5 : 1;

    /// <summary>A backlog that builds during the spike and drains after it.</summary>
    private static double Backlog(int i) => i < 40 ? 1 : i < 80 ? 1 + (i - 40) * 3 : Math.Max(1, 120 - (i - 80) * 4);

    private sealed record Counter(string Family, string Labels, Func<int, double> PerSecond);

    private sealed record Gauge(string Family, string Labels, Func<int, double> Value);

    private sealed record Histogram(string Family, string Labels, Func<int, double> PerSecond, Func<int, double> Observed);

    private static readonly double[] Buckets = [0.01, 0.1, 1, 10, 100, double.PositiveInfinity];

    private static readonly string[] Jobs =
        ["rpg-gateway", "rpg-game-server-api", "rpg-verifier-worker", "rpg-economy", "rpg-inbox", "rpg-challenges", "rpg-analytics"];

    private static IEnumerable<Counter> Counters()
    {
        yield return new("rpg_steps_created", $"{Api},kind=\"battle\"", i => 0.5 * Load(i));
        yield return new("rpg_step_jobs", $"{Worker},kind=\"battle\",result=\"verified\"", i => Math.Min(0.45 * Load(i), 1.2));
        yield return new("dotnet_process_cpu_time_seconds", $"{Api},cpu_mode=\"user\"", i => 0.2 * Load(i));
        yield return new("dotnet_process_cpu_time_seconds", $"{Worker},cpu_mode=\"user\"", i => 0.1 * Load(i));
        yield return new("rpg_step_mismatches", $"{Worker},reason=\"ActionRefused\",error_code=\"2002\"", _ => 0.01);
        yield return new("rpg_battle_rejections", $"{Worker},reason=\"FinalHashMismatch\",error_code=\"2002\"", _ => 0.01);
        yield return new("rpg_stairs_gate", $"{Api},result=\"blocked\"", i => 0.05 * Load(i) * Load(i));
        foreach (var service in new[] { "gateway", "economy" })   // one Redis per service (spec read-optimization RS12)
        {
            yield return new("redis_evicted_keys", $"job=\"redis\",service=\"{service}\"", _ => 0);
        }

        // Spec read-optimization 5: the catalogs' cache.
        yield return new("rpg_cache_requests", "job=\"rpg-economy\",cache=\"card_catalog\",result=\"hit\"", i => 50 * Load(i));
        yield return new("rpg_cache_requests", "job=\"rpg-economy\",cache=\"card_catalog\",result=\"miss\"", _ => 0.01);

        // Spec apache-kafka 5: the broker's JMX exporter (job kafka).
        yield return new("kafka_server_brokertopicmetrics_bytesin", "job=\"kafka\",topic=\"verify.steps\"", i => 1000 * Load(i));
        yield return new("kafka_server_brokertopicmetrics_bytesout", "job=\"kafka\",topic=\"verify.steps\"", i => 2000 * Load(i));
        // Spec tiered-storage 5: the store is away for a moment during the spike.
        yield return new("kafka_server_brokertopicmetrics_remotecopyerrors", "job=\"kafka\",topic=\"run.verified\"", i => 0.1 * (Load(i) - 1));
        yield return new("kafka_server_brokertopicmetrics_remotefetcherrors", "job=\"kafka\",topic=\"run.verified\"", i => 0.1 * (Load(i) - 1));
        // Spec data-retention 5: retention keeps going through the spike (small batches, a pause, a budget).
        yield return new("rpg_retention_rows", "job=\"rpg-economy\",service=\"economy\",rule=\"processed_events\",result=\"deleted\"", _ => 2);
        // Spec api-gateway 5.3: during the spike a slow Runs is not reached on some requests (the gateway's own 503 1501).
        yield return new("rpg_proxy_unavailable", $"{Gateway},cluster=\"runs\",status=\"503\"", i => 0.02 * (Load(i) - 1));
    }

    /// <summary>Cumulative values the exporter publishes as gauges (postgres-exporter's counters have no _total).</summary>
    private static IEnumerable<Counter> CumulativeGauges()
    {
        yield return new("pg_stat_database_xact_commit", "job=\"postgres\",datname=\"rpg_db\"", i => 30 * Load(i));
        yield return new("pg_stat_database_xact_rollback", "job=\"postgres\",datname=\"rpg_db\"", _ => 0.1);
    }

    private static IEnumerable<Gauge> Gauges()
    {
        foreach (var job in Jobs)
        {
            yield return new("up", $"job=\"{job}\",instance=\"host.docker.internal\"", _ => 1);
            yield return new("dotnet_process_memory_working_set_bytes", $"job=\"{job}\"", i => 2e8 + 1e7 * Load(i));
        }

        yield return new("up", "job=\"keycloak\",instance=\"keycloak:9000\"", _ => 1);
        yield return new("rpg_step_oldest_pending_age_seconds", Api, Backlog);
        yield return new("rpg_verify_consumer_lag", $"{Api},topic=\"steps\"", Backlog);
        yield return new("rpg_economy_consumer_lag", "job=\"rpg-economy\",group=\"rpg-economy-runs\"", Backlog);
        yield return new("rpg_inbox_consumer_lag", "job=\"rpg-inbox\",group=\"rpg-inbox-economy\"", Backlog);
        yield return new("rpg_challenge_consumer_lag", "job=\"rpg-challenges\",group=\"rpg-challenges\"", Backlog);
        yield return new("rpg_analytics_consumer_lag", "job=\"rpg-analytics\",topic=\"run.verified\"", Backlog);
        foreach (var job in new[] { "rpg-game-server-api", "rpg-economy", "rpg-challenges" })
        {
            yield return new("rpg_outbox_oldest_unpublished_age_seconds", $"job=\"{job}\",destination=\"kafka\"", i => Backlog(i) / 10);
        }

        yield return new("rpg_players_online", Gateway, i => 20 * Load(i));   // spec api-gateway GW6: presence is the gateway's
        yield return new("rpg_players_in_battle", Gateway, i => 8 * Load(i));
        yield return new("rpg_runs_in_progress", Api, i => 15 * Load(i));
        yield return new("pg_stat_activity_count", "job=\"postgres\",datname=\"rpg_db\",state=\"active\"", i => 3 * Load(i));
        yield return new("pg_stat_activity_count", "job=\"postgres\",datname=\"rpg_db\",state=\"idle\"", _ => 10);
        yield return new("pg_stat_activity_max_tx_duration", "job=\"postgres\",datname=\"rpg_db\",state=\"active\"", i => 0.05 * Load(i));
        yield return new("redis_memory_used_bytes", "job=\"redis\",service=\"gateway\"", i => 5e6 * Load(i));
        yield return new("redis_memory_used_bytes", "job=\"redis\",service=\"economy\"", i => 5e6 * Load(i));
        yield return new("kafka_server_replicamanager_underreplicatedpartitions", "job=\"kafka\"", _ => 0);
        yield return new("rpg_db_table_bytes", "job=\"rpg-economy\",service=\"economy\",table=\"economy_processed_events\"", i => 1e6 + 1e4 * i);
        yield return new("rpg_retention_backlog", "job=\"rpg-economy\",service=\"economy\",rule=\"processed_events\"", Backlog);
        yield return new("kafka_server_brokertopicmetrics_remotelogsizebytes", "job=\"kafka\",topic=\"run.verified\"", i => 1e7 + 1e3 * i);
        yield return new("kafka_server_brokertopicmetrics_remotecopylagsegments", "job=\"kafka\",topic=\"run.verified\"", i => Load(i) - 1);
        yield return new("kafka_log_log_size", "job=\"kafka\",topic=\"run.verified\",partition=\"0\"", i => 1e6 + 5e3 * i * Load(i));
    }

    private static IEnumerable<Histogram> Histograms()
    {
        foreach (var job in Jobs)
        {
            var route = "http_route=\"/api/v1/runs/{runId:guid}/actions\",http_request_method=\"POST\"";
            yield return new("http_server_request_duration_seconds", $"job=\"{job}\",{route},http_response_status_code=\"200\"",
                i => 5 * Load(i), i => 0.02 * Load(i));
            yield return new("http_server_request_duration_seconds", $"job=\"{job}\",{route},http_response_status_code=\"500\"",
                _ => 0.05, _ => 0.05);
        }

        yield return new("rpg_verify_end_to_end_seconds", $"{Api},kind=\"battle\"", i => 0.45 * Load(i), i => 2 * Load(i));
        yield return new("rpg_run_final_delay_seconds", $"{Api},final=\"verified\",status=\"won\"", _ => 0.05, i => 3 * Load(i));
        yield return new("rpg_verify_godot_cpu_time_seconds", $"{Worker},result=\"verified\"", i => 0.45 * Load(i), _ => 1.5);
    }

    public static string OpenMetrics()
    {
        var text = new StringBuilder();
        foreach (var family in Counters().GroupBy(c => c.Family))
        {
            text.Append("# TYPE ").Append(family.Key).Append(" counter\n");
            foreach (var series in family)
            {
                Cumulative(text, family.Key + "_total", series.Labels, series.PerSecond);
            }
        }

        foreach (var family in CumulativeGauges().GroupBy(c => c.Family))
        {
            text.Append("# TYPE ").Append(family.Key).Append(" gauge\n");
            foreach (var series in family)
            {
                Cumulative(text, family.Key, series.Labels, series.PerSecond);
            }
        }

        foreach (var family in Gauges().GroupBy(g => g.Family))
        {
            text.Append("# TYPE ").Append(family.Key).Append(" gauge\n");
            foreach (var series in family)
            {
                for (var i = 0; i < Samples; i++)
                {
                    Line(text, family.Key, series.Labels, series.Value(i), i);
                }
            }
        }

        foreach (var family in Histograms().GroupBy(h => h.Family))
        {
            text.Append("# TYPE ").Append(family.Key).Append(" histogram\n");
            foreach (var series in family)
            {
                var counts = new double[Buckets.Length];
                double sum = 0;
                for (var i = 0; i < Samples; i++)
                {
                    var observations = series.PerSecond(i) * StepSeconds;
                    var value = series.Observed(i);
                    sum += observations * value;
                    for (var b = 0; b < Buckets.Length; b++)
                    {
                        if (value <= Buckets[b])
                        {
                            counts[b] += observations;
                        }

                        var le = double.IsPositiveInfinity(Buckets[b]) ? "+Inf" : Number(Buckets[b]);
                        Line(text, family.Key + "_bucket", $"{series.Labels},le=\"{le}\"", counts[b], i);
                    }

                    Line(text, family.Key + "_count", series.Labels, counts[^1], i);
                    Line(text, family.Key + "_sum", series.Labels, sum, i);
                }
            }
        }

        return text.Append("# EOF\n").ToString();
    }

    private static void Cumulative(StringBuilder text, string sample, string labels, Func<int, double> perSecond)
    {
        double total = 0;
        for (var i = 0; i < Samples; i++)
        {
            total += perSecond(i) * StepSeconds;
            Line(text, sample, labels, total, i);
        }
    }

    private static void Line(StringBuilder text, string sample, string labels, double value, int i) =>
        text.Append(sample).Append('{').Append(labels).Append("} ").Append(Number(value)).Append(' ')
            .Append((Start + (long)i * StepSeconds).ToString(CultureInfo.InvariantCulture)).Append('\n');

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
