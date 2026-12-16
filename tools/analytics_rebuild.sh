#!/usr/bin/env bash
# Spec game-analytics 2.5: rebuild the Analytics service's data from the fact topics. Every projection, view and board is
# derived from the fact topics (kept forever, G3): the three run topics and, since spec analytics-economy (4k),
# economy.facts and challenge.facts, so the database can be thrown away and replayed:
#   1. stop Rpg.Analytics (the dev_stack.sh process, or the compose container of profile analytics),
#   2. drop and recreate its database (rpg_analytics; DEV_STACK_DB=<name>: rpg_analytics_<name>),
#   3. reset its consumer groups to the earliest offsets (kafka-consumer-groups.sh --reset-offsets --to-earliest: <prefix>rpg-analytics,
#      <prefix>rpg-analytics-economy and <prefix>rpg-analytics-challenges; the database is dropped, so every group replays),
#   4. delete its leaderboard keys (<prefix>analytics:lb:*), so no board outlives the data it came from,
#   5. start it again the way it ran. It replays every topic from offset 0 and migrates the new database; the views
#      come out identical (6.3) and the first refresh rebuilds the boards (a read before that rebuilds its board on a miss).
#
#   tools/analytics_rebuild.sh [--yes]      (asks before dropping unless --yes; DEV_STACK_DB as in tools/dev_stack.sh)
#
# Local only: it works on the docker compose infra of infra/docker-compose.yml. Secrets come from infra/.env, never printed.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
state="$root/build/dev-stack"
compose=(docker compose -f "$root/infra/docker-compose.yml")
say() { echo "analytics_rebuild: $*"; }
die() { echo "analytics_rebuild: $*" >&2; exit 1; }

yes=0
for arg in "$@"; do
	case $arg in
		--yes) yes=1 ;;
		*) die "unknown option $arg (usage: tools/analytics_rebuild.sh [--yes])" ;;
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
if alive "$state/analytics.pid" && [[ $(cat "$state/analytics.db" 2> /dev/null) != "${DEV_STACK_DB:-default}" ]]; then
	say "the dev_stack.sh analytics runs on another database ($(cat "$state/analytics.db" 2> /dev/null)): left running"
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

# 2. A new, empty database: the service migrates it on start.
"${compose[@]}" exec -T analytics-postgres psql -U analytics -d postgres -v ON_ERROR_STOP=1 \
	-c "DROP DATABASE IF EXISTS $database WITH (FORCE)" -c "CREATE DATABASE $database" < /dev/null > /dev/null \
	|| die "could not drop and recreate $database"
say "recreated the database $database"

# 3. From the first offset of every topic, for every group. A group that never committed has nothing to seek (it starts at
#    the earliest).
#    Spec apache-kafka AK8: the Kafka CLI in the broker's container, without the broker's JVM flags (AK2). It exits 0 even when
#    it refuses, so its output decides.
kafka_cli() {  # <tool> [args]
	local tool=$1; shift
	MSYS2_ARG_CONV_EXCL='/opt/kafka/' "${compose[@]}" exec -T -e KAFKA_OPTS= -e KAFKA_HEAP_OPTS=-Xmx256m kafka \
		timeout 60 "/opt/kafka/bin/$tool.sh" --bootstrap-server localhost:9092 "$@" < /dev/null 2>&1
}
for group in "${groups[@]}"; do
	described=$(kafka_cli kafka-consumer-groups --describe --group "$group") || die "could not describe the group $group"
	if grep -qE 'GroupIdNotFound|does not exist' <<< "$described"; then   # 4.4.0 says the first (spike); older CLIs the second
		say "the group $group has no offsets yet"
		continue
	fi
	reset=$(kafka_cli kafka-consumer-groups --reset-offsets --group "$group" --all-topics --to-earliest --execute)
	if [[ $? -ne 0 ]] || grep -qE 'Error|Exception' <<< "$reset"; then
		die "resetting $group to the earliest offsets failed (is an analytics instance still a member?): $(grep -m1 -E 'Error|Exception' <<< "$reset")"
	fi
	say "reset the group $group to the start"
done

# 4. The boards (and their empty markers).
deleted=$("${compose[@]}" exec -T redis sh -c "redis-cli --scan --pattern '$keys' | xargs -r redis-cli del | awk '{n += \$1} END {print n + 0}'" < /dev/null | tr -d '\r')
say "deleted ${deleted:-0} leaderboard keys ($keys)"

# 5. Start it again the way it ran.
case $ran in
	dev-stack) "$root/tools/dev_stack.sh" start --no-build --no-worker || die "dev_stack.sh could not start analytics" ;;
	container) "${compose[@]}" --profile analytics start analytics > /dev/null 2>&1 || die "could not start the analytics container" ;;
	none) say "start it with tools/dev_stack.sh start (or docker compose --profile analytics up -d analytics): it replays from the start" ;;
esac
say "done: analytics replays every fact into $database"
