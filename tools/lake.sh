#!/usr/bin/env bash
# Spec data-lake: the fact archive (the S3 store and the Kafka Connect sink of compose profile lake).
#   tools/lake.sh check    is the lake complete? Reads every file of the five fact topics and compares them with the topics and the
#                          sink's offsets. Exit 0: complete; 1: not (each reason is printed); 2: Kafka or the store did not answer.
#   tools/lake.sh expire   the five fact topics keep 30 days from now on (DL14). Only when the sink runs, check passes, a rebuild from
#                          this lake was proven (the marker lake/proven.json, written by the e2e scenario lake_rebuild), and every
#                          service that reads them runs and has caught up (Economy, inbox, challenges, Analytics). Exit 1:
#                          refused, 2: failed. Kafka then deletes older facts for good: the lake is their only copy.
#   tools/lake.sh hold     every fact topic of every stack on the broker keeps its facts forever again: for when the lake or a
#                          reader is away. tools/dev_stack.sh start does it first, and expire again once everything is up.
#   tools/lake.sh hold --own   the same for this stack's topics only.
#   DEV_STACK_DB=<name>    that stack's topics, as in tools/dev_stack.sh (check, expire and hold --own).
# Local only: the compose infra of infra/docker-compose.yml. Secrets come from infra/.env and are never printed.
# check and expire need Rpg.Analytics built (tools/dev_stack.sh start builds it).
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
say() { echo "lake: $*"; }
die() { echo "lake: $*" >&2; exit 2; }
refuse() { echo "lake: $*: nothing changed" >&2; exit 1; }
facts=(run.actions run.facts run.verified economy.facts challenge.facts)
# Who reads the fact topics, "<consumer group>:<topic>" (FactRetentionTests); the sink's own group is the check's business.
readers=(rpg-economy-runs:run.verified rpg-economy-locks:run.facts rpg-economy-grants:challenge.facts
	rpg-challenges:run.verified rpg-inbox-economy:economy.facts rpg-inbox-challenges:challenge.facts
	rpg-analytics:run.actions rpg-analytics:run.facts rpg-analytics:run.verified
	rpg-analytics-economy:economy.facts rpg-analytics-challenges:challenge.facts)
keep_ms=2592000000   # 30 days (FactRetentionTests)

# The topics hold took their 30 days from, one a line, until expire gives them back: dev_stack.sh start then knows to do it.
held_file=${LAKE_HELD_FILE:-$root/build/dev-stack/lake-held}

command=${1:-}
case $command in
	check | expire | hold) ;;
	*) sed -n 2,14p "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
esac

# Spec apache-kafka AK8: the Kafka CLI in the broker's container, without the broker's JVM flags (AK2). It exits 0 even when it
# refuses, so what a change did is always read back.
kafka_cli() {  # <tool> <args>
	local tool=$1; shift
	MSYS2_ARG_CONV_EXCL='/opt/kafka/' docker compose -f "$root/infra/docker-compose.yml" exec -T -e KAFKA_OPTS= -e KAFKA_HEAP_OPTS=-Xmx256m kafka \
		timeout 60 /opt/kafka/bin/"$tool".sh --bootstrap-server localhost:9092 "$@" < /dev/null 2>&1 | tr -d '\r'
}
kafka_configs() { kafka_cli kafka-configs --entity-type topics "$@"; }
# Every fact topic on the broker with its retention.ms, "<topic> <ms>"; "default" without one of its own (the broker's).
# Fails when the tool said something else than topics (an error, with exit 0); a broker without topics says nothing.
retentions() {
	kafka_configs --describe | awk -v names="${facts[*]}" '
		function flush() { if (topic != "") print topic, ms; topic = "" }
		BEGIN { gsub(/[.]/, "[.]", names); gsub(/ /, "|", names); fact = "^([a-z_][a-z0-9_]*[.])?(" names ")$" }
		NF { said = 1 }
		/^Dynamic configs for topic / { flush(); topics = 1; if ($5 ~ fact) { topic = $5; ms = "default" } }
		topic != "" && $1 ~ /^retention[.]ms=/ { ms = substr($1, 14) }
		END { flush(); exit said && !topics }'
}
alter() {  # <topic> <ms>: no check here, the caller reads the result back
	kafka_configs --alter --entity-name "$1" --add-config "retention.ms=$2"
}

prefix=""
if [[ -n ${DEV_STACK_DB:-} ]]; then
	[[ $DEV_STACK_DB =~ ^[a-z_][a-z0-9_]*$ ]] || die "DEV_STACK_DB is lower-case letters, digits and _ only"
	prefix="$DEV_STACK_DB."
	export "Kafka__TopicPrefix=$prefix"
fi

if [[ $command == hold ]]; then
	case ${2:-} in
		"") only="" ;;
		--own) only=" ${facts[*]/#/$prefix} " ;;
		*) die "unknown option $2" ;;
	esac
	still() { awk -v only="$only" '$2 != "-1" && (only == "" || index(only, " " $1 " ")) {print $1}'; }   # those that expire
	before=$(retentions) || die "Kafka did not answer: the fact topics keep the retention they have"
	[[ -n $before ]] || exit 0   # no fact topic yet
	expiring=$(still <<< "$before")
	[[ -n $expiring ]] || exit 0
	mkdir -p "$(dirname "$held_file")"
	{ cat "$held_file" 2> /dev/null; echo "$expiring"; } | sort -u > "$held_file.new" && mv "$held_file.new" "$held_file"
	for topic in $expiring; do said=$(alter "$topic" -1); done
	after=$(retentions) || die "Kafka did not answer: are the fact topics held?"
	left=$(still <<< "$after" | xargs)
	[[ -z $left ]] || die "these fact topics still expire: $left ($said)"
	say "on hold, they keep every fact until tools/lake.sh expire: $(xargs <<< "$expiring")"
	exit 0
