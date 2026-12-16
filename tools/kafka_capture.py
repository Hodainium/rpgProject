"""Spec apache-kafka AK8: kcat's JSON lines (kcat -C -e -J) into the capture's line shape.

    kcat ... -J | python -I tools/kafka_capture.py > facts.jsonl

Reads kcat's records on stdin ({"topic", "partition", "offset", "ts", "key", "payload", "headers": [k1, v1, k2, v2, ...]}) and
writes one compact JSON line per record in the shape the golden stream keeps (tests/fixtures/analytics/stream-1.jsonl, read by
GoldenStreamTests.Load): {"topic", "key", "value", "headers": [{"key", "value"}], "timestamp", "partition", "offset"}. Records
keep the order of the topics as kcat read them; within a topic they are sorted by partition, then offset. Lines that are not
JSON records (kcat's own messages) are skipped and counted on stderr. Exit 1 if a line is a record without topic or offset.
"""
import json
import sys


def convert(record):
    raw = record.get("headers") or []
    headers = [{"key": raw[i], "value": raw[i + 1]} for i in range(0, len(raw) - 1, 2)]
    return {
        "topic": record["topic"],
        "key": record.get("key") if record.get("key") is not None else "",
        "value": record.get("payload") if record.get("payload") is not None else "",
        "headers": headers,
        "timestamp": record.get("ts"),
        "partition": record["partition"],
        "offset": record["offset"],
    }


def main():
    # UTF-8 both ways and LF line ends, whatever the console's code page (python -I ignores PYTHONIOENCODING).
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    records, topics, skipped = [], [], 0
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            record = json.loads(line)
        except json.JSONDecodeError:
            skipped += 1
            continue
        if not isinstance(record, dict) or "topic" not in record or "offset" not in record:
            print(f"kafka_capture: not a record: {line[:200]}", file=sys.stderr)
            return 1
        if record["topic"] not in topics:
            topics.append(record["topic"])
        records.append(convert(record))
    records.sort(key=lambda r: (topics.index(r["topic"]), r["partition"], r["offset"]))
    out = sys.stdout
    for record in records:
        out.write(json.dumps(record, ensure_ascii=False, separators=(",", ":")) + "\n")
    if skipped:
        print(f"kafka_capture: skipped {skipped} line(s) that were not JSON", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
