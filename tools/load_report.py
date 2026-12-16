"""The baseline's numbers (spec kafka-jobs 5.2) for one workload pass, from Postgres and the worker's /metrics scrapes.

    python -I tools/load_report.py --prefix <player prefix> --transport rabbit|kafka --profile A|B|C|C2
        --out <file.json> --metrics <scrape> [--metrics <scrape> ...] [--crash <unix s>] [--bots <bot folder>]
        [--started <unix s>] [--machine <text>]

Postgres is read through `docker compose exec postgres psql` (the dev database, infra/.env). The runs are those of the
players whose display name starts with --prefix (the tool names its bots so). Each --metrics file is one scrape of the
worker's /metrics from a fresh worker process; their histograms are summed (profile C has one scrape from before the
kill and one at the end). Prints a short text summary and writes the JSON. Nothing here is asserted: it is a measurement.

Since spec economy-split PR 6: --server-metrics <start> <end> and --economy-metrics <start> <end> are scrapes of Runs (:5600 since spec api-gateway)
and Economy (:5400) at the pass's start and end. Neither is restarted between passes, so a histogram is the end minus the
start. The pickup delay comes from Runs when given (Runs records it since economy-split PR 2, the worker no longer does),
plus the end-to-end verification, the run start's call to Economy and the payout delay. --lag is load_baseline's lag.tsv
(<unix s> <series> <value>, every 5 s): the peak per consumer group.
"""
import argparse
import json
import os
import re
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def env():
    values = {}
    with open(os.path.join(ROOT, "infra", ".env"), encoding="utf-8") as handle:
        for line in handle:
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                key, value = line.split("=", 1)
                values[key] = value
    return values


def psql(sql):
    config = env()
    command = ["docker", "compose", "-f", os.path.join(ROOT, "infra", "docker-compose.yml"), "exec", "-T", "postgres",
               "psql", "-U", config.get("POSTGRES_USER", "postgres"), "-d", os.environ.get("DEV_STACK_DB") or config.get("POSTGRES_DB", "rpg_db"),
               "-v", "ON_ERROR_STOP=1", "-tA", "-F", "\t", "-c", sql]
    for attempt in range(3):   # `docker compose exec` has been seen to hang: bounded, retried
        try:
            result = subprocess.run(command, capture_output=True, text=True, stdin=subprocess.DEVNULL, timeout=60)
            break
        except subprocess.TimeoutExpired:
            if attempt == 2:
                sys.exit("load_report: psql timed out three times")
    if result.returncode != 0:
        sys.exit("load_report: psql failed: " + result.stderr.strip())
    return [line.split("\t") for line in result.stdout.splitlines() if line.strip()]


def percentile(values, p):
    if not values:
        return None
    ordered = sorted(values)
    rank = (len(ordered) - 1) * p
    low = int(rank)
    high = min(low + 1, len(ordered) - 1)
    return ordered[low] + (ordered[high] - ordered[low]) * (rank - low)


def histogram(files, name, label_filter=None):
    """Sums the cumulative buckets of one histogram over the scrapes: {le: count}, plus the total count."""
    buckets = {}
    pattern = re.compile(r"^" + re.escape(name) + r"_bucket\{(?P<labels>[^}]*)\} (?P<value>[0-9.e+-]+)")
    for path in files:
        with open(path, encoding="utf-8", errors="replace") as handle:
            for line in handle:
                match = pattern.match(line)
                if not match:
                    continue
                labels = dict(re.findall(r'(\w+)="([^"]*)"', match.group("labels")))
                if label_filter and any(labels.get(k) != v for k, v in label_filter.items()):
                    continue
                le = float("inf") if labels["le"] == "+Inf" else float(labels["le"])
                buckets[le] = buckets.get(le, 0) + float(match.group("value"))
    return dict(sorted(buckets.items()))


def histogram_delta(pair, name, label_filter=None):
    """One histogram over a pass from a (start, end) pair of scrapes of a process that kept running: end minus start."""
    if not scraped(pair):
        return {}
    start, end = pair
    before = histogram([start], name, label_filter)
    return {le: count - before.get(le, 0) for le, count in histogram([end], name, label_filter).items()}


def scraped(pair):
    """Both scrapes of a pair exist and are not empty (a failed curl leaves an empty file): without either, no delta."""
    return all(path and os.path.isfile(path) and os.path.getsize(path) > 0 for path in pair)


