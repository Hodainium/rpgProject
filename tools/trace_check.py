"""Spec observability 6.3: checks that a run's traces in Tempo hold the expected spans.

    python -I tools/trace_check.py [--var name=n ...] <tempo url> <check file> <run id> [<run id> ...]

Finds every trace with a span whose rpg.run_id is one of the runs (TraceQL search), follows span links one hop (a fact consumer's
batch span links the traces of the other facts it took), and collects each span as "<service.name> <span name>". Every line
"<service> <span>" of the check file must appear at least once; "<service> <span> >= <n>" needs at least n, where n is a number
or a --var name (e2e.sh passes steps=<the run's verified steps>), optionally "+<k>". The line "verified-steps >= <n>" needs n
distinct steps (rpg.run_id, rpg.epoch, rpg.step_no) with a verify.step span whose rpg.result is "verified": a total span count
can be met by retried and postponed attempts while a step has none. Lines starting with "#" are comments. Prints what it found and what is missing; exit 0 when nothing is missing, 1 otherwise, 2 when Tempo can't be read.
"""
import base64
import json
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request


def get(url):
    with urllib.request.urlopen(url, timeout=10) as response:
        return json.load(response)


def hex_id(value):
    """Tempo returns ids as base64 (OTLP JSON) in traces, hex in search results."""
    if all(c in "0123456789abcdefABCDEF" for c in value) and len(value) <= 32 and not value.endswith("="):
        return value.lower().rjust(32, "0")   # Tempo's search leaves leading zeros out
    return base64.b64decode(value + "=" * (-len(value) % 4)).hex()   # Tempo may leave the padding out


def resource_spans(trace):
    if "batches" in trace:
        return trace["batches"]
    return trace.get("trace", {}).get("resourceSpans", trace.get("resourceSpans", []))


def attribute(span, key):
    for a in span.get("attributes", []):
        if a["key"] == key:
            value = a["value"]
            return next(iter(value.values()), None)
    return None


def spans_of(tempo, trace_id):
    trace = get(f"{tempo}/api/traces/{trace_id}")
    for batch in resource_spans(trace):
        service = next((a["value"].get("stringValue") for a in batch.get("resource", {}).get("attributes", [])
                        if a["key"] == "service.name"), "?")
        for scope in batch.get("scopeSpans", batch.get("instrumentationLibrarySpans", [])):
            for span in scope.get("spans", []):
                yield service, span


def main(argv):
    variables = {}
    while len(argv) > 2 and argv[1] == "--var":
        name, _, value = argv[2].partition("=")
        variables[name] = int(value)
        argv = [argv[0]] + argv[3:]
    if len(argv) < 4:
        print(__doc__)
        return 2
    tempo, check_file, runs = argv[1].rstrip("/"), argv[2], argv[3:]
    expected = []
    with open(check_file, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            service, _, name = line.partition(" ")   # a span name may hold spaces ("POST /api/v1/...")
            count = 1
            match = re.fullmatch(r"(.*?)\s*>=\s+(\S+)", name)
            if match:
                name = match.group(1)
                base, _, extra = match.group(2).partition("+")
                count = (variables[base] if base in variables else int(base)) + (int(extra) if extra else 0)
            expected.append((service, name.strip(), count))

    query = " || ".join(f'span.rpg.run_id = "{run}"' for run in runs)
    now = int(time.time())
    params = urllib.parse.urlencode({"q": "{ " + query + " }", "limit": 500, "start": now - 6 * 3600, "end": now + 60})
    try:
        found = get(f"{tempo}/api/search?{params}").get("traces", [])
    except (urllib.error.URLError, OSError, ValueError) as e:
        print(f"trace_check: Tempo search failed: {e}")
        return 2

    seen_traces, queue, counts, verified = set(), [hex_id(t["traceID"]) for t in found], {}, set()
    hops = {t: 0 for t in queue}
    while queue:
        trace_id = queue.pop()
        if trace_id in seen_traces:
            continue
        seen_traces.add(trace_id)
        try:
            for service, span in spans_of(tempo, trace_id):
                key = (service, span.get("name", "?"))
                counts[key] = counts.get(key, 0) + 1
                if key[1] == "verify.step" and attribute(span, "rpg.result") == "verified":
                    verified.add((attribute(span, "rpg.run_id"), str(attribute(span, "rpg.epoch")), str(attribute(span, "rpg.step_no"))))
                for link in span.get("links", []) if hops[trace_id] == 0 else []:
                    linked = hex_id(link["traceId"])
                    if linked not in hops:
                        hops[linked] = 1
                        queue.append(linked)
        except (urllib.error.URLError, OSError, ValueError) as e:
            print(f"trace_check: trace {trace_id} unreadable: {e}")

    counts[("verified-steps", "")] = len({v for v in verified if v[0] in runs})   # this run's steps only (a link may lead elsewhere)
    print(f"trace_check: {len(found)} traces for the run, {len(seen_traces)} read with linked ones")
    for (service, name), n in sorted(counts.items()):
        print(f"  {n:4d}  {service} {name}")
    missing = [f"{s} {n} (>= {c}, saw {counts.get((s, n), 0)})" for s, n, c in expected if counts.get((s, n), 0) < c]
    for m in missing:
        print(f"trace_check: missing {m}")
    return 1 if missing else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
