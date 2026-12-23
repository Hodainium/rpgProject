#!/bin/sh
# Spec tiered-storage TS3: the one-shot setup of the object store, run by compose's store-init and by the tests: creates the broker's
# bucket through the S3 API (so any S3 store works). Safe to run again. The broker does not wait for it: without the bucket its
# uploads fail and are retried, and nothing leaves its disk (F1, F4). The credentials go to curl on stdin, never in its arguments.
set -eu
: "${AWS_ACCESS_KEY_ID:?set STORE_ACCESS_KEY in infra/.env (see .env.example)}" "${AWS_SECRET_ACCESS_KEY:?set STORE_SECRET_KEY in infra/.env (see .env.example)}"
store=${STORE_URL:-http://seaweedfs:8333}
bucket=${STORE_BUCKET:-rpg-kafka}

quoted() { printf '%s' "$1" | sed 's/[\\"]/\\&/g'; }   # for curl's config: a backslash and a quote are special there

tries=0
while :; do
	status=$(printf 'user = "%s:%s"\n' "$(quoted "$AWS_ACCESS_KEY_ID")" "$(quoted "$AWS_SECRET_ACCESS_KEY")" \
		| curl -s -m 10 -o /tmp/answer -w '%{http_code}' -K - --aws-sigv4 aws:amz:us-east-1:s3 -X PUT "$store/$bucket" || true)
	case $status in
		200) echo "store-init: created the bucket $bucket"; exit 0 ;;
		409) echo "store-init: the bucket $bucket exists"; exit 0 ;;
	esac
	tries=$((tries + 1))
	if [ "$tries" -ge 30 ]; then echo "store-init: the store did not create the bucket (HTTP $status)" >&2; cat /tmp/answer >&2 || true; exit 1; fi
	sleep 1
done