def mean_delta(pair, name):
    """The exact mean of one histogram over a pass (end minus start of its _sum and _count, all label sets together)."""
    if not scraped(pair):
        return None
    start, end = pair
    totals = {}
    for sign, path in ((-1, start), (1, end)):
        pattern = re.compile(r"^" + re.escape(name) + r"_(?P<part>sum|count)(\{[^}]*\})? (?P<value>[0-9.e+-]+)")
        with open(path, encoding="utf-8", errors="replace") as handle:
            for line in handle:
                match = pattern.match(line)
                if match:
                    totals[match.group("part")] = totals.get(match.group("part"), 0.0) + sign * float(match.group("value"))
    return totals["sum"] / totals["count"] if totals.get("count") else None


def quantiles(buckets, digits=3):
    return {"p50": rounded(histogram_percentile(buckets, 0.5), digits), "p95": rounded(histogram_percentile(buckets, 0.95), digits),
            "p99": rounded(histogram_percentile(buckets, 0.99), digits), "count": buckets.get(float("inf"), 0)}


def lag_peaks(path):
    """The highest sampled consumer lag per series over the pass: {name: messages}. Named by the `group` label (Economy's
    rpg_economy_consumer_lag) or the `topic` label (Runs' rpg_verify_consumer_lag: steps, retry, verdicts), after the metric."""
    peaks = {}
    if not path or not os.path.isfile(path):
        return peaks
    with open(path, encoding="utf-8", errors="replace") as handle:
        for line in handle:
            parts = line.rstrip("\n").split("\t")
            if len(parts) != 3:
                continue
            labels = dict(re.findall(r'(\w+)="([^"]*)"', parts[1]))
            metric = parts[1].split("{", 1)[0]
            key = f"{metric}/{labels.get('group') or labels.get('topic') or '-'}"
            peaks[key] = max(peaks.get(key, 0), float(parts[2]))
    return dict(sorted(peaks.items()))


def histogram_mean(files, name):
    """The exact mean of one histogram over the scrapes: its _sum over its _count, all label sets together."""
    totals = {"sum": 0.0, "count": 0.0}
    pattern = re.compile(r"^" + re.escape(name) + r"_(?P<part>sum|count)(\{[^}]*\})? (?P<value>[0-9.e+-]+)")
    for path in files:
        with open(path, encoding="utf-8", errors="replace") as handle:
            for line in handle:
                match = pattern.match(line)
                if match:
                    totals[match.group("part")] += float(match.group("value"))
    return totals["sum"] / totals["count"] if totals["count"] else None


def histogram_percentile(buckets, p):
    """Linear interpolation inside the bucket that holds the p-th observation (Prometheus' histogram_quantile)."""
    if not buckets:
        return None
    total = buckets.get(float("inf"), max(buckets.values()))
    if total <= 0:
        return None
    target = total * p
    previous_le, previous_count = 0.0, 0.0
    for le, count in buckets.items():
        if count >= target:
            if le == float("inf"):
                return previous_le
            if count == previous_count:
                return le
            return previous_le + (le - previous_le) * (target - previous_count) / (count - previous_count)
        previous_le, previous_count = le, count
    return previous_le


