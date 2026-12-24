#!/usr/bin/env bash
# Spec game-analytics 2.5, tiered-storage 10: rebuild the Analytics service's data from the fact topics, and keep the old data until
# the new is shown to be whole. Every projection, view and board is derived from the facts of the three run topics and, since spec
# analytics-economy (4k), economy.facts and challenge.facts, which keep every fact (the older ones in S3, spec tiered-storage):
#   1. stop Rpg.Analytics (the dev_stack.sh process, or the compose container of profile analytics) and note where the topics end,
#   2. reset its consumer groups to the earliest offsets (<prefix>rpg-analytics, <prefix>rpg-analytics-economy and
#      <prefix>rpg-analytics-challenges; every group replays),
#   3. rename its database (rpg_analytics; DEV_STACK_DB=<name>: rpg_analytics_<name>) to <database>_previous and create an empty one,
#   4. delete its leaderboard keys (<prefix>analytics:lb:*), so no board outlives the data it came from,
#   5. start it again the way it ran, and wait until it has read every topic up to the end noted in 1,
#   6. compare: every row of the old database must be in the new one, with no column emptied (RB3; not the values: new facts change
#      them). Then the old database is dropped. If anything is missing it is put back instead, and the script fails.
#
#   tools/analytics_rebuild.sh [--yes] [--accept-differences]      (DEV_STACK_DB as in tools/dev_stack.sh)
#     --yes                 does not ask first
#     --accept-differences  keeps the new database although rows or columns are missing (a code change that drops them on purpose)
#
# <database>_previous exists only while a rebuild is unfinished. If this script is cut off, run it again: it puts the old database
# back and stops there. Before anything is touched it refuses when the rebuild could not be complete: once a topic has lost its first
# facts, when one could lose some, when the S3 store does not give the older ones, or when Analytics is not running.
# Exit 0: rebuilt, or an old database put back after a cut-off run; 1: not rebuilt, the old database is in place (or the message says
# what is left to do). REBUILD_STALL_SECONDS (600): how long the replay may stand still.
# Local only: it works on the docker compose infra of infra/docker-compose.yml. Secrets come from infra/.env, never printed.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
state="$root/build/dev-stack"
compose=(docker compose -f "$root/infra/docker-compose.yml")
say() { echo "analytics_rebuild: $*"; }
die() { echo "analytics_rebuild: $*" >&2; exit 1; }

yes=0 accept=0
for arg in "$@"; do
	case $arg in
		--yes) yes=1 ;;
		--accept-differences) accept=1 ;;
		*) die "unknown option $arg (usage: tools/analytics_rebuild.sh [--yes] [--accept-differences])" ;;
	esac
done
stall=${REBUILD_STALL_SECONDS:-600}
[[ $stall =~ ^[0-9]+$ ]] || die "REBUILD_STALL_SECONDS is a number of seconds"

