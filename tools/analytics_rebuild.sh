#!/usr/bin/env bash
# Spec game-analytics 2.5: rebuild the Analytics service's data from the fact topics. Every projection, view and board is
# derived from the facts of the three run topics and, since spec analytics-economy (4k), economy.facts and challenge.facts, so
# the database can be thrown away and replayed from the topics, which keep every fact (the older ones in S3, spec tiered-storage),
# or (--from-lake, spec data-lake DL11) from the fact archive and then the topics' rest:
#   1. stop Rpg.Analytics (the dev_stack.sh process, or the compose container of profile analytics),
#   2. reset its consumer groups to the earliest offsets (kafka-consumer-groups.sh --reset-offsets --to-earliest: <prefix>rpg-analytics,
#      <prefix>rpg-analytics-economy and <prefix>rpg-analytics-challenges; every group replays),
#   3. drop and recreate its database (rpg_analytics; DEV_STACK_DB=<name>: rpg_analytics_<name>),
#   4. delete its leaderboard keys (<prefix>analytics:lb:*), so no board outlives the data it came from,
#   5. with --from-lake: Rpg.Analytics --restore-from-lake fills the database from the lake and sets the groups' offsets behind it,
#   6. start it again the way it ran. It migrates the new database and reads every topic from its groups' offsets; the views
#      come out identical (6.3) and the first refresh rebuilds the boards (a read before that rebuilds its board on a miss).
#
#   tools/analytics_rebuild.sh [--from-lake] [--yes]      (asks before dropping unless --yes; DEV_STACK_DB as in tools/dev_stack.sh)
#
# Before anything is dropped it refuses, when the rebuild could not be complete: without --from-lake once a topic has lost its first
# facts (spec data-lake F11), when one could lose some, or when the S3 store does not give the older ones; with it unless tools/lake.sh check says the lake is complete.
# Local only: it works on the docker compose infra of infra/docker-compose.yml. Secrets come from infra/.env, never printed.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
state="$root/build/dev-stack"
compose=(docker compose -f "$root/infra/docker-compose.yml")
say() { echo "analytics_rebuild: $*"; }
die() { echo "analytics_rebuild: $*" >&2; exit 1; }

yes=0
from_lake=0
for arg in "$@"; do
	case $arg in
		--yes) yes=1 ;;
		--from-lake) from_lake=1 ;;
		*) die "unknown option $arg (usage: tools/analytics_rebuild.sh [--from-lake] [--yes])" ;;
	esac
done

if [[ -n ${DEV_STACK_DB:-} ]]; then
	[[ $DEV_STACK_DB =~ ^[a-z_][a-z0-9_]*$ ]] || die "DEV_STACK_DB is lower-case letters, digits and _ only"
	prefix="$DEV_STACK_DB."
else
	prefix=""
fi
database="rpg_analytics${DEV_STACK_DB:+_$DEV_STACK_DB}"
# Kafka:TopicPrefix + Analytics:ConsumerGroup, and the economy and challenge groups (AnalyticsConsumers, spec analytics-economy)
groups=("${prefix}rpg-analytics" "${prefix}rpg-analytics-economy" "${prefix}rpg-analytics-challenges")
keys="${prefix}analytics:lb:*"          # Analytics:RedisKeyPrefix + lb:

docker info > /dev/null 2>&1 || die "docker is not running"
for service in analytics-postgres kafka redis; do
	[[ $(docker inspect -f '{{.State.Health.Status}}' "rpg-$service-1" 2> /dev/null | tr -d '\r') == healthy ]] \
		|| die "$service is not running and healthy: start the stack first (tools/dev_stack.sh start)"
done

# Spec apache-kafka AK8: the Kafka CLI in the broker's container, without the broker's JVM flags (AK2). It exits 0 even when
# it refuses, so its output decides.
kafka_cli() {  # <tool> [args]
	local tool=$1; shift
	MSYS2_ARG_CONV_EXCL='/opt/kafka/' "${compose[@]}" exec -T -e KAFKA_OPTS= -e KAFKA_HEAP_OPTS=-Xmx256m kafka \
		timeout 60 "/opt/kafka/bin/$tool.sh" --bootstrap-server localhost:9092 "$@" < /dev/null 2>&1
}
# Can the rebuild be complete? Asked before anything is stopped or dropped.
if (( from_lake )); then
	[[ -f $root/infra/.env ]] || die "infra/.env is missing (copy infra/.env.example)"
	# A build of its own, of this source: an older one would not know --restore-from-lake and start as the service, and a running
	# Analytics locks the usual output.
	analytics="$root/build/analytics-restore"
	mkdir -p "$analytics"
	"$root/tools/watch.sh" --name rebuild-analytics --timeout 600 --log "$root/build/analytics-restore.log" -- \
		dotnet build "$root/src/Rpg.Analytics/Rpg.Analytics.csproj" -v q -o "$(cygpath -m "$analytics" 2> /dev/null || echo "$analytics")" \
		|| die "the analytics build failed (build/analytics-restore.log): nothing done"
	LAKE_ANALYTICS_DIR="$analytics" "$root/tools/lake.sh" check || die "the lake is not complete (above), so it cannot rebuild $database: nothing done"
