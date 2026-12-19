#!/bin/sh
# Spec data-lake DL3, 3: the one-shot setup of the lake, run by compose's lake-init and by the tests: creates the bucket through
# the S3 API (so any S3 store works) and registers the connector (PUT: idempotent, a changed lake-sink.json is applied). Safe to
# run again. A task that failed while the store was away stays failed until someone restarts it (spec F2): this does, so starting the
# stack heals it, and it succeeds only once the sink runs. The credentials go to curl on stdin, never in a process's arguments.
set -eu
: "${AWS_ACCESS_KEY_ID:?set LAKE_ACCESS_KEY in infra/.env (see .env.example)}" "${AWS_SECRET_ACCESS_KEY:?set LAKE_SECRET_KEY in infra/.env (see .env.example)}"
store=${LAKE_STORE_URL:-http://seaweedfs:8333}
bucket=${LAKE_BUCKET:-rpg-lake}
connect=${LAKE_CONNECT_URL:-http://kafka-connect:8083}
config=${LAKE_SINK_CONFIG:-/lake/lake-sink.json}

quoted() { printf '%s' "$1" | sed 's/[\\"]/\\&/g'; }   # for curl's config: a backslash and a quote are special there

tries=0
while :; do
	status=$(printf 'user = "%s:%s"\n' "$(quoted "$AWS_ACCESS_KEY_ID")" "$(quoted "$AWS_SECRET_ACCESS_KEY")" \
		| curl -s -m 10 -o /tmp/answer -w '%{http_code}' -K - --aws-sigv4 aws:amz:us-east-1:s3 -X PUT "$store/$bucket" || true)
	case $status in
		200) echo "lake-init: created the bucket $bucket"; break ;;
		409) echo "lake-init: the bucket $bucket exists"; break ;;
	esac
	tries=$((tries + 1))
	if [ "$tries" -ge 30 ]; then echo "lake-init: the store did not create the bucket (HTTP $status)" >&2; cat /tmp/answer >&2 || true; exit 1; fi
	sleep 1
done

tries=0
while :; do
	status=$(curl -s -m 30 -o /tmp/answer -w '%{http_code}' -X PUT -H 'Content-Type: application/json' --data-binary "@$config" \
		"$connect/connectors/lake-sink/config" || true)
	case $status in
		200 | 201) echo "lake-init: registered the connector lake-sink"; break ;;
		400) echo "lake-init: Connect refuses lake-sink.json:" >&2; cat /tmp/answer >&2; exit 1 ;;
	esac
	tries=$((tries + 1))
	if [ "$tries" -ge 30 ]; then echo "lake-init: Connect did not take the connector (HTTP $status)" >&2; cat /tmp/answer >&2 || true; exit 1; fi
	sleep 2
done

# The sink is to run after a setup, also when someone had stopped it (the runbook of spec DL8). Right after a registration Connect
# answers 404 (no status yet) or 409 (rebalancing) for a moment.
ask() {  # METHOD PATH
	tries=0
	while :; do
		status=$(curl -s -m 30 -o /tmp/answer -w '%{http_code}' -X "$1" "$connect/connectors/lake-sink/$2" || true)
		case $status in
			200 | 202 | 204) return 0 ;;
		esac
		tries=$((tries + 1))
		if [ "$tries" -ge 30 ]; then echo "lake-init: Connect refused $1 $2 (HTTP $status)" >&2; cat /tmp/answer >&2 || true; exit 1; fi
		sleep 2
	done
}
ask PUT resume
ask POST "restart?includeTasks=true&onlyFailed=true"

checks=0
while :; do
	ask GET status
	states=$(grep -o '"state":"[A-Z_]*"' /tmp/answer | sort -u)
	if [ "$states" = '"state":"RUNNING"' ] && grep -q '"tasks":\[{' /tmp/answer; then echo "lake-init: lake-sink is running"; break; fi
	checks=$((checks + 1))
	if [ "$checks" -ge 60 ]; then echo "lake-init: lake-sink is not running:" >&2; cat /tmp/answer >&2; exit 1; fi
	sleep 1
done