if [[ -n ${DEV_STACK_DB:-} ]]; then
	[[ $DEV_STACK_DB =~ ^[a-z_][a-z0-9_]*$ ]] || die "DEV_STACK_DB is lower-case letters, digits and _ only"
	# Its database would be another stack's marker; and Postgres cuts a name at 63 letters, so a long one would lose the marker.
	[[ ! $DEV_STACK_DB =~ (^|_)previous$ ]] || die "DEV_STACK_DB cannot be or end in 'previous': that names the old database of an unfinished rebuild"
	(( ${#DEV_STACK_DB} <= 40 )) || die "DEV_STACK_DB is too long for a rebuild (40 letters at most)"
	prefix="$DEV_STACK_DB."
else
	prefix=""
fi
database="rpg_analytics${DEV_STACK_DB:+_$DEV_STACK_DB}"
previous="${database}_previous"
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

# --- The service, its groups and its databases -----------------------------------------------------------------------
pg() {  # <database> [psql args]: as rows, tab separated
	local db=$1; shift
	"${compose[@]}" exec -T analytics-postgres psql -U analytics -d "$db" -v ON_ERROR_STOP=1 -qtA -F $'\t' "$@" < /dev/null | tr -d '\r'
}
exists() {  # <database>: 0 yes, 1 no; ends the script when Postgres does not answer, so that "no" is never a guess
	local found
	found=$(pg postgres -c "SELECT count(*) FROM pg_database WHERE datname = '$1'") && [[ $found =~ ^[01]$ ]] \
		|| die "analytics-postgres did not say whether the database $1 exists: run this script again"
	[[ $found == 1 ]]
}
rename_database() {  # <from> <to>: a rename needs a database without connections. 1: not renamed; 2: Postgres does not say
	local tries there
	for tries in 1 2 3 4 5; do
		pg postgres -c "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$1'" -c "ALTER DATABASE $1 RENAME TO $2" > /dev/null && return 0
		there=$(pg postgres -c "SELECT string_agg(datname, ' ') FROM pg_database WHERE datname IN ('$1', '$2')")   # renamed, and only the answer lost?
		[[ $there != "$2" ]] || return 0
		sleep 1
	done
	[[ " $there " == *" $1 "* ]] && return 1 || return 2
}
alive() {
	local pid
	[[ -s $1 ]] || return 1
	pid=$(tr -d '\r\n ' < "$1")
	tasklist //FI "PID eq $pid" //NH 2> /dev/null | tr -d '\r' | grep -q " $pid "
}
runs_on=$(tr -d '\r\n' < "$state/analytics.db" 2> /dev/null)   # <database>@<realm>, as dev_stack.sh writes it
running() {  # how Analytics runs on this database: dev-stack, container or none
	if alive "$state/analytics.pid" && [[ ${runs_on%%@*} == "${DEV_STACK_DB:-default}" ]]; then echo dev-stack
	elif [[ -z ${DEV_STACK_DB:-} && $(docker inspect -f '{{.State.Running}}' rpg-analytics-1 2> /dev/null | tr -d '\r') == true ]]; then echo container
	else echo none
	fi
}
stop_analytics() {
	case $(running) in
		dev-stack)
			taskkill //F //T //PID "$(tr -d '\r\n ' < "$state/analytics.pid")" > /dev/null 2>&1 || true
			rm -f "$state/analytics.pid"
			say "stopped the dev_stack.sh analytics process" ;;
		container)
			"${compose[@]}" --profile analytics stop analytics > /dev/null 2>&1 || { say "could not stop the analytics container"; return 1; }
			say "stopped the analytics container" ;;
	esac
}
start_analytics() {  # the way it ran
	case $ran in
		dev-stack)
			local again=(start --no-build --no-worker)
			[[ $runs_on != *@* ]] || again+=(--realm "${runs_on#*@}")
			[[ $(tr -d '\r\n' < "$state/analytics.site" 2> /dev/null) != on ]] || again+=(--dashboard)
			RPG_REBUILDING=1 "$root/tools/dev_stack.sh" "${again[@]}" ;;
		container) "${compose[@]}" --profile analytics start analytics > /dev/null 2>&1 ;;
		none) say "analytics was not running and is not started: tools/dev_stack.sh start" ;;
	esac
}
reset_groups() {  # From the first offset of every topic, for every group. It fails while an instance is still a member. A group that
	# never committed has nothing to seek (it starts at the earliest).
	local group described reset tries
	for group in "${groups[@]}"; do
		described=$(kafka_cli kafka-consumer-groups --describe --group "$group") || { say "could not describe the group $group"; return 1; }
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
			say "resetting $group to the earliest offsets failed (is an analytics instance still a member?): $(grep -m1 -E 'Error|Exception' <<< "$reset")"
			return 1
		fi
		say "reset the group $group to the start"
	done
}
delete_boards() {  # and their empty markers
	local deleted
	deleted=$("${compose[@]}" exec -T redis sh -c "redis-cli --scan --pattern '$keys' | xargs -r redis-cli del | awk '{n += \$1} END {print n + 0}'" < /dev/null | tr -d '\r')
	say "deleted ${deleted:-0} leaderboard keys ($keys)"
}