fi

[[ -f $root/infra/.env ]] || die "infra/.env is missing (copy infra/.env.example)"
{ _xtrace=$-; set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a   # never traced: secrets
export "Lake__AccessKey=${LAKE_ACCESS_KEY:-}" "Lake__SecretKey=${LAKE_SECRET_KEY:-}"
[[ $_xtrace == *x* ]] && set -x
analytics=${LAKE_ANALYTICS_DIR:-$root/src/Rpg.Analytics/bin/Debug/net10.0}   # tools/analytics_rebuild.sh has a build of its own
[[ -f $analytics/Rpg.Analytics.dll ]] || die "Rpg.Analytics is not built: dotnet build src/Rpg.Analytics"
(cd "$analytics" && ASPNETCORE_ENVIRONMENT=Development exec dotnet Rpg.Analytics.dll --lake-check)
checked=$?
[[ $command == expire ]] || exit $checked

# Spec data-lake DL13: no retention before the lake holds everything, is being fed, and was proven to rebuild Analytics.
case $checked in
	0) ;;
	1) refuse "the lake is not complete (above), so the topics must keep their facts" ;;
	*) die "the lake could not be checked (above): nothing changed" ;;
esac
# check passes on a quiet stack whose sink is gone; what comes next would not be archived.
# Without tasks the connector alone says RUNNING (as in lake-init.sh).
sink=$(curl -s -m 10 http://127.0.0.1:8083/connectors/lake-sink/status)
[[ $sink == *'"tasks":[{'* && $(grep -o '"state":"[A-Z_]*"' <<< "$sink" | sort -u) == '"state":"RUNNING"' ]] || refuse "the sink is not running (tools/dev_stack.sh start starts it)"
{ _xtrace=$-; set +x; } 2> /dev/null
quoted() { printf '%s' "$1" | sed 's/[\\"]/\\&/g'; }   # the credentials go to curl on stdin, as in lake-init.sh
marker=$(printf 'user = "%s:%s"\n' "$(quoted "$LAKE_ACCESS_KEY")" "$(quoted "$LAKE_SECRET_KEY")" | curl -s -m 20 -o /dev/null -w '%{http_code}' -K - \
	--aws-sigv4 aws:amz:us-east-1:s3 http://127.0.0.1:8333/rpg-lake/lake/proven.json)
[[ $_xtrace == *x* ]] && set -x
case $marker in
	200) ;;
	404) refuse "no rebuild from this lake was proven yet (no lake/proven.json): run tools/e2e.sh lake_rebuild" ;;
	*) die "the store did not say whether a rebuild was proven (HTTP $marker): nothing changed" ;;
esac

before=$(retentions) || die "Kafka did not answer: nothing changed"
# What expires before one of these has read it, it never sees (and only Analytics can be rebuilt from the lake). Running too: one that
# is away misses what comes next. A group that Kafka does not know (its service never ran, or was away so long that its offsets
# expired) has no rows and is refused as well.
groups=$(kafka_cli kafka-consumer-groups --describe --all-groups)
firsts=$(kafka_cli kafka-get-offsets --time earliest)
for reader in "${readers[@]}"; do
	group=$prefix${reader%%:*} topic=$prefix${reader#*:}
	[[ $'\n'$before == *$'\n'"$topic "* ]] || continue   # no such topic yet: nothing to read
	# Columns: GROUP TOPIC PARTITION CURRENT-OFFSET LOG-END-OFFSET LAG CONSUMER-ID; "-": nothing committed, or no consumer.
	# A partition without a fact left (its first offset is its end) has nothing to read, and may never have been committed.
	state=$(awk -v group="$group" -v topic="$topic" '
		NR == FNR { if (split($0, at, ":") == 3) first[at[1] ":" at[2]] = at[3]; next }
		$1 == group && $2 == topic { rows++; if ($7 == "-" || $7 == "") away++; if ($6 != "0" && $5 != first[topic ":" $3]) behind++ }
		END { print !rows ? "unknown" : away ? "away" : behind ? "behind" : "ok" }' <(echo "$firsts") <(echo "$groups"))
	case $state in
		ok) ;;
		behind) refuse "$group has not read all of $topic yet (try again in a minute; if it stays, see its service's log)" ;;
		away) refuse "$group is not running, it would miss facts of $topic (tools/dev_stack.sh start without leaving anything out)" ;;
		*) refuse "Kafka knows no position of $group on $topic: start its service and let it catch up" ;;
	esac
done
for name in "${facts[@]}"; do
	ms=$(awk -v topic="$prefix$name" '$1 == topic {print $2}' <<< "$before")
	if [[ -z $ms ]]; then say "$prefix$name does not exist yet: skipped"; continue; fi
	[[ $ms == "$keep_ms" ]] || said=$(alter "$prefix$name" "$keep_ms")
	ms=$(retentions | awk -v topic="$prefix$name" '$1 == topic {print $2}')
	[[ $ms == "$keep_ms" ]] || die "$prefix$name still keeps its facts as before (retention.ms=${ms:-unknown}): ${said:-}"
	say "$prefix$name keeps 30 days"
	[[ ! -f $held_file ]] || { grep -vxF "$prefix$name" "$held_file" > "$held_file.new"; mv "$held_file.new" "$held_file"; }
done