else
	# The first offset counts the facts that are in S3 only (spec tiered-storage 2.3), so it is 0 for as long as nothing was deleted.
	offsets=$(kafka_cli kafka-get-offsets --time earliest) || die "could not read the topics' first offsets: nothing done"
	# Every line must be an offset: for a partition it cannot ask (no leader) the tool prints a message instead, and exits 0.
	unread=$(tr -d '\r' <<< "$offsets" | grep -vE '^[^: ]+:[0-9]+:[0-9]+$')
	[[ -z $unread ]] || die "Kafka did not tell every topic's first offset ($(head -1 <<< "$unread")): nothing done"
	expired=$(tr -d '\r' <<< "$offsets" | awk -F: -v prefix="$prefix" '
		BEGIN { n = split("run.actions run.facts run.verified economy.facts challenge.facts", names, " "); for (i = 1; i <= n; i++) facts[prefix names[i]] = 1 }
		($1 in facts) && $3 > 0 && !seen[$1]++ { printf "%s%s", sep, $1; sep = ", " }')
	[[ -z $expired ]] || die "the first facts of $expired are no longer in Kafka, a replay would lose them: use --from-lake. Nothing done"
	DEV_STACK_DB=${DEV_STACK_DB:-} "$root/tools/fact_topics.sh" check || die "facts could expire during the replay (tools/fact_topics.sh keep): nothing done"
	# Facts that are in S3 only: can the broker read them now? Offsets come from its own records, not from the store.
	local_offsets=$(kafka_cli kafka-get-offsets --time earliest-local) || die "could not read the topics' first offsets on the disk: nothing done"
	unread=$(tr -d '\r' <<< "$local_offsets" | grep -vE '^[^: ]+:[0-9]+:[0-9]+$')
	[[ -z $unread ]] || die "Kafka did not tell every topic's first offset on the disk ($(head -1 <<< "$unread")): nothing done"
	in_store=$(tr -d '\r' <<< "$local_offsets" | awk -F: -v prefix="$prefix" '
		BEGIN { n = split("run.actions run.facts run.verified economy.facts challenge.facts", names, " "); for (i = 1; i <= n; i++) facts[prefix names[i]] = 1 }
		($1 in facts) && $3 > 0 && !seen[$1]++ { print $1 ":" $2 }')
	if [[ -n $in_store ]]; then
		[[ $(docker inspect -f '{{.State.Health.Status}}' rpg-seaweedfs-1 2> /dev/null | tr -d '\r') == healthy ]] \
			|| die "the older facts are in the S3 store (seaweedfs), which is not running and healthy: nothing done"
		for first in $in_store; do   # one partition of each topic
			said=$(kafka_cli kafka-console-consumer --topic "${first%:*}" --partition "${first##*:}" --offset 0 --max-messages 1 --timeout-ms 30000)
			grep -q 'Processed a total of 1 messages' <<< "$said" || die "Kafka cannot read the first fact of ${first%:*} from the S3 store: nothing done"
		done
	fi
fi

if (( ! yes )); then
	read -r -p "Drop the database $database and replay every fact into it? [y/N] " answer
	[[ $answer == [yY]* ]] || die "nothing done"
fi

# 1. Stop it (the group must have no members for the seek).
alive() {
	local pid
	[[ -s $1 ]] || return 1
	pid=$(tr -d '\r\n ' < "$1")
	tasklist //FI "PID eq $pid" //NH 2> /dev/null | tr -d '\r' | grep -q " $pid "
}
ran=none
runs_on=$(tr -d '\r\n' < "$state/analytics.db" 2> /dev/null)   # <database>@<realm>, as dev_stack.sh writes it
if alive "$state/analytics.pid" && [[ ${runs_on%%@*} != "${DEV_STACK_DB:-default}" ]]; then
	say "the dev_stack.sh analytics runs on another database ($runs_on): left running"
elif alive "$state/analytics.pid"; then
	ran=dev-stack
	taskkill //F //T //PID "$(tr -d '\r\n ' < "$state/analytics.pid")" > /dev/null 2>&1 || true
	rm -f "$state/analytics.pid"
	say "stopped the dev_stack.sh analytics process"
elif [[ -z ${DEV_STACK_DB:-} && $(docker inspect -f '{{.State.Running}}' rpg-analytics-1 2> /dev/null | tr -d '\r') == true ]]; then
	ran=container
	"${compose[@]}" --profile analytics stop analytics > /dev/null 2>&1 || die "could not stop the analytics container"
	say "stopped the analytics container"
else
	say "analytics was not running (it is not started again)"
fi

# 2. From the first offset of every topic, for every group. Before the drop: it fails while an instance is still a member, and on the
#    old database it does no harm (the watermark skips what was applied). A group that never committed has nothing to seek (it starts at
#    the earliest).
for group in "${groups[@]}"; do
	described=$(kafka_cli kafka-consumer-groups --describe --group "$group") || die "could not describe the group $group"
	if grep -qE 'GroupIdNotFound|does not exist' <<< "$described"; then   # 4.4.0 says the first (spike); older CLIs the second
		say "the group $group has no offsets yet"
		continue
	fi
	for tries in $(seq 1 10); do   # a killed process stays a member until its session times out (10 s)
		reset=$(kafka_cli kafka-consumer-groups --reset-offsets --group "$group" --all-topics --to-earliest --execute) \
			&& ! grep -qE 'Error|Exception' <<< "$reset" && { tries=0; break; }
		sleep 2
	done
	if (( tries )); then
		die "resetting $group to the earliest offsets failed (is an analytics instance still a member?): $(grep -m1 -E 'Error|Exception' <<< "$reset")"
	fi
	say "reset the group $group to the start"
done

# 3. A new, empty database: the service migrates it on start.
"${compose[@]}" exec -T analytics-postgres psql -U analytics -d postgres -v ON_ERROR_STOP=1 \
	-c "DROP DATABASE IF EXISTS $database WITH (FORCE)" -c "CREATE DATABASE $database" < /dev/null > /dev/null \
	|| die "could not drop and recreate $database"
say "recreated the database $database"

# 4. The boards (and their empty markers).
deleted=$("${compose[@]}" exec -T redis sh -c "redis-cli --scan --pattern '$keys' | xargs -r redis-cli del | awk '{n += \$1} END {print n + 0}'" < /dev/null | tr -d '\r')
say "deleted ${deleted:-0} leaderboard keys ($keys)"

# 5. The lake first (spec data-lake DL9). If it stops, analytics stays stopped: the database holds only a part, and the next try of
#    this script recreates it.
if (( from_lake )); then
	(
		{ set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a   # never traced: secrets
		[[ -z ${DEV_STACK_DB:-} ]] || export "Kafka__TopicPrefix=$prefix"
		export "ConnectionStrings__Analytics=Host=127.0.0.1;Port=5433;Database=$database;Username=analytics;Password=${ANALYTICS_POSTGRES_PASSWORD:-}"
		export "Lake__AccessKey=${LAKE_ACCESS_KEY:-}" "Lake__SecretKey=${LAKE_SECRET_KEY:-}"
		export ASPNETCORE_ENVIRONMENT=Development Logging__LogLevel__Default=Warning
		cd "$analytics" && exec dotnet Rpg.Analytics.dll --restore-from-lake
	) || die "the restore from the lake failed (above). Analytics is left stopped: do not start it on $database, run this again"
fi

# 6. Start it again the way it ran.
case $ran in
	dev-stack)
		again=(start --no-build --no-worker)
		if (( from_lake )); then   # the restore's build migrated the database: the service must not be an older one
			"$root/tools/watch.sh" --name rebuild-analytics --timeout 600 --log "$root/build/analytics-restore.log" -- \
				dotnet build "$root/src/Rpg.Analytics/Rpg.Analytics.csproj" -v q \
				|| die "$database is restored, but the build to start analytics with failed (build/analytics-restore.log): start it with tools/dev_stack.sh start"
		fi
		[[ $runs_on != *@* ]] || again+=(--realm "${runs_on#*@}")
		[[ $(tr -d '\r\n' < "$state/analytics.site" 2> /dev/null) != on ]] || again+=(--dashboard)
		"$root/tools/dev_stack.sh" "${again[@]}" || die "dev_stack.sh could not start analytics" ;;
	container)
		again=(start); (( ! from_lake )) || again=(up -d --build --no-deps --wait)   # as above: the image of this source, and only its own
		"${compose[@]}" --profile analytics "${again[@]}" analytics > /dev/null 2>&1 || die "could not start the analytics container" ;;
	none) say "start it with tools/dev_stack.sh start (or docker compose --profile analytics up -d analytics): it goes on from there" ;;
esac
say "done: $( (( from_lake )) && echo "$database is restored from the lake, analytics reads the rest from Kafka" || echo "analytics replays every fact into $database")"