# The old database back in its place (10.2). The groups go to the start again: they are past facts that only the new database saw, and
# the old one's watermark skips what it has (spec data-retention DR6). Every step can be repeated: $previous goes only with the rename.
put_back() {
	local again="the old database is safe as $previous: run this script again to put it back"
	exists "$previous" || die "there is no $previous to put back: nothing done"
	# Before Analytics is stopped: without Kafka the groups cannot go back, and the old database would never read what it missed.
	local tries
	for tries in 1 2 3 4 5 0; do
		kafka_cli kafka-broker-api-versions > /dev/null && break   # as its healthcheck; what the topics are like does not matter here
		(( tries )) || die "Kafka does not answer, so nothing was put back and analytics still runs on the unfinished $database. Once Kafka is there: $again"
		sleep 2
	done
	stop_analytics || die "$again"
	reset_groups || die "analytics is stopped; $again"
	exists "$previous" || die "$previous is gone: nothing was dropped"   # never drop the one without the other
	pg postgres -c "DROP DATABASE IF EXISTS $database WITH (FORCE)" > /dev/null || die "could not drop the unfinished $database; $again"
	rename_database "$previous" "$database" || die "could not rename it; $again"
	say "put the old database back as $database"
	delete_boards
	start_analytics || die "the old database is back, but analytics did not start: tools/dev_stack.sh start"
}
give_up() {  # <why>
	say "$1: putting the old database back"
	put_back
	die "not rebuilt ($1); the old database is back. It reads the topics from their start for what it missed, so new facts wait while the S3 store is away"
}

# RB4: what is not compared as a table. processed_events is trimmed after 7 days, the parked tables have a rule of their own (below),
# the rest is bookkeeping.
not_compared="'processed_events', 'parked_events', 'economy_parked_events', 'challenge_parked_events', 'consumer_offsets', 'schema_migrations', 'view_refreshes'"
# Per table: its name, its key as an SQL array (a table without a primary key: the whole row), the names of its filled columns.
shape="SELECT quote_ident(c.relname),
	'ARRAY[' || string_agg(quote_ident(a.attname) || '::text', ',' ORDER BY a.attnum) FILTER (WHERE i.indrelid IS NULL OR a.attnum = ANY (i.indkey)) || ']',
	'array_remove(ARRAY[' || string_agg(format('CASE WHEN %I IS NOT NULL THEN %L END', a.attname, a.attname), ',' ORDER BY a.attnum) || '], NULL)'
	FROM pg_class c JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
	LEFT JOIN pg_index i ON i.indrelid = c.oid AND i.indisprimary
	WHERE c.relkind = 'r' AND c.relnamespace = 'public'::regnamespace AND c.relname NOT IN ($not_compared)
	GROUP BY c.relname ORDER BY c.relname"
match() {  # <table> <what its rows are> <a COPY of the old keys and filled columns> <the new ones, as k and f>: prints what is missing
	local found missing emptied examples empty_examples
	found=$("${compose[@]}" exec -T analytics-postgres sh -c 'set -o pipefail
		psql -U analytics -d "$1" -v ON_ERROR_STOP=1 -q -c "$2" | psql -U analytics -d "$3" -v ON_ERROR_STOP=1 -qtA -F "$(printf "\t")" -c "$4" -c "COPY was FROM STDIN" -c "$5"' compare \
		"$previous" "$3" "$database" "CREATE TEMP TABLE was (k text[], f text[])" \
		"SELECT count(*) FILTER (WHERE n.k IS NULL), count(*) FILTER (WHERE NOT n.f @> w.f),
			coalesce(array_to_string((array_agg(array_to_string(w.k, '/')) FILTER (WHERE n.k IS NULL))[1:5], ', '), ''),
			coalesce(array_to_string((array_agg(array_to_string(w.k, '/') || ' ' || array_to_string(ARRAY(SELECT unnest(w.f) EXCEPT SELECT unnest(n.f)), '+')) FILTER (WHERE NOT n.f @> w.f))[1:5], ', '), '')
			FROM was w LEFT JOIN ($4) n ON n.k = w.k" < /dev/null | tr -d '\r') || return 2
	missing=$(cut -f1 <<< "$found") emptied=$(cut -f2 <<< "$found") examples=$(cut -f3 <<< "$found") empty_examples=$(cut -f4 <<< "$found")
	[[ $missing =~ ^[0-9]+$ && $emptied =~ ^[0-9]+$ ]] || return 2
	(( missing == 0 )) || echo "$1: $missing $2 are missing ($examples)"
	(( emptied == 0 )) || echo "$1: $emptied $2 lost a column ($empty_examples)"
}
# RB3: prints a line per table that lost rows or columns. Exit 2: it could not compare.
compare() {
	local old new table key filled now_key now_filled found
	old=$(pg "$previous" -c "$shape") && new=$(pg "$database" -c "$shape") && [[ -n $old ]] || return 2
	while IFS=$'\t' read -r table key filled; do
		IFS=$'\t' read -r _ now_key now_filled < <(awk -F'\t' -v table="$table" '$1 == table' <<< "$new")
		if [[ $now_key != "$key" ]]; then   # the table is gone, or its key is another one: its rows cannot be matched
			found=$(pg "$previous" -c "SELECT count(*) FROM $table") || return 2
			(( found == 0 )) || echo "$table: $found rows, and the table is gone or has another primary key"
			continue
		fi
		match "$table" rows "COPY (SELECT $key, $filled FROM $table) TO STDOUT" "SELECT $key AS k, $now_filled AS f FROM $table" || return 2
	done <<< "$old"
	# A parked fact is nowhere else in the old database: the new one must have handled it, or parked it too. The two types it keeps
	# nothing of, not even a receipt, are left out (spec game-analytics G8).
	while read -r table; do
		match "$table" "parked facts" "COPY (SELECT ARRAY[event_id::text], ARRAY[]::text[] FROM $table WHERE type IS NULL OR type NOT IN ('ActionVerified', 'RunRejected')) TO STDOUT" \
			"SELECT ARRAY[event_id::text] AS k, ARRAY[]::text[] AS f FROM (SELECT event_id FROM processed_events UNION SELECT event_id FROM parked_events
				UNION SELECT event_id FROM economy_parked_events UNION SELECT event_id FROM challenge_parked_events) e" || return 2
	done <<< $'parked_events\neconomy_parked_events\nchallenge_parked_events'
}