def rounded(value, digits=2):
    return None if value is None else round(value, digits)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--prefix", required=True)
    parser.add_argument("--transport", required=True)
    parser.add_argument("--profile", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--metrics", action="append", default=[])
    parser.add_argument("--crash", type=float)
    parser.add_argument("--started", type=float)
    parser.add_argument("--bots")
    parser.add_argument("--machine", default="")
    parser.add_argument("--server-metrics", nargs=2, metavar=("START", "END"))
    parser.add_argument("--economy-metrics", nargs=2, metavar=("START", "END"))
    parser.add_argument("--lag")
    args = parser.parse_args()
    if not re.fullmatch(r"[A-Za-z0-9_-]+", args.prefix):
        sys.exit("load_report: the prefix is letters, digits, - and _ only")

    runs_where = (f"r.player_id IN (SELECT player_id FROM players WHERE display_name LIKE '{args.prefix}-%')")
    runs = psql(f"SELECT r.run_id, r.status, extract(epoch FROM r.started_at), extract(epoch FROM r.ended_at) "
                f"FROM runs r WHERE {runs_where}")
    steps = psql(f"SELECT s.kind, s.status, s.attempts, extract(epoch FROM s.created_at), extract(epoch FROM s.verified_at), "
                 f"s.dead_lettered_at IS NOT NULL FROM run_steps s JOIN runs r USING (run_id) WHERE {runs_where}")

    verdict_waits, verified_at = [], []
    pending = dead = retried = 0
    for kind, status, attempts, created, verified, dead_lettered in steps:
        # The commit counts the run that decided the step too: a step that never failed has attempts 1 once decided.
        if int(attempts) > (1 if status in ("Verified", "Rejected") else 0):
            retried += 1
        if dead_lettered == "t":
            dead += 1
        if status == "Pending" and dead_lettered != "t":  # as load_baseline's pending_of
            pending += 1
        if verified:
            verdict_waits.append(float(verified) - float(created))
            if status != "Voided" and dead_lettered != "t":   # as created_at below: one backlog, the same steps
                verified_at.append(float(verified))
    # The backlog: steps that end with a verdict or are still waiting. Voided and dead-lettered steps never get verified_at,
    # so counting them would hold the backlog above zero for the rest of the pass.
    created_at = sorted(float(row[3]) for row in steps if row[1] != "Voided" and row[5] != "t")

    # Throughput at saturation: steps verified per minute while a backlog existed (some step created and not yet decided).
    events = [(t, 1) for t in created_at] + [(t, -1) for t in verified_at]
    events.sort()
    backlog, peak, busy_seconds, last_t, busy_verified, backlog_series = 0, 0, 0.0, None, 0, []
    verified_set = sorted(verified_at)
    for t, delta in events:
        if last_t is not None and backlog > 0:
            busy_seconds += t - last_t
        backlog += delta
        peak = max(peak, backlog)
        backlog_series.append((t, backlog))
        last_t = t
    for t in verified_set:
        # a verification counts when a backlog stood just before it
        before = [b for (et, b) in backlog_series if et < t]
        if before and before[-1] > 0:
            busy_verified += 1
    peak_at = next((t for t, b in backlog_series if b == peak), None)
    drained_at = verified_set[-1] if verified_set and pending == 0 else None
    drain = (drained_at - peak_at) if (drained_at and peak_at) else None

    wall = [float(r[3]) - float(r[2]) for r in runs if r[3]]
    statuses = {}
    for r in runs:
        statuses[r[1]] = statuses.get(r[1], 0) + 1

    # Runs records the pickup since spec economy-split PR 2; an older build (or a failed scrape) has it in the worker's scrape.
    pickup_first = histogram_delta(args.server_metrics, "rpg_step_pickup_delay_seconds", {"attempt": "first"}) \
        if args.server_metrics else {}
    pickup_all = histogram_delta(args.server_metrics, "rpg_step_pickup_delay_seconds") if args.server_metrics else {}
    if not pickup_all.get(float("inf")):
        pickup_first = histogram(args.metrics, "rpg_step_pickup_delay_seconds", {"attempt": "first"})
        pickup_all = histogram(args.metrics, "rpg_step_pickup_delay_seconds")
    step_duration = histogram(args.metrics, "rpg_step_duration_seconds")
    # Spec economy-split section 5's measurement (PR 6): absent (null) without the server and Economy scrapes.
    split = None
    if args.server_metrics or args.economy_metrics:
        server = args.server_metrics or ("", "")
        economy = args.economy_metrics or ("", "")

        def known(pair, value):   # a figure from a pair of scrapes, or null when either scrape is missing (never "0 calls")
            return value if scraped(pair) else None

        split = {
            # job created -> verdict applied by Runs (bucket estimates; verdictSeconds above is exact, from Postgres)
            "endToEndSeconds": known(server, {**quantiles(histogram_delta(server, "rpg_verify_end_to_end_seconds")),
                                "mean": rounded(mean_delta(server, "rpg_verify_end_to_end_seconds"), 3)}),
            # the answered calls only: a refusal by the breaker or an unreachable Economy fails fast (counted below)
            "runStartCallSeconds": known(server, quantiles(histogram_delta(server, "rpg_economy_call_seconds", {"call": "run_start", "outcome": "ok"}), 4)),
            "runStartCallOutcomes": known(server, {o: histogram_delta(server, "rpg_economy_call_seconds", {"call": "run_start", "outcome": o})
                                     .get(float("inf"), 0) for o in ("ok", "refused", "unavailable", "breaker_open")}),
            "payoutDelaySeconds": known(economy, {**quantiles(histogram_delta(economy, "rpg_economy_payout_delay_seconds")),
                                   "mean": rounded(mean_delta(economy, "rpg_economy_payout_delay_seconds"), 3)}),
            "verdictApplySecondsMean": rounded(mean_delta(server, "rpg_verdict_apply_seconds"), 4),
            "lagPeak": lag_peaks(args.lag),
        }

    # Bots whose process did not exit 0 (load_baseline writes <n>.exit per bot): a pass with fewer runs is visible in the JSON.
    bots_failed = None
    if args.bots and os.path.isdir(args.bots):
        bots_failed = 0
        for name in os.listdir(args.bots):
            if name.endswith(".exit"):
                with open(os.path.join(args.bots, name), encoding="utf-8") as handle:
                    bots_failed += handle.read().strip() != "0"
    crash_recovery = None
    if args.crash:
        # The first verdict after the kill of a step that existed (was created) before it: the in-flight jobs coming back.
        after = [float(v) - args.crash for (_, _, _, c, v, _) in steps if v and float(c) < args.crash and float(v) > args.crash]
        crash_recovery = rounded(min(after)) if after else None

    report = {
        "transport": args.transport, "profile": args.profile, "prefix": args.prefix, "machine": args.machine,
        "runs": len(runs), "runStatuses": statuses, "steps": len(steps), "stepsPending": pending,
        "stepsDeadLettered": dead, "stepsRetried": retried, "botsFailed": bots_failed, "passStarted": args.started,
        "pickupSeconds": {"p50": rounded(histogram_percentile(pickup_first, 0.5), 3),
                          "p95": rounded(histogram_percentile(pickup_first, 0.95), 3),
                          "p99": rounded(histogram_percentile(pickup_first, 0.99), 3),
                          "count": pickup_first.get(float("inf"), 0)},
        "pickupAllSeconds": {"p50": rounded(histogram_percentile(pickup_all, 0.5), 3),
                             "p95": rounded(histogram_percentile(pickup_all, 0.95), 3),
                             "p99": rounded(histogram_percentile(pickup_all, 0.99), 3)},
        "verdictSeconds": {"p50": rounded(percentile(verdict_waits, 0.5)), "p95": rounded(percentile(verdict_waits, 0.95)),
                           "p99": rounded(percentile(verdict_waits, 0.99))},
        "stepsPerMinuteSaturated": rounded(busy_verified / (busy_seconds / 60.0)) if busy_seconds > 0 else None,
        "backlogPeak": peak, "drainSeconds": rounded(drain),
        "crashRecoverySeconds": crash_recovery,
        "runWallSeconds": {"p50": rounded(percentile(wall, 0.5)), "p95": rounded(percentile(wall, 0.95))},
        # The mean is exact (sum / count); p50 / p95 are interpolated inside buckets 2 s and 5 s wide, so a step time between
        # 2 and 5 s reads as their midpoint (spec kafka-jobs 5.4): use the mean for the slot ceiling.
        # A slot's time per job outside Godot, measured since 2026-12-01 (absent from older scrapes: null).
        "slotSecondsMean": {"outsideGodot": rounded(histogram_mean(args.metrics, "rpg_step_outside_godot_seconds"), 3),
                            "handback": rounded(histogram_mean(args.metrics, "rpg_slot_handback_seconds"), 3),
                            "idle": rounded(histogram_mean(args.metrics, "rpg_slot_idle_seconds"), 3)},
        "stepDurationSeconds": {"mean": rounded(histogram_mean(args.metrics, "rpg_step_duration_seconds"), 3),
                                "p50": rounded(histogram_percentile(step_duration, 0.5)),
                                "p95": rounded(histogram_percentile(step_duration, 0.95))},
        "economySplit": split,
    }
    with open(args.out, "w", encoding="utf-8") as handle:
        json.dump(report, handle, indent=2)
    p = report
    print(f"{p['transport']} {p['profile']}: {p['runs']} runs {statuses}, {p['steps']} steps "
          f"({pending} pending, {dead} dead, {retried} retried)")
    print(f"  pickup p50/p95/p99 {p['pickupSeconds']['p50']}/{p['pickupSeconds']['p95']}/{p['pickupSeconds']['p99']} s;"
          f" verdict {p['verdictSeconds']['p50']}/{p['verdictSeconds']['p95']}/{p['verdictSeconds']['p99']} s")
    print(f"  {p['stepsPerMinuteSaturated']} steps/min saturated; backlog peak {peak}, drain {p['drainSeconds']} s;"
          f" crash recovery {crash_recovery} s; run wall p50/p95 {p['runWallSeconds']['p50']}/{p['runWallSeconds']['p95']} s;"
          f" step mean {p['stepDurationSeconds']['mean']} s (p50/p95 {p['stepDurationSeconds']['p50']}/"
          f"{p['stepDurationSeconds']['p95']} s, bucket estimates)")
    if split:
        missing = {"p50": None, "p95": None, "p99": None, "count": None, "mean": None}   # a missing scrape prints as None
        e, r, d = (split[k] or missing for k in ("endToEndSeconds", "runStartCallSeconds", "payoutDelaySeconds"))
        print(f"  end-to-end p50/p95/p99 {e['p50']}/{e['p95']}/{e['p99']} s (mean {e['mean']}); run-start call p50/p95/p99"
              f" {r['p50']}/{r['p95']}/{r['p99']} s ({r['count']} calls, {split['runStartCallOutcomes']});"
              f" payout delay p50/p95/p99 {d['p50']}/{d['p95']}/{d['p99']} s (mean {d['mean']}, {d['count']} payouts);"
              f" lag peaks {split['lagPeak']}")


if __name__ == "__main__":
    main()