# RB5: the topics' ends (<topic> <partition> <offset>), and how far the groups are.
fact_ends() {
	local ends
	# This stack's fact topics only: another topic without a leader is not its business.
	ends=$(kafka_cli kafka-get-offsets --time latest --topic "${prefix//./[.]}(run[.](actions|facts|verified)|economy[.]facts|challenge[.]facts)" | tr -d '\r') || return 1
	grep -qvE '^[^: ]+:[0-9]+:[0-9]+$' <<< "$ends" && return 1
	awk -F: -v prefix="$prefix" '
		BEGIN { n = split("run.actions run.facts run.verified economy.facts challenge.facts", names, " "); for (i = 1; i <= n; i++) facts[prefix names[i]] = 1 }
		($1 in facts) && $3 > 0 { print $1, $2, $3 }' <<< "$ends"
}
progress() {  # <ends>: "<facts read> <facts to read>"; each topic is read by one group
	local described
	described=$(for group in "${groups[@]}"; do kafka_cli kafka-consumer-groups --describe --group "$group" & done; wait)
	awk 'NR == FNR { if (NF == 3) { end[$1 " " $2] = $3; all += $3 }; next }
		(($2 " " $3) in end) && $4 ~ /^[0-9]+$/ { read += $4 < end[$2 " " $3] ? $4 : end[$2 " " $3] }
		END { print read + 0, all + 0 }' <(echo "$1") <(tr -d '\r' <<< "$described")
}
caught_up() {  # <ends>: 1 it stands still, 2 the service is gone
	local read all last=-1 moved=$SECONDS gone=0
	while true; do
		read -r read all < <(progress "$1")
		(( read < all )) || { say "read all $all facts"; return 0; }
		# Five times in a row: one failed question to Docker or Windows is no reason to throw a replay away.
		if [[ $(running) == none ]]; then gone=$((gone + 1)); else gone=0; fi
		(( gone < 5 )) || return 2
		if (( read > last )); then   # more than ever: a group whose offsets were not told counts as 0 for once
			say "read $read of $all facts"
			last=$read moved=$SECONDS
		elif (( SECONDS - moved >= stall )); then
			return 1
		fi
		sleep 2
	done
}

# One run at a time for a database: a second one would take the first one's old database for a cut-off run's. The lock of a run that was
# killed names a process that is gone.
mkdir -p "$state"
lock="$state/$database.rebuild.lock"
take_lock() { (set -o noclobber; echo $$ > "$lock") 2> /dev/null; }
if ! take_lock; then
	holder=$(tr -d '\r\n ' < "$lock" 2> /dev/null)
	# Empty: its owner is writing it. A dead run's lock is moved away first; if what was moved is not that one, another run was faster.
	[[ -n $holder ]] && ! kill -0 "$holder" 2> /dev/null || die "another rebuild of $database is running (if not: delete $lock): nothing done"
	mv "$lock" "$lock.$$" 2> /dev/null || die "another rebuild of $database has just started: nothing done"
	if [[ $(tr -d '\r\n ' < "$lock.$$") != "$holder" ]]; then
		mv -n "$lock.$$" "$lock"
		die "another rebuild of $database has just started: nothing done"
	fi
	rm -f "$lock.$$"
	take_lock || die "another rebuild of $database has just started: nothing done"
fi
trap '[[ $(cat "$lock" 2> /dev/null) != "$$" ]] || rm -f "$lock"' EXIT

# An unfinished rebuild first (10.2 step 1): put the old database back, and nothing else.
if exists "$previous"; then
	say "a rebuild was cut off: the old database is $previous"
	if (( ! yes )); then
		read -r -p "Put it back as $database, and drop the unfinished one? [y/N] " answer
		[[ $answer == [yY]* ]] || die "nothing done"
	fi
	ran=$(running)
	put_back
	say "done: the old database is back. Run this script again for a new rebuild"
	exit 0
fi

# Can the rebuild be complete? Asked before anything is stopped or dropped.
# The first offset counts the facts that are in S3 only (spec tiered-storage 2.3), so it is 0 for as long as nothing was deleted.
offsets=$(kafka_cli kafka-get-offsets --time earliest) || die "could not read the topics' first offsets: nothing done"
# Every line must be an offset: for a partition it cannot ask (no leader) the tool prints a message instead, and exits 0.
unread=$(tr -d '\r' <<< "$offsets" | grep -vE '^[^: ]+:[0-9]+:[0-9]+$')
[[ -z $unread ]] || die "Kafka did not tell every topic's first offset ($(head -1 <<< "$unread")): nothing done"
expired=$(tr -d '\r' <<< "$offsets" | awk -F: -v prefix="$prefix" '
	BEGIN { n = split("run.actions run.facts run.verified economy.facts challenge.facts", names, " "); for (i = 1; i <= n; i++) facts[prefix names[i]] = 1 }
	($1 in facts) && $3 > 0 && !seen[$1]++ { printf "%s%s", sep, $1; sep = ", " }')
[[ -z $expired ]] || die "the first facts of $expired are no longer in Kafka, a replay would lose them: nothing done"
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

ran=$(running)
[[ $ran != none ]] || die "analytics is not running on $database, and without it nothing is replayed: start it first (tools/dev_stack.sh start): nothing done"

if (( ! yes )); then
	read -r -p "Replay every fact into a new $database (the old one is kept until the new one is whole)? [y/N] " answer
	[[ $answer == [yY]* ]] || die "nothing done"
fi

# 1, 2. On the old database a reset does no harm: the watermark skips what was applied.
not_yet() {
	start_analytics || die "$1: not rebuilt, the database was not touched. Analytics did not start again and is stopped: tools/dev_stack.sh start"
	die "$1: not rebuilt, the database was not touched"
}
stop_analytics || die "nothing done"
ends=$(fact_ends) || not_yet "Kafka did not tell where the topics end"
reset_groups || not_yet "the groups could not be reset"

# 3. From here on the old database is $previous, until it is dropped (6) or put back.
rename_database "$database" "$previous"
case $? in
	1) not_yet "could not rename $database" ;;
	2) die "Postgres does not say whether $database was renamed to $previous, and analytics is stopped: run this script again" ;;
esac
say "kept the old database as $previous (if this is cut off: run this script again)"
pg postgres -c "CREATE DATABASE $database" > /dev/null || give_up "could not create a new $database"

# 4, 5. The service migrates the new database on start.
delete_boards
start_analytics || give_up "analytics did not start"
say "analytics replays every fact into $database"
caught_up "$ends"
case $? in
	1) give_up "the replay stood still for $stall seconds" ;;
	2) give_up "analytics stopped during the replay" ;;
esac

# 6.
differences=$(compare) || give_up "the two databases could not be compared"
if [[ -n $differences ]]; then
	say "the new database lacks what the old one has:"
	sed 's/^/  /' <<< "$differences"
	(( accept )) || give_up "facts are missing, or the code no longer keeps them (then: --accept-differences)"
	say "kept the new one (--accept-differences)"
fi
pg postgres -c "DROP DATABASE IF EXISTS $previous WITH (FORCE)" > /dev/null || die "rebuilt, but could not drop $previous: drop it by hand, or the next run puts it back"
say "done: $database is rebuilt, the old one is dropped"
