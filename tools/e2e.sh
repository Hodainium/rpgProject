#!/usr/bin/env bash
# End-to-end harness (spec dev-tools E1-E7): the real Rpg.Gateway, Rpg.GameServerApi (Runs) and the real game, headless, on
# throwaway state, driven by committed scenario scripts. Spec api-gateway 6.4: the game talks to the scenario's gateway on the
# scenario's port (5100 + index); Runs listens on 5700 + index, where the internal callers (Economy, the worker) reach it.
#   tools/e2e.sh [scenario ...] [--keep] [-j N]      (default: every client-godot/tests/e2e/*.txt, N = 4)
#   tools/e2e.sh --check                             (no Docker: lists and validates the scenarios, finds the tools)
# Per scenario: a fresh Postgres database e2e_<stamp>_<scenario>, index 1-15 of the gateway's and of Economy's Redis, a server on its own port
# (Development; the test seed secret; players are accounts of the local Keycloak's test realm rpg-test, spec player-auth A6;
# only the live ruleset version
# accepted; plus the scenario's "#! env K=V" lines) and a Kafka topic prefix and consumer groups of its own
# (e2e_<stamp>_<scenario>., 4 partitions: spec kafka-jobs 6, so parallel scenarios never consume each other's verify jobs),
# then dev_run.tscn --server --player e2e-<scenario> --roles economy-admin,ops-admin --control <folder> (the test account is
# created in rpg-test on first use, with the admin roles a scenario's `server reward` needs), then the scenario's .sql (every line returns t),
# .metrics (every line is a regex the final Runs /metrics scrape matches; "! <regex>": nothing may match), .gateway-metrics (the same
# for the gateway's /metrics: presence, rate limits, the proxied requests; spec api-gateway 6.4) and .worker-metrics (the same for
# the verifier worker's /metrics). Fault steps (`e2e <action>` in a script) reach the control loop here: server-stop and
# server-start (the gateway and Runs together: the game reaches nothing, as before spec api-gateway), api-stop and api-start (Runs
# alone, behind a running gateway), gateway-stop and gateway-start, runs-hold (Runs' run writes held up 10 s: a slow start),
# redis-flush, worker-start, worker-stop (a kill), tamper-battle (spec battle-verify 6), tamper-genesis (spec run-verify 4 F23), tamper-conditions (spec run-verify 4 F15), tamper-wave (spec floor-rooms 5), analytics-stop and analytics-start (spec game-analytics F6; a "#! analytics" scenario), challenges-stop and challenges-start (spec challenges F10; a "#! challenges" scenario), tamper-snapshot-ids (spec hash-id-lists H11), compact (spec data-retention 6.5: the final runs aged past RunCompactAfter, then waits up to 60 s until retention compacted them; set Retention__Interval), kafka-stop and
# kafka-start (spec kafka-jobs F3, acceptance scenario 3: the shared Kafka container is stopped, and started again;
# start returns once the scenario's outbox has drained into it; run such a scenario alone, other scenarios share the
# broker), keycloak-stop and keycloak-start (spec player-auth 6.4: the shared Keycloak container is stopped while the
# players' tokens are valid, and started again; start returns once it is healthy; run such a scenario alone too). A
# "#! worker" line starts the
# verifier worker (the real headless Godot per job, on the fixtures content) with the server; without it a scenario
# starts the worker itself with `e2e worker-start`. A "#! content real" line runs the game and the worker on the real
# res://content/ instead of the fixtures (the worker may load the content folders at any time).
# Spec game-analytics 6.4: a "#! analytics" line also runs Rpg.Analytics for the scenario (its own database e2e_<stamp>_<scenario>
# on analytics-postgres, the scenario's topic prefix, views refreshed every 2 s); its .analytics-sql lines (selects against
# that database, each retried until it returns t or 90 s pass; spec analytics-economy 6.4: a "{economy:<select>}" in a line is
# replaced by that select's one value from the scenario's Economy database, read again on every retry) are checked after the
# script, and the scenario's facts on
# run.actions, run.facts and run.verified are written to facts.jsonl (the golden stream's capture).
# Spec live-dashboard 6.5: its .analytics-http lines ("<path> :: <python expression>", or "@wait <s>") are checked after the script
# against the scenario's Analytics over HTTP, signed in as the dashboard is (PKCE at the rpg-dashboard client, as the scenario's
# player, whose ops-admin role reads every dashboard route): tools/e2e_analytics_http.py, each line retried for 90 s.
# Spec economy-split PR 4b: every scenario also runs Rpg.EconomyApi (its own database e2e_<stamp>_<scenario> on economy-postgres,
# port 5400 + index, the scenario's topic prefix and its index of economy-redis; the seed reward rules, and with "#! cards" the demo catalog);
# the gateway routes the economy paths to it and Runs asks it at every run start. "#! env K=V" lines go to Runs, Economy and the
# gateway (settlement and monitor settings are Economy's too; rate limits and presence the gateway's). Its .economy-sql lines (selects against Economy's database, retried like .sql) and
# .economy-metrics lines (regexes against Economy's /metrics) are checked after the script; `e2e economy-stop` and
# `e2e economy-start` stop and start it (spec economy-split F10). Spec economy-split PR 5: .economy-facts lines ("<FactType> <n>")
# need at least n messages of that type on the scenario's economy.facts (read with kcat, retried for 30 s: nothing consumes it yet).
# Spec player-inbox 3.7: a "#! inbox" line also runs Rpg.Inbox for the scenario (its own database e2e_<stamp>_<scenario> on
# inbox-postgres, port 5500 + index, the scenario's topic prefix); its .inbox-sql lines (selects against that database, retried
# like .sql) are checked after the script; `e2e inbox-stop` and `e2e inbox-start` stop and start it (F9). Every scenario's gateway
# points at its own Inbox port, so without "#! inbox" the inbox paths answer 503 1501 and never reach a dev Inbox on :5500.
# Spec challenges 6: a "#! challenges" line also runs Rpg.Challenges for the scenario (its own database e2e_<stamp>_<scenario> on
# challenges-postgres, port 5600 + index, the scenario's topic prefix), seeded with the fixtures' catalog
# (tests/fixtures/challenges/catalog.json, or the scenario's own <scenario>.challenges-catalog.json beside it: spec
# analytics-economy 6.4, a catalog over the demo content) and the reward rule of infra/challenges/reward_rules.json; its
# .challenges-sql lines are checked after the script; `e2e challenges-stop` and `e2e challenges-start` stop and start it (F10). Without the line the
# challenge paths answer 503 1501.
# Spec observability 6.3: a "#! traces" line makes every service of the scenario send its spans to Tempo (started on
# 127.0.0.1:3200 if it is not up; compose profile observability); its .traces lines ("<service.name> <span name>", or
# "... >= <n>", n a number or "steps", the run's verified steps, with an optional "+k") must each appear in the traces of the scenario's runs (tools/trace_check.py: a TraceQL search by rpg.run_id,
# linked traces followed one hop; retried for 90 s), the report in traces.txt.
# --check also runs tools/analytics_rebuild.sh against a stand-in for docker: what it must refuse, and when it
#   drops the old database or puts it back (spec tiered-storage 2.3, 10.5).
# Output in build/e2e/<stamp>/<scenario>/; one "ok|FAIL <scenario>" line each. Exit 0 all ok, 1 any failure (incl.
# infra down), 124 a stalled Godot. Never touches the dev database, Redis index 0 or user://game_main.cfg.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
godot=${GODOT:-/h/Godot/Godot_v4.7.2-stable_mono_win64_console.exe}
scenarios_dir="$root/client-godot/tests/e2e"
# Spec observability: the Docker CLI (compose included) exports its own spans when OTEL_EXPORTER_OTLP_ENDPOINT is set, which
# is exported here for our services; its span names carry container ids. An empty value turns it off, so Tempo holds only
# the services' traces.
docker() { OTEL_EXPORTER_OTLP_ENDPOINT= command docker "$@"; }
compose=(docker compose -f "$root/infra/docker-compose.yml")
seed_secret="e2e-floor-seed-secret-0123456789abcdef"
authority="http://127.0.0.1:8080/realms/rpg-test"
jobs=4; keep=0; check=0; picked=()
while [[ $# -gt 0 ]]; do
	case $1 in
		--keep) keep=1; shift ;;
		--check) check=1; shift ;;
		-j) jobs=$2; shift 2 ;;
		-*) echo "e2e.sh: unknown option $1" >&2; exit 2 ;;
		*) picked+=("$1"); shift ;;
	esac
done
(( jobs >= 1 && jobs <= 15 )) || { echo "e2e.sh: -j takes 1 to 15 (Redis indexes 1-15)" >&2; exit 2; }
if (( ${#picked[@]} == 0 )); then
	for file in "$scenarios_dir"/*.txt; do picked+=("$(basename "$file" .txt)"); done
fi

# --- Validation (also --check) ---------------------------------------------------------------------------------------
problems=0
validate() {  # <scenario>
	local name=$1 file="$scenarios_dir/$1.txt" line
	[[ -f $file ]] || { echo "e2e.sh: no scenario $file"; problems=$((problems + 1)); return; }
	[[ $name =~ ^[a-z0-9_]+$ ]] || { echo "e2e.sh: $name: scenario names are lower case, digits and _"; problems=$((problems + 1)); }
	while IFS= read -r line || [[ -n $line ]]; do
		line=${line%$'\r'}
		if [[ $line == "#! "* && ! $line =~ ^#!\ (worker-)?env\ [A-Za-z_][A-Za-z0-9_]*=.*$ && $line != "#! worker" && $line != "#! worker-stub" && $line != "#! content real" && $line != "#! cards" && $line != "#! analytics" && $line != "#! inbox" && $line != "#! challenges" && $line != "#! traces" ]]; then
			echo "e2e.sh: $name: bad directive '$line' (only '#! env KEY=VALUE', '#! worker', '#! worker-stub', '#! worker-env KEY=VALUE' , '#! content real', '#! cards', '#! analytics', '#! inbox', '#! challenges' and '#! traces')"; problems=$((problems + 1))
		fi
	done < "$file"
	local sql_file
	for sql_file in "$scenarios_dir/$name.sql" "$scenarios_dir/$name.economy-sql" "$scenarios_dir/$name.analytics-sql" "$scenarios_dir/$name.inbox-sql" "$scenarios_dir/$name.challenges-sql"; do
		[[ -f $sql_file ]] || continue
		while IFS= read -r line || [[ -n $line ]]; do
			line=${line%$'\r'}
			[[ -z $line ]] && continue
			[[ $line == *";"* ]] && { echo "e2e.sh: $(basename "$sql_file"): one statement per line, no ';': $line"; problems=$((problems + 1)); }
			[[ ${line,,} == select* ]] || { echo "e2e.sh: $(basename "$sql_file"): only select queries: $line"; problems=$((problems + 1)); }
		done < "$sql_file"
	done
	if [[ -f $scenarios_dir/$name.economy-facts ]]; then
		while IFS= read -r line || [[ -n $line ]]; do
			line=${line%$'\r'}
			[[ -z $line || $line =~ ^[A-Za-z]+\ [0-9]+$ ]] || { echo "e2e.sh: $name.economy-facts: lines are '<FactType> <count>': $line"; problems=$((problems + 1)); }
		done < "$scenarios_dir/$name.economy-facts"
	fi
	if [[ -f $scenarios_dir/$name.analytics-http ]] && ! grep -qE '^#! analytics' "$file"; then
		echo "e2e.sh: $name: has .analytics-http but no '#! analytics' line"; problems=$((problems + 1))
	fi
	if [[ -f $scenarios_dir/$name.analytics-sql ]] && ! grep -qE '^#! analytics' "$file"; then
		echo "e2e.sh: $name: has .analytics-sql but no '#! analytics' line"; problems=$((problems + 1))
	fi
	if [[ -f $scenarios_dir/$name.inbox-sql ]] && ! grep -qE '^#! inbox' "$file"; then
		echo "e2e.sh: $name: has .inbox-sql but no '#! inbox' line"; problems=$((problems + 1))
	fi
	if [[ -f $scenarios_dir/$name.challenges-sql ]] && ! grep -qE '^#! challenges' "$file"; then
		echo "e2e.sh: $name: has .challenges-sql but no '#! challenges' line"; problems=$((problems + 1))
	fi
	if grep -qE '^e2e challenges-(stop|start)' "$file" && ! grep -qE '^#! challenges' "$file"; then
		echo "e2e.sh: $name: stops or starts Challenges but has no '#! challenges' line"; problems=$((problems + 1))
	fi
	if [[ -f $scenarios_dir/$name.traces ]] && ! grep -qE '^#! traces' "$file"; then
		echo "e2e.sh: $name: has .traces but no '#! traces' line"; problems=$((problems + 1))
	fi
	if [[ -f $scenarios_dir/$name.worker-metrics ]] && ! grep -qE '^#! worker(-stub)?$|e2e worker-start' "$file"; then
		echo "e2e.sh: $name: has .worker-metrics but never starts the worker"; problems=$((problems + 1))
	fi
}
for name in "${picked[@]}"; do validate "$name"; done
if (( ! check )) && (( ${#picked[@]} > 1 )); then
	for name in "${picked[@]}"; do  # a scenario that stops a shared container (`e2e kafka-stop`, `keycloak-stop`) runs alone
		grep -qE '^e2e (kafka|keycloak)-stop' "$scenarios_dir/$name.txt" 2>/dev/null \
			&& { echo "e2e.sh: $name stops a shared container (Kafka or Keycloak): run it alone"; problems=$((problems + 1)); }
	done
fi
for tool in "$godot" dotnet docker curl; do
	command -v "$tool" > /dev/null 2>&1 || [[ -x $tool ]] || { echo "e2e.sh: $tool not found"; problems=$((problems + 1)); }
done
# Spec tiered-storage 2.3, 10.5: analytics_rebuild.sh refuses, before it touches anything, when a rebuild could not be complete; it
# drops the old database only after the comparison, and puts it back otherwise. Each case runs a copy of the script in a folder of its
# own, with stand-ins for docker, tasklist, taskkill and dev_stack.sh: nothing real can be stopped or dropped. The stand-in keeps the
# names of the databases in dbs and notes every change in calls.
rebuild_case() {  # <folder> <says> <databases after> <changes, a pattern> [NAME=value ...] [-- arguments]
	local dir=$1 says=$2 left=$3 changes=$4 said code vars=() args=(--yes)
	shift 4
	while (( $# )); do [[ $1 == -- ]] && { shift; args+=("$@"); break; }; vars+=("$1"); shift; done
	mkdir -p "$dir/bin" "$dir/tools" "$dir/build/dev-stack"
	cp "$root/tools/analytics_rebuild.sh" "$root/tools/fact_topics.sh" "$dir/tools/"
	cat > "$dir/bin/docker" <<-'STUB'
		#!/usr/bin/env bash
		all="$*"
		name() { local rest=${all##*"$1 "}; echo "${rest%%[ \']*}"; }
		note() { echo "$*" >> "$STUB/calls"; }
		case "$all" in
			info) ;;
			inspect*Health*seaweedfs*) echo "${STUB_STORE:-healthy}" ;;
			inspect*Health*) echo healthy ;;
			inspect*) echo false ;;
			*kafka-console-consumer*) echo "Processed a total of ${STUB_READ:-1} messages" ;;
			*kafka-topics*--describe*) echo "Topic: selfcheck.run.facts TopicId: x PartitionCount: 1 ReplicationFactor: 1 Configs: ${STUB_CONFIGS-local.retention.ms=1000,retention.ms=-1}" ;;
			*earliest-local*) echo "${STUB_LOCAL:-selfcheck.run.facts:0:9}" ;;
			*kafka-get-offsets*latest*) echo selfcheck.run.facts:0:20 ;;
			*kafka-get-offsets*) echo "${STUB_OFFSETS:-selfcheck.run.facts:0:0}" ;;
			*kafka-consumer-groups*--reset-offsets*) note "reset" ;;
			*kafka-consumer-groups*"--group selfcheck.rpg-analytics") echo "selfcheck.rpg-analytics selfcheck.run.facts 0 ${STUB_AT:-20} 20 0" ;;
			*kafka-consumer-groups*) echo "GroupIdNotFoundException" ;;
			*"FROM pg_database WHERE datname IN "*) paste -sd ' ' "$STUB/dbs" ;;
			*"FROM pg_database WHERE datname = "*) all=${all//\'/}; grep -cx "$(name 'datname =')" "$STUB/dbs" || true ;;
			*"ALTER DATABASE"*) from=$(name "ALTER DATABASE") to=$(name "RENAME TO")
				grep -qx "$from" "$STUB/dbs" || exit 1
				note "rename $from"; sed -i "s/^$from\$/$to/" "$STUB/dbs"; [[ -z ${STUB_DEAF:-} ]] ;;
			*"CREATE DATABASE"*) note create; name "CREATE DATABASE" >> "$STUB/dbs" ;;
			*"DROP DATABASE"*) gone=$(name "IF EXISTS"); note "drop $gone"; sed -i "/^$gone\$/d" "$STUB/dbs" ;;
			*pg_attribute*) printf 'runs\tkey\tfilled\n' ;;
			*"COPY was FROM STDIN"*"FROM processed_events"*) printf '%b\n' "${STUB_PARKED:-0\t0\t\t}" ;;
			*"COPY was FROM STDIN"*) note compare; printf '%b\n' "${STUB_FOUND:-0\t0\t\t}" ;;
			*kafka-broker-api-versions*) [[ -z ${STUB_KAFKA_GONE:-} ]] ;;
			*) note "unexpected: $all"; exit 1 ;;
		esac
	STUB
	printf '#!/usr/bin/env bash\ncat "$STUB/build/dev-stack/analytics.pid" 2> /dev/null | sed "s/.*/ & /"\n' > "$dir/bin/tasklist"
	printf '#!/usr/bin/env bash\necho stop >> "$STUB/calls"\n' > "$dir/bin/taskkill"
	printf '#!/usr/bin/env bash\necho start >> "$STUB/calls"\n[[ -n ${STUB_DIES:-} ]] || echo 77 > "$STUB/build/dev-stack/analytics.pid"\n' > "$dir/tools/dev_stack.sh"
	chmod +x "$dir"/bin/* "$dir"/tools/*
	echo 77 > "$dir/build/dev-stack/analytics.pid"
	echo selfcheck@rpg-test > "$dir/build/dev-stack/analytics.db"
	: > "$dir/calls"
	echo rpg_analytics_selfcheck > "$dir/dbs"
	[[ " ${vars[*]-} " != *" STUB_UNFINISHED=1 "* ]] || echo 999999 > "$dir/build/dev-stack/rpg_analytics_selfcheck.rebuild.lock"   # its run was killed
	[[ " ${vars[*]-} " != *" STUB_UNFINISHED=1 "* ]] || echo rpg_analytics_selfcheck_previous >> "$dir/dbs"
	[[ " ${vars[*]-} " != *" STUB_LOCK="* ]] || echo $$ > "$dir/build/dev-stack/rpg_analytics_selfcheck.rebuild.lock"
	[[ " ${vars[*]-} " != *" STUB_STOPPED=1 "* ]] || rm "$dir/build/dev-stack/analytics.pid"
	said=$(env PATH="$dir/bin:$PATH" STUB="$dir" DEV_STACK_DB=selfcheck REBUILD_STALL_SECONDS=1 ${vars[@]+"${vars[@]}"} \
		bash "$dir/tools/analytics_rebuild.sh" "${args[@]}" 2>&1); code=$?
	local did; did=$(paste -sd ' ' "$dir/calls")
	[[ $said == *"$says"* && $(paste -sd ' ' "$dir/dbs") == "$left" && $did =~ ^($changes)$ && $did != *unexpected* ]] \
		&& [[ $code == 0 || $says != done:* ]] && [[ $code != 0 || $says == done:* ]] && return 0
	echo "e2e.sh: analytics_rebuild.sh (${vars[*]-} ${args[*]}): expected '$says', the databases '$left' and '$changes'; exit $code, databases '$(paste -sd ' ' "$dir/dbs")', did '$did', said: $said"
}
check_rebuild() {
	local dir n=0 found
	dir=$(mktemp -d)
	local db=rpg_analytics_selfcheck old=rpg_analytics_selfcheck_previous
	local begin="stop reset rename $db create start" back="stop reset drop $db rename $old start"
	local finite="retention.ms"; finite+="=5"; local sized=${finite/ms/bytes}   # in two parts: FactRetentionTests lets no script give a fact topic an end
	try() { n=$((n + 1)); rebuild_case "$dir/$n" "$@" > "$dir/$n.out" 2>&1 & }
	# Refused, and nothing touched.
	try "selfcheck.run.facts are no longer in Kafka" "$db" "" STUB_OFFSETS=$'selfcheck.run.actions:0:0\nselfcheck.run.facts:1:7'
	try "did not tell every topic" "$db" "" STUB_OFFSETS=$'selfcheck.run.actions:0:0\nSkip getting offsets for topic-partition selfcheck.run.facts-1 due to error'
	try "delete facts after a time" "$db" "" "STUB_CONFIGS=local.retention.ms=-1,$finite"
	try "delete facts after a time" "$db" "" STUB_CONFIGS=
	try "delete facts after a time" "$db" "" "STUB_CONFIGS=retention.ms=-1,$sized"
	try "on the disk (Skip" "$db" "" "STUB_LOCAL=Skip getting offsets"
	try "not running and healthy" "$db" "" STUB_STORE=unhealthy
	try "cannot read the first fact" "$db" "" STUB_READ=0
	try "analytics is not running" "$db" "" STUB_STOPPED=1
	try "that names the old database" "$db" "" DEV_STACK_DB=selfcheck_previous
	wait   # in two halves, so that a stand-still is not mistaken for a busy machine
	# Rebuilt: another stack's topics do not count; the old database goes only after the comparison.
	try "done: $db is rebuilt" "$db" "$begin compare drop $old" STUB_OFFSETS=$'run.facts:0:7\nselfcheck.run.facts:0:0'
	try "done: $db is rebuilt" "$db" "$begin compare drop $old" 'STUB_FOUND=3\t0\ta, b, c\t' -- --accept-differences
	try "done: $db is rebuilt" "$db" "$begin compare drop $old" STUB_DEAF=1   # the rename worked, its answer was lost
	# Put back.
	try "runs: 3 rows are missing (a, b, c)" "$db" "$begin compare $back" 'STUB_FOUND=3\t0\ta, b, c\t'
	try "runs: 1 rows lost a column (a started_at)" "$db" "$begin compare $back" 'STUB_FOUND=0\t1\t\ta started_at'
	try "parked_events: 2 parked facts are missing (d, e)" "$db" "$begin compare $back" 'STUB_PARKED=2\t0\td, e\t'
	try "could not be compared" "$db" "$begin compare $back" STUB_FOUND=nonsense -- --accept-differences
	try "stood still" "$db" "$begin $back" STUB_AT=19
	try "stopped during the replay" "$db" "$begin ${back#stop }" STUB_DIES=1 STUB_AT=19 REBUILD_STALL_SECONDS=60
	try "Kafka does not answer" "$old $db" "$begin" STUB_KAFKA_GONE=1 STUB_AT=19   # and analytics goes on
	try "another rebuild of $db is running" "$db" "" STUB_LOCK=$$
	try "done: the old database is back" "$db" "$back" STUB_UNFINISHED=1
	try "done: the old database is back" "$db" "$(sed 's/^stop //; s/ start$//' <<< "$back")" STUB_UNFINISHED=1 STUB_STOPPED=1 STUB_OFFSETS=selfcheck.run.facts:0:7
	wait
	found=$(cat "$dir"/*.out)
	[[ -z $found ]] || { echo "$found"; problems=$((problems + $(grep -c '^e2e.sh: ' <<< "$found"))); }
	rm -rf "$dir"
}
if (( check )); then
	check_rebuild
	echo "e2e.sh: scenarios: ${picked[*]}"
	(( problems == 0 )) && echo "e2e.sh: check ok" || echo "e2e.sh: check found $problems problem(s)"
	exit $(( problems == 0 ? 0 : 1 ))
fi
(( problems == 0 )) || exit 1

# --- Infra and shared builds -----------------------------------------------------------------------------------------
[[ -f $root/infra/.env ]] || { echo "e2e.sh: infra/.env missing (copy infra/.env.example)"; exit 1; }
{ _xtrace=$-; set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a; [[ $_xtrace == *x* ]] && set -x   # never traced: infra/.env holds secrets
for service in postgres gateway-redis economy-redis kafka; do
	case $service in
		postgres) probe=(pg_isready -U "$POSTGRES_USER") ;;
		*-redis) probe=(redis-cli ping) ;;
		# as the compose healthcheck (spec apache-kafka AK2: the CLI without the broker's JVM flags)
		kafka) probe=(env KAFKA_OPTS= KAFKA_HEAP_OPTS=-Xmx256m /opt/kafka/bin/kafka-broker-api-versions.sh --bootstrap-server localhost:9092) ;;
	esac
	MSYS2_ARG_CONV_EXCL='/opt/kafka/' "${compose[@]}" exec -T "$service" "${probe[@]}" > /dev/null 2>&1 \
		|| { echo "e2e.sh: $service is not running: tools/dev_stack.sh start"; exit 1; }
done
# Spec player-auth: every scenario signs in through Keycloak's test realm (tools/dev_stack.sh starts it).
[[ $(docker inspect -f '{{.State.Health.Status}}' rpg-keycloak-1 2> /dev/null | tr -d '\r') == healthy ]] \
	|| { echo "e2e.sh: keycloak is not running or not healthy yet: tools/dev_stack.sh start"; exit 1; }
# stdin from /dev/null: `docker compose exec` reads stdin and would swallow the rest of a file being read in a loop.
psql() { "${compose[@]}" exec -T postgres psql -U "$POSTGRES_USER" -v ON_ERROR_STOP=1 -tA "$@" < /dev/null; }
# Spec read-optimization RS1: the gateway and Economy each have a Redis of their own; a scenario has the same index on both.
flush_redis() {  # <index>: 1 when either was not flushed
	local service failed=0
	for service in gateway-redis economy-redis; do
		[[ $("${compose[@]}" exec -T "$service" redis-cli -n "$1" FLUSHDB < /dev/null 2> /dev/null | tr -d '\r') == OK ]] || failed=1
	done
	return $failed
}
stamp=$(date +%Y%m%d_%H%M%S)
out="$root/build/e2e/$stamp"
mkdir -p "$out"
echo "e2e.sh: building the server, the gateway, the verifier worker and the Godot C# assembly"
"$root/tools/watch.sh" --name e2e-build --timeout 600 --log "$out/build.log" -- \
	dotnet build "$root/src/Rpg.GameServerApi/Rpg.GameServerApi.csproj" -v q \
	&& "$root/tools/watch.sh" --name e2e-build-gateway --timeout 600 --log "$out/build-gateway.log" -- \
		dotnet build "$root/src/Rpg.Gateway/Rpg.Gateway.csproj" -v q \
	&& "$root/tools/watch.sh" --name e2e-build-economy --timeout 600 --log "$out/build-economy.log" -- \
		dotnet build "$root/src/Rpg.EconomyApi/Rpg.EconomyApi.csproj" -v q \
	&& "$root/tools/watch.sh" --name e2e-build-worker --timeout 600 --log "$out/build-worker.log" -- \
		dotnet build "$root/src/Rpg.VerifierWorker/Rpg.VerifierWorker.csproj" -v q \
	&& "$root/tools/watch.sh" --name e2e-build-godot --timeout 600 --log "$out/build-godot.log" -- \
		dotnet build "$root/client-godot/rpgDemo.csproj" -v q \
	|| { echo "e2e.sh: build failed, see $out/build*.log"; exit 1; }
server_dir="$root/src/Rpg.GameServerApi/bin/Debug/net10.0"
gateway_dir="$root/src/Rpg.Gateway/bin/Debug/net10.0"
worker_dir="$root/src/Rpg.VerifierWorker/bin/Debug/net10.0"
analytics_dir="$root/src/Rpg.Analytics/bin/Debug/net10.0"
economy_dir="$root/src/Rpg.EconomyApi/bin/Debug/net10.0"
# Spec economy-split PR 4b: every scenario needs economy-postgres (compose profile economy) and the service.
epsql() { "${compose[@]}" exec -T economy-postgres psql -U economy -v ON_ERROR_STOP=1 -tA "$@" < /dev/null; }
[[ -n ${ECONOMY_POSTGRES_PASSWORD:-} ]] || { echo "e2e.sh: ECONOMY_POSTGRES_PASSWORD is not in infra/.env (see .env.example)"; exit 1; }
epsql -d rpg_economy -c "SELECT 1" > /dev/null 2>&1 \
	|| { echo "e2e.sh: economy-postgres is not running: cd infra && docker compose --profile economy up -d economy-postgres"; exit 1; }
# Spec game-analytics 6.4: a scenario with "#! analytics" needs analytics-postgres (compose profile analytics) and the service.
apsql() { "${compose[@]}" exec -T analytics-postgres psql -U analytics -v ON_ERROR_STOP=1 -tA "$@" < /dev/null; }
if grep -lqE '^#! analytics' $(for name in "${picked[@]}"; do echo "$scenarios_dir/$name.txt"; done) 2> /dev/null; then
	[[ -n ${ANALYTICS_POSTGRES_PASSWORD:-} ]] || { echo "e2e.sh: ANALYTICS_POSTGRES_PASSWORD is not in infra/.env (see .env.example)"; exit 1; }
	apsql -d postgres -c "SELECT 1" > /dev/null 2>&1 \
		|| { echo "e2e.sh: analytics-postgres is not running: cd infra && docker compose --profile analytics up -d analytics-postgres"; exit 1; }
	"$root/tools/watch.sh" --name e2e-build-analytics --timeout 600 --log "$out/build-analytics.log" -- \
		dotnet build "$root/src/Rpg.Analytics/Rpg.Analytics.csproj" -v q \
		|| { echo "e2e.sh: build failed, see $out/build-analytics.log"; exit 1; }
fi
# Spec player-inbox 3.7: a scenario with "#! inbox" needs inbox-postgres (compose profile inbox) and the service.
inbox_dir="$root/src/Rpg.Inbox/bin/Debug/net10.0"
ipsql() { "${compose[@]}" exec -T inbox-postgres psql -U inbox -v ON_ERROR_STOP=1 -tA "$@" < /dev/null; }
if grep -lqE '^#! inbox' $(for name in "${picked[@]}"; do echo "$scenarios_dir/$name.txt"; done) 2> /dev/null; then
	[[ -n ${INBOX_POSTGRES_PASSWORD:-} ]] || { echo "e2e.sh: INBOX_POSTGRES_PASSWORD is not in infra/.env (see .env.example)"; exit 1; }
	ipsql -d rpg_inbox -c "SELECT 1" > /dev/null 2>&1 \
		|| { echo "e2e.sh: inbox-postgres is not running: cd infra && docker compose --profile inbox up -d inbox-postgres"; exit 1; }
	"$root/tools/watch.sh" --name e2e-build-inbox --timeout 600 --log "$out/build-inbox.log" -- \
		dotnet build "$root/src/Rpg.Inbox/Rpg.Inbox.csproj" -v q \
		|| { echo "e2e.sh: build failed, see $out/build-inbox.log"; exit 1; }
fi
# Spec challenges 6: a scenario with "#! challenges" needs challenges-postgres (compose profile challenges) and the service.
challenges_dir="$root/src/Rpg.Challenges/bin/Debug/net10.0"
cpsql() { "${compose[@]}" exec -T challenges-postgres psql -U challenges -v ON_ERROR_STOP=1 -tA "$@" < /dev/null; }
if grep -lqE '^#! challenges' $(for name in "${picked[@]}"; do echo "$scenarios_dir/$name.txt"; done) 2> /dev/null; then
	[[ -n ${CHALLENGES_POSTGRES_PASSWORD:-} ]] || { echo "e2e.sh: CHALLENGES_POSTGRES_PASSWORD is not in infra/.env (see .env.example)"; exit 1; }
	cpsql -d rpg_challenges -c "SELECT 1" > /dev/null 2>&1 \
		|| { echo "e2e.sh: challenges-postgres is not running: cd infra && docker compose --profile challenges up -d challenges-postgres"; exit 1; }
	"$root/tools/watch.sh" --name e2e-build-challenges --timeout 600 --log "$out/build-challenges.log" -- \
		dotnet build "$root/src/Rpg.Challenges/Rpg.Challenges.csproj" -v q \
		|| { echo "e2e.sh: build failed, see $out/build-challenges.log"; exit 1; }
fi
# Spec observability 6.3: a scenario with "#! traces" needs Tempo (compose profile observability); started here if it is not up.
tempo_url="http://127.0.0.1:3200"
if grep -lqE '^#! traces' $(for name in "${picked[@]}"; do echo "$scenarios_dir/$name.txt"; done) 2> /dev/null; then
	if ! curl -sf -m 2 "$tempo_url/ready" > /dev/null 2>&1; then
		"${compose[@]}" --profile observability up -d tempo > "$out/tempo.log" 2>&1 || { echo "e2e.sh: Tempo did not start, see $out/tempo.log"; exit 1; }
		for tries in $(seq 1 60); do curl -sf -m 2 "$tempo_url/ready" > /dev/null 2>&1 && break; sleep 1; done
		curl -sf -m 2 "$tempo_url/ready" > /dev/null 2>&1 || { echo "e2e.sh: Tempo is not ready on $tempo_url"; exit 1; }
	fi
fi
"$root/tools/watch.sh" --name e2e-ruleset --timeout 300 --log "$out/ruleset.log" -- \
	"$godot" --headless --path "$root/client-godot" --quit-after 100000 res://game/tools/print_ruleset_version.tscn
ruleset=$(grep -m1 -oE '[0-9]+\.[0-9]+\.[0-9]+\.[a-z0-9.]+\+[0-9a-f]{16}' "$out/ruleset.log")
[[ -n $ruleset ]] || { echo "e2e.sh: no ruleset version, see $out/ruleset.log"; exit 1; }
echo "e2e.sh: ruleset $ruleset"

# --- Processes -------------------------------------------------------------------------------------------------------
win() { cygpath -m "$1" 2> /dev/null || echo "$1"; }  # env values are not path-converted by Git Bash
# Spec apache-kafka AK8: the broker's tools, the one place that names them (spec kafka-jobs K1). Admin calls: the Kafka CLI in the
# kafka container (kafka_cli kafka-topics --list), without the broker's JVM flags (AK2); a JVM per call, about 1.5 s. Reads that
# stop at the end of a topic: kcat (-e), pinned, on the compose network, its JSON turned into the capture's line shape by
# tools/kafka_capture.py. Each call is bounded inside its container (a broker that is down never hangs the run).
# MSYS2_ARG_CONV_EXCL: Git Bash must not turn the container's /opt/kafka paths into Windows paths.
kcat_image=edenhill/kcat:1.7.1
kafka_cli() {  # <tool> [args]: /opt/kafka/bin/<tool>.sh --bootstrap-server localhost:9092 [args], at most $kafka_cli_timeout s
	local tool=$1; shift
	MSYS2_ARG_CONV_EXCL='/opt/kafka/' "${compose[@]}" exec -T -e KAFKA_OPTS= -e KAFKA_HEAP_OPTS=-Xmx256m kafka \
		timeout "${kafka_cli_timeout:-60}" "/opt/kafka/bin/$tool.sh" --bootstrap-server localhost:9092 "$@" < /dev/null
}
kafka_read() {  # <topic>...: every message of each topic, from the start to its end, as the capture's JSON lines; at most 15 s
	docker run --rm --network rpg_default --entrypoint sh "$kcat_image" \
		-c 'for t; do timeout 15 kcat -b kafka:9092 -C -t "$t" -e -J -q -o beginning || exit 1; done' sh "$@" < /dev/null \
		| python -I "$root/tools/kafka_capture.py"
	(( PIPESTATUS[0] == 0 && PIPESTATUS[1] == 0 ))
}
delete_groups() {  # <group>...: 0 once none of them is left; a group that never existed counts as gone
	local -a args=()
	local group out
	for group in "$@"; do args+=(--group "$group"); done
	out=$(kafka_cli kafka-consumer-groups --delete "${args[@]}" 2>&1) || return 1
	# The CLI exits 0 either way: any refusal but "not found" (a group not empty yet, a timeout) is a failure.
	! grep -E '^\* Group|Exception' <<< "$out" | grep -qv 'GroupIdNotFound'
}
keycloak_healthy() {  # <seconds>: waits until the shared Keycloak's healthcheck says healthy
	local until=$((SECONDS + $1))
	while (( SECONDS < until )); do
		[[ $(docker inspect -f '{{.State.Health.Status}}' rpg-keycloak-1 2> /dev/null | tr -d '\r') == healthy ]] && return 0
		sleep 1
	done
	return 1
}
broker_ready() { kafka_cli_timeout=10 kafka_cli kafka-broker-api-versions > /dev/null 2>&1; }   # a starting broker: retried by the caller

kill_tree() {  # <bash pid>: the whole Windows process tree when there is one
	local winpid
	winpid=$(cat "/proc/$1/winpid" 2>/dev/null || true)
	if [[ -n $winpid ]] && command -v taskkill > /dev/null 2>&1; then
		taskkill //F //T //PID "$winpid" > /dev/null 2>&1 || true
	fi
	kill "$1" 2>/dev/null || true
	wait "$1" 2>/dev/null || true
}

# --- One scenario ----------------------------------------------------------------------------------------------------
run_scenario() {  # <name> <index 1-15>
	local name=$1 index=$2 dir="$out/$1" port=$((5100 + $2)) db="e2e_${stamp}_$1" started=$SECONDS
	local control="$dir/control" result="$dir/result" pid_file="$dir/server.pid" loop_pid="" code=0
	local wport=$((5200 + $2)) worker_pid_file="$dir/worker.pid" prefix="e2e_${stamp}_$1." want_worker=0 stub_worker=0
	local -a worker_extra=()
	local manual_worker=0 kill_first=0 killed_first=0
	local content_root="res://tests/fixtures/" cards=0
	local analytics=0 aport=$((5300 + $2)) analytics_pid_file="$dir/analytics.pid"
	local eport=$((5400 + $2)) economy_pid_file="$dir/economy.pid"
	local inbox=0 iport=$((5500 + $2)) inbox_pid_file="$dir/inbox.pid"
	local challenges=0 cport=$((5600 + $2)) challenges_pid_file="$dir/challenges.pid"
	local traces=0
	# Spec api-gateway 6.4: $port is the gateway's (the game's one URL); Runs listens on $rport.
	local rport=$((5700 + $2)) gateway_pid_file="$dir/gateway.pid"
	mkdir -p "$control"
	local -a env=(ASPNETCORE_ENVIRONMENT=Development "ASPNETCORE_URLS=http://127.0.0.1:$rport"
		"ConnectionStrings__Postgres=Host=127.0.0.1;Port=5432;Database=$db;Username=$POSTGRES_USER;Password=$POSTGRES_PASSWORD"
		Kafka__BootstrapServers=127.0.0.1:19092 "Kafka__TopicPrefix=$prefix" Kafka__Partitions=4 Kafka__RetryPartitions=2 Kafka__VerdictPartitions=4
		Kafka__FactPartitions=2 Kafka__FactDeadLetterPartitions=1   # the dev broker (1 GB) runs out of partitions at -j 4 with 12 / 4
		"Seeds__Secret=$seed_secret" "Auth__Authority=$authority" Auth__RequireHttpsMetadata=false Ruleset__AcceptAny=false
		"Ruleset__Accepted__0=$ruleset"
		# Spec economy-split E2, E7, E11: Economy is the scenario's own, asked with rpg-runs' token from the test realm.
		"Economy__BaseUrl=http://127.0.0.1:$eport" "Economy__TokenEndpoint=$authority/protocol/openid-connect/token"
		Economy__ClientSecret=rpg-runs-secret-not-for-production)
	# Spec api-gateway: the scenario's gateway in front of its own Runs, Economy, Inbox and Challenges ports, never Development's
	# :5300/:5400/:5500/:5600 (dev services may run there); without "#! inbox" or "#! challenges" nothing listens on their port,
	# so their paths answer 503 1501. The scenario's index of gateway-redis (rate limits, presence).
	local -a gateway_env=(ASPNETCORE_ENVIRONMENT=Development "ASPNETCORE_URLS=http://127.0.0.1:$port"
		"ConnectionStrings__Redis=127.0.0.1:6379,abortConnect=false,defaultDatabase=$index"
		"Auth__Authority=$authority" Auth__RequireHttpsMetadata=false
		"ReverseProxy__Clusters__runs__Destinations__main__Address=http://127.0.0.1:$rport"
		"ReverseProxy__Clusters__economy__Destinations__main__Address=http://127.0.0.1:$eport"
		"ReverseProxy__Clusters__inbox__Destinations__main__Address=http://127.0.0.1:$iport"
		"ReverseProxy__Clusters__challenges__Destinations__main__Address=http://127.0.0.1:$cport")
	# Spec economy-split PR 4b: the Economy service of the scenario (its own database; it calls no other service).
	local -a economy_env=(ASPNETCORE_ENVIRONMENT=Development "Urls=http://127.0.0.1:$eport"
		"ConnectionStrings__Economy=Host=127.0.0.1;Port=5434;Database=$db;Username=economy;Password=$ECONOMY_POSTGRES_PASSWORD"
		"ConnectionStrings__Redis=127.0.0.1:6380,abortConnect=false,defaultDatabase=$index"
		Kafka__BootstrapServers=127.0.0.1:19092 "Kafka__TopicPrefix=$prefix" Kafka__Partitions=4 Kafka__RetryPartitions=2 Kafka__VerdictPartitions=4
		Kafka__FactPartitions=2 Kafka__FactDeadLetterPartitions=1
		"Auth__Authority=$authority" Auth__RequireHttpsMetadata=false)
	# Spec economy-rewards: what a boss pays is a rule of Economy's. Every scenario starts with the fixtures' three bosses at
	# 10 gems (the old flat amount); a scenario changes them through the admin path (the console's `server reward boss <boss> <amounts>`).
	local boss_n=0 boss
	for boss in fixture.enemy.chief fixture.enemy.lich fixture.enemy.mirror; do
		economy_env+=("Economy__SeedRules__${boss_n}__ChallengeId=boss/$boss"
			"Economy__SeedRules__${boss_n}__Currency=gems" "Economy__SeedRules__${boss_n}__Amount=10")
		boss_n=$((boss_n + 1))
	done
	local line
	while IFS= read -r line || [[ -n $line ]]; do
		line=${line%$'\r'}
		[[ $line == "#! env "* ]] && { env+=("${line#\#! env }"); economy_env+=("${line#\#! env }"); gateway_env+=("${line#\#! env }"); }
		[[ $line == "#! worker" ]] && want_worker=1
		[[ $line != "#"* && $line == *"e2e worker-start"* ]] && manual_worker=1   # a script line, not a comment that mentions it
		[[ $line != "#"* && $line == *"e2e worker-stop"* ]] && kill_first=1
		[[ $line == "#! worker-stub" ]] && { want_worker=1; stub_worker=1; }
		[[ $line == "#! worker-env "* ]] && worker_extra+=("${line#\#! worker-env }")
		[[ $line == "#! content real" ]] && content_root=""
		[[ $line == "#! cards" ]] && cards=1
		[[ $line == "#! analytics" ]] && analytics=1
		[[ $line == "#! inbox" ]] && inbox=1
		[[ $line == "#! challenges" ]] && challenges=1
		[[ $line == "#! traces" ]] && traces=1
	done < "$scenarios_dir/$name.txt"
	# Spec observability 6.3: every service this scenario starts sends its spans to Tempo (this subshell's environment only).
	(( traces )) && export OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317
	# Spec game-analytics 6.4: Rpg.Analytics on the scenario's prefix (group <prefix>rpg-analytics), its own database.
	start_analytics() {
		(cd "$analytics_dir" && exec env ASPNETCORE_ENVIRONMENT=Development "Urls=http://127.0.0.1:$aport" \
			"ConnectionStrings__Analytics=Host=127.0.0.1;Port=5433;Database=$db;Username=analytics;Password=$ANALYTICS_POSTGRES_PASSWORD" \
			Kafka__BootstrapServers=127.0.0.1:19092 "Kafka__TopicPrefix=$prefix" "Auth__Authority=$authority" Auth__RequireHttpsMetadata=false \
			Analytics__RefreshInterval=00:00:02 Analytics__MonitorInterval=00:00:02 \
			dotnet Rpg.Analytics.dll >> "$dir/analytics.log" 2>&1) &
		echo $! > "$analytics_pid_file"
		local tries
		for tries in $(seq 1 120); do
			curl -sf -m 2 "http://127.0.0.1:$aport/health/live" > /dev/null 2>&1 && return 0
			sleep 0.5
		done
		return 1
	}
	# Spec player-inbox 3.7: Rpg.Inbox on the scenario's prefix (group <prefix>rpg-inbox-economy), its own database.
	start_inbox() {
		(cd "$inbox_dir" && exec env ASPNETCORE_ENVIRONMENT=Development "Urls=http://127.0.0.1:$iport" \
			"ConnectionStrings__Inbox=Host=127.0.0.1;Port=5436;Database=$db;Username=inbox;Password=$INBOX_POSTGRES_PASSWORD" \
			Kafka__BootstrapServers=127.0.0.1:19092 "Kafka__TopicPrefix=$prefix" Kafka__FactPartitions=2 Kafka__FactDeadLetterPartitions=1 \
			"Auth__Authority=$authority" Auth__RequireHttpsMetadata=false Inbox__MonitorInterval=00:00:02 \
			dotnet Rpg.Inbox.dll >> "$dir/inbox.log" 2>&1) &
		echo $! > "$inbox_pid_file"
		local tries
		for tries in $(seq 1 120); do
			curl -sf -m 2 "http://127.0.0.1:$iport/health/ready" > /dev/null 2>&1 && return 0
			sleep 0.5
		done
		return 1
	}
	stop_inbox() { [[ -s $inbox_pid_file ]] && kill_tree "$(cat "$inbox_pid_file")"; : > "$inbox_pid_file"; }
	# Spec challenges 6: Rpg.Challenges on the scenario's prefix (group <prefix>rpg-challenges), its own database, the fixtures'
	# catalog (its week's party is its one-class pool: the titan, so WeeklyPartySize 1) and the standard reward rule as its seed
	# ("#! env Challenges__..." lines reach it too).
	start_challenges() {
		local -a extra=()
		local challenges_catalog="$root/client-godot/tests/fixtures/challenges/catalog.json"
		[[ -f $scenarios_dir/$name.challenges-catalog.json ]] && challenges_catalog="$scenarios_dir/$name.challenges-catalog.json"
		local env_line
		for env_line in "${env[@]}"; do [[ $env_line == Challenges__* && $env_line != Challenges__BaseUrl=* ]] && extra+=("$env_line"); done
		(cd "$challenges_dir" && exec env ASPNETCORE_ENVIRONMENT=Development "Urls=http://127.0.0.1:$cport" \
			"ConnectionStrings__Challenges=Host=127.0.0.1;Port=5435;Database=$db;Username=challenges;Password=$CHALLENGES_POSTGRES_PASSWORD" \
			Kafka__BootstrapServers=127.0.0.1:19092 "Kafka__TopicPrefix=$prefix" Kafka__FactPartitions=2 Kafka__FactDeadLetterPartitions=1 \
			"Auth__Authority=$authority" Auth__RequireHttpsMetadata=false Challenges__MonitorInterval=00:00:02 \
			Challenges__WeeklyPartySize=1 \
			"Challenges__SeedCatalog=$(win "$challenges_catalog")" \
			"Challenges__SeedRewardRules=$(win "$root/infra/challenges/reward_rules.json")" "${extra[@]}" \
			dotnet Rpg.Challenges.dll >> "$dir/challenges.log" 2>&1) &
		echo $! > "$challenges_pid_file"
		local tries
		for tries in $(seq 1 120); do
			curl -sf -m 2 "http://127.0.0.1:$cport/health/ready" > /dev/null 2>&1 && return 0
			sleep 0.5
		done
		return 1
	}
	stop_challenges() { [[ -s $challenges_pid_file ]] && kill_tree "$(cat "$challenges_pid_file")"; : > "$challenges_pid_file"; }
	# As wait_seed_rules: Challenges' seeder runs in the background after /health/ready and seeds a table only while it is
	# empty, so wait for the fixtures' catalog and the rule before the script can PUT or a fact can be counted.
	wait_seed_challenges() {
		local tries
		for tries in $(seq 1 120); do
			[[ $(cpsql -d "$db" -c "SELECT EXISTS (SELECT 1 FROM challenge_catalogs) AND EXISTS (SELECT 1 FROM challenge_reward_rules)" \
				2> /dev/null | tr -d '\r\n') == t ]] && return 0
			sleep 0.5
		done
		return 1
	}
	stop_analytics() { [[ -s $analytics_pid_file ]] && kill_tree "$(cat "$analytics_pid_file")"; : > "$analytics_pid_file"; }
	# Spec card-collection: "#! cards" gives Economy the real catalog and seed files (use it with "#! content real": the catalog is
	# the demo content's; a scenario's own <scenario>.card-catalog.json beside it replaces it, for fixture content: spec
	# remove-run-lock 6). Without it Economy has no catalog: a run start gets no pool (fixture content, as before the split).
	if (( cards )); then
		local card_catalog="$root/infra/economy/card_catalog.json"
		[[ -f $scenarios_dir/$name.card-catalog.json ]] && card_catalog="$scenarios_dir/$name.card-catalog.json"
		economy_env+=("Cards__CatalogFile=$(win "$card_catalog")" "Cards__SeedFile=$(win "$root/infra/economy/card_economy.json")")
	fi
	start_economy() {
		(cd "$economy_dir" && exec env "${economy_env[@]}" dotnet Rpg.EconomyApi.dll >> "$dir/economy.log" 2>&1) &
		echo $! > "$economy_pid_file"
		local tries
		for tries in $(seq 1 120); do
			curl -sf -m 2 "http://127.0.0.1:$eport/health/ready" > /dev/null 2>&1 && return 0
			sleep 0.5
		done
		return 1
	}
	stop_economy() { [[ -s $economy_pid_file ]] && kill_tree "$(cat "$economy_pid_file")"; : > "$economy_pid_file"; }
	# Spec run-verify 2.6: the stairs wait for the floor just played to be verified, so a run past floor 0 needs the verifier.
	# Every scenario starts the worker with the server, unless its script controls the worker itself (`e2e worker-start`).
	(( manual_worker )) || want_worker=1
	# The verifier worker (spec battle-verify; stateless since spec economy-split E4: no database, no Redis): the scenario's
	# broker, its server for each step's input (a client-credentials token of rpg-verifier from the test realm), the fixtures
	# content like the game, the ruleset version the server accepts, and the real headless Godot for every job.
	local -a worker_env=(Kafka__BootstrapServers=127.0.0.1:19092 "Kafka__TopicPrefix=$prefix" Kafka__Partitions=4 Kafka__RetryPartitions=2 Kafka__VerdictPartitions=4
		Kafka__FactPartitions=2 Kafka__FactDeadLetterPartitions=1
		"Runs__BaseUrl=http://127.0.0.1:$rport" "Runs__TokenEndpoint=$authority/protocol/openid-connect/token"
		Runs__ClientSecret=rpg-verifier-secret-not-for-production
		"Verifier__InstanceId=e2e-$name" "Urls=http://127.0.0.1:$wport" "Verifier__GodotPath=$(win "$godot")" "Verifier__ProjectPath=$(win "$root/client-godot")"
		"Verifier__ContentRoot=$content_root" "Verifier__RulesetVersion=$ruleset" Verifier__Segment__Concurrency=2)
	# Spec economy-challenges: "#! worker-stub" runs the worker over the test stub of Godot (tests/Rpg.VerifierWorker.Tests/stubs),
	# which reports the facts in STUB_FACTS (set with "#! worker-env"): completions no content emits yet. "#! worker-env K=V"
	# adds any variable to the worker's environment (settlement settings are the server's: "#! env Settlement__...").
	if (( stub_worker )); then
		worker_env+=("Verifier__GodotPath=$(win "$root/tests/Rpg.VerifierWorker.Tests/stubs/godot-stub.cmd")" STUB_MODE=verified-facts "STUB_REAL_GODOT=$(win "$godot")")
	fi
	if (( ${#worker_extra[@]} )); then worker_env+=("${worker_extra[@]}"); fi
	start_worker() {
		(cd "$worker_dir" && exec env "${worker_env[@]}" dotnet Rpg.VerifierWorker.dll >> "$dir/worker.log" 2>&1) &
		echo $! > "$worker_pid_file"
		local tries
		for tries in $(seq 1 120); do
			curl -sf -m 2 "http://127.0.0.1:$wport/health/ready" > /dev/null 2>&1 && return 0
			sleep 0.5
		done
		return 1
	}
	stop_worker() { [[ -s $worker_pid_file ]] && kill_tree "$(cat "$worker_pid_file")"; : > "$worker_pid_file"; }
	busy_slots() { curl -s -m 2 "http://127.0.0.1:$wport/metrics" 2> /dev/null | tr -d '\r' | awk '$1 ~ /^rpg_verifier_busy_slots/ {n += $2} END {print int(n)}'; }
	# A scenario with `e2e worker-stop` (acceptance scenario 2) needs a job in flight at the kill. The stateless worker can
	# verify a small floor's waiting steps before a later control step would see one, so its first `worker-start` starts the
	# worker and kills it as soon as a slot is busy (polled from the launch on); `worker-stop` then reports that kill.
	start_worker_kill_first() {
		(cd "$worker_dir" && exec env "${worker_env[@]}" dotnet Rpg.VerifierWorker.dll >> "$dir/worker.log" 2>&1) &
		echo $! > "$worker_pid_file"
		local until=$((SECONDS + 120)) busy
		while (( SECONDS < until )); do
			busy=$(busy_slots)
			if (( ${busy:-0} >= 1 )); then stop_worker; killed_first=1; return 0; fi
			sleep 0.1
		done
		return 1
	}

	# The seeder is a background service that is not part of /health/ready: wait until the rules exist, so a scenario's first
	# `server reward` is always version 2 (and never races the seeder).
	wait_seed_rules() {
		local tries n
		for tries in $(seq 1 120); do
			n=$(epsql -d "$db" -c "SELECT count(*) FROM reward_rules" 2> /dev/null | tr -d '
')
			[[ $n == "$boss_n" ]] && return 0
			sleep 0.5
		done
		return 1
	}

	# Spec card-collection: with "#! cards" the catalog and the pack are seeded in the background too.
	wait_seed_cards() {
		local tries n
		for tries in $(seq 1 120); do
			n=$(epsql -d "$db" -c "SELECT (SELECT count(*) FROM cards) > 0 AND (SELECT count(*) FROM pack_types) > 0" 2> /dev/null | tr -d '\r')
			[[ $n == t ]] && return 0
			sleep 0.5
		done
		return 1
	}

	start_server() {
		(cd "$server_dir" && exec env "${env[@]}" dotnet Rpg.GameServerApi.dll >> "$dir/server.log" 2>&1) &
		echo $! > "$pid_file"  # a file: the control loop (a subshell) stops and starts the server too
		local tries
		for tries in $(seq 1 60); do
			curl -sf -m 2 "http://127.0.0.1:$rport/health/ready" > /dev/null 2>&1 && return 0
			sleep 0.5
		done
		return 1
	}
	stop_server() { [[ -s $pid_file ]] && kill_tree "$(cat "$pid_file")"; : > "$pid_file"; }
	# Spec api-gateway 6.4: the scenario's gateway, the game's one URL. Ready needs no upstream (GW10).
	start_gateway() {
		(cd "$gateway_dir" && exec env "${gateway_env[@]}" dotnet Rpg.Gateway.dll >> "$dir/gateway.log" 2>&1) &
		echo $! > "$gateway_pid_file"
		local tries
		for tries in $(seq 1 60); do
			curl -sf -m 2 "http://127.0.0.1:$port/health/ready" > /dev/null 2>&1 && return 0
			sleep 0.5
		done
		return 1
	}
	stop_gateway() { [[ -s $gateway_pid_file ]] && kill_tree "$(cat "$gateway_pid_file")"; : > "$gateway_pid_file"; }
	control_loop() {
		local action answer
		while true; do
			if [[ -s $control/request ]]; then   # not empty: the game creates the file, then fills it
				action=$(tr -d '\r\n' < "$control/request"); rm -f "$control/request"
				answer=ok
				case $action in
					server-stop) stop_gateway; stop_server ;;   # the game reaches nothing (as before spec api-gateway)
					server-start) { start_server && start_gateway; } || answer="server not ready" ;;
					api-stop) stop_server ;;   # spec api-gateway F1: Runs alone; the gateway answers its paths 503 1501
					api-start) start_server || answer="runs not ready" ;;
					gateway-stop) stop_gateway ;;   # F4: every call is a refused connection; the services carry on
					gateway-start) start_gateway || answer="gateway not ready" ;;
					runs-hold)  # spec api-gateway F3: Runs' run writes held up 10 s (a lock on the runs table): past the gateway's
						# runs timeout (the scenario sets it lower), under Economy:RunWriteTimeout (20 s), so the held start commits late
						(psql -d "$db" -c "BEGIN; LOCK TABLE runs IN SHARE ROW EXCLUSIVE MODE; SELECT pg_sleep(10); COMMIT;" > /dev/null 2>&1 &)
						answer="the runs table was not locked in 10 s"
						for _ in $(seq 50); do   # held once Postgres shows the lock, so the step after it meets it
							[[ $(psql -d "$db" -c "SELECT count(*) FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname = 'runs' AND l.mode = 'ShareRowExclusiveLock' AND l.granted AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())" 2> /dev/null | tr -d '\r') == 1 ]] && { answer=ok; break; }
							sleep 0.2
						done ;;
					redis-flush) flush_redis "$index" || answer="flush failed" ;;
					worker-start)
						if (( kill_first && ! killed_first )); then start_worker_kill_first || answer="no job came to the worker to interrupt"
						else start_worker || answer="worker not ready"; fi ;;
					analytics-stop) stop_analytics ;;   # spec game-analytics F6: runs go on, their facts wait on the topics
					analytics-start) start_analytics || answer="analytics not live" ;;
					inbox-stop) stop_inbox ;;   # spec player-inbox F9: runs, the economy and claims go on; facts wait on economy.facts
					inbox-start) start_inbox || answer="inbox not ready" ;;
					challenges-stop) stop_challenges ;;   # spec challenges F10: runs go on, their facts wait on run.verified
					challenges-start) start_challenges || answer="challenges not ready" ;;
					economy-stop) stop_economy ;;   # spec economy-split F10: run starts are refused 503 1501, runs in play go on
					economy-start) start_economy || answer="economy not ready" ;;
					worker-stop)  # the kill came at the first busy slot, in worker-start (start_worker_kill_first)
						(( killed_first )) || answer="no job was in flight to interrupt" ;;
					kafka-stop)  # the container itself: compose stop would also stop its dependents (the workers profile's verifier)
						date +%s > "$dir/kafka-stopped"; docker stop "$("${compose[@]}" ps -q kafka)" > /dev/null 2>&1 || answer="kafka did not stop" ;;
					kafka-start)  # up again, then wait until this scenario's outbox (its step jobs) has drained into it
						# Down for 15 s at least: longer than the producer's message.timeout.ms (10 s), so the relay's sends really
						# fail and its rows back off (spec kafka-jobs F3), as they would in a real outage.
						local down_since; down_since=$(tr -d '\r\n ' < "$dir/kafka-stopped" 2> /dev/null)
						[[ $down_since =~ ^[0-9]+$ ]] && while (( $(date +%s) - down_since < 15 )); do sleep 0.5; done
						# the moment before the broker returns, kept in the scenario's database for its .sql to compare with
						# on the host's clock, like the relay's published_at (the database container's clock may drift from it)
						local mark; mark=$(date -u +%Y-%m-%dT%H:%M:%S.%6NZ)
						psql -d "$db" -c "CREATE TABLE IF NOT EXISTS e2e_marks (name text PRIMARY KEY, at timestamptz NOT NULL); INSERT INTO e2e_marks VALUES ('kafka-start', '$mark') ON CONFLICT (name) DO UPDATE SET at = excluded.at" > /dev/null 2>&1 || answer="could not record the restart time"
						docker start "$("${compose[@]}" ps -aq kafka)" > /dev/null 2>&1 || answer="kafka did not start"
						if [[ $answer == ok ]]; then
							local drained=0 until=$((SECONDS + 200)) left  # under the script's `e2e kafka-start 240`
							while (( SECONDS < until )); do  # the broker's boot, then the relay's backoff (capped at Outbox:BackoffCap)
								left=$(psql -d "$db" -c "SELECT count(*) FROM outbox WHERE published_at IS NULL AND dead_lettered_at IS NULL" 2>/dev/null | tr -d '\r')
								[[ $left == 0 ]] && { drained=1; break; }
								sleep 0.5
							done
							(( drained )) || answer="the outbox did not drain (${left:-?} rows left)"
							local dead; dead=$(psql -d "$db" -c "SELECT count(*) FROM outbox WHERE dead_lettered_at IS NOT NULL" 2>/dev/null | tr -d '\r')
							if [[ $answer == ok && ! $dead =~ ^[0-9]+$ ]]; then answer="could not count the dead-lettered rows"
							elif [[ $answer == ok && $dead != 0 ]]; then answer="$dead outbox rows were dead-lettered"; fi
						fi ;;
					keycloak-stop)  # spec player-auth 6.4: identity down; signed-in players keep playing on their valid tokens
						touch "$dir/keycloak-stopped"; docker stop rpg-keycloak-1 > /dev/null 2>&1 || answer="keycloak did not stop" ;;
					keycloak-start)
						docker start rpg-keycloak-1 > /dev/null 2>&1 || answer="keycloak did not start"
						keycloak_healthy 120 || answer="keycloak did not become healthy" ;;
					tamper-battle)  # the first battle's claimed final hash is replaced, as a cheating client would
						[[ $(psql -d "$db" -c "UPDATE battle_sessions SET action_log = jsonb_set(action_log, '{claimedFinalHash}', to_jsonb(repeat('0', 64))) WHERE run_seq = (SELECT min(run_seq) FROM battle_sessions) RETURNING 1" 2>&1 | head -1 | tr -d '\r') == 1 ]] \
							|| answer="no battle to tamper with" ;;
					tamper-wave)  # spec floor-rooms: a challenge room's second wave is claimed under other conditions (a deeper-scaled fight than the run produces there), as a client swapping a hard wave would send it
						[[ $(psql -d "$db" -c "UPDATE battle_sessions SET conditions = jsonb_set(conditions, '{depth}', to_jsonb(coalesce((conditions->>'depth')::int, 0) + 7), true) WHERE battle_id ~ '/w2\$' AND run_seq = (SELECT min(run_seq) FROM battle_sessions WHERE battle_id ~ '/w2\$') RETURNING 1" 2>&1 | head -1 | tr -d '\r') == 1 ]] \
							|| answer="no wave 2 battle to tamper with" ;;
					tamper-conditions)  # the first battle's claimed conditions are altered (a harder-scaled fight than the run produces), as a client fabricating a battle would send them
						[[ $(psql -d "$db" -c "UPDATE battle_sessions SET conditions = jsonb_set(conditions, '{depth}', to_jsonb(coalesce((conditions->>'depth')::int, 0) + 7), true) WHERE run_seq = (SELECT min(run_seq) FROM battle_sessions) RETURNING 1" 2>&1 | head -1 | tr -d '
') == 1 ]] 							|| answer="no battle to tamper with" ;;
					tamper-genesis)  # the claimed hash of the run's start (seq 1) is replaced, as a client with a richer start would send it
						[[ $(psql -d "$db" -c "UPDATE run_actions SET state_hash = repeat('f', 64) WHERE seq = 1 RETURNING 1" 2>&1 | head -1 | tr -d '
') == 1 ]] 							|| answer="no start to tamper with" ;;
					tamper-snapshot-ids)  # spec hash-id-lists H11: the first stored checkpoint after seq 1 that has a later one and two seen items gets them merged into one id ("a,b"), as a client forging its checkpoint would send it
						[[ $(psql -d "$db" -c "UPDATE run_actions SET snapshot = jsonb_set(snapshot, '{run,seenItems}', jsonb_build_array((snapshot #>> '{run,seenItems,0}') || ',' || (snapshot #>> '{run,seenItems,1}')) || ((snapshot #> '{run,seenItems}') - 0 - 0)) WHERE seq = (SELECT min(a.seq) FROM run_actions a WHERE a.snapshot IS NOT NULL AND a.seq > 1 AND jsonb_array_length(a.snapshot #> '{run,seenItems}') >= 2 AND EXISTS (SELECT 1 FROM run_actions b WHERE b.snapshot IS NOT NULL AND b.seq > a.seq)) RETURNING 1" 2>&1 | head -1 | tr -d '\r') == 1 ]] \
							|| answer="no checkpoint with two seen items and a later one to tamper with" ;;
					compact)  # spec data-retention 6.5: the final runs are aged past RunCompactAfter (7 days), then retention compacts them (the scenario sets Retention__Interval)
						if [[ $(psql -d "$db" -c "UPDATE runs SET final_at = final_at - interval '8 days', ended_at = ended_at - interval '8 days' WHERE final_fact IS NOT NULL AND compacted_at IS NULL RETURNING 1" 2>&1 | head -1 | tr -d '\r') != 1 ]]; then
							answer="no final run to compact"
						else
							answer="retention did not compact the final runs in 60 s"
							for _ in $(seq 60); do
								[[ $(psql -d "$db" -c "SELECT bool_and(compacted_at IS NOT NULL) FROM runs WHERE final_fact IS NOT NULL" 2> /dev/null | tr -d '\r') == t ]] && { answer=ok; break; }
								sleep 1
							done
						fi ;;
					tamper-pool)  # the run's stored item pool is narrowed, as a client playing with another pool would look to the verifier
							[[ $(psql -d "$db" -c "UPDATE runs SET card_pool = (SELECT jsonb_agg(v) FROM (SELECT v FROM jsonb_array_elements(card_pool) AS e(v) LIMIT 5) t) WHERE card_pool IS NOT NULL RETURNING 1" 2>&1 | head -1 | tr -d '\r') == 1 ]] \
								|| answer="no run with a card pool to tamper with" ;;
						*) answer="unknown action $action" ;;
				esac
				echo "[e2e] $action: $answer" >> "$dir/control.log"
				printf '%s' "$answer" > "$control/done.part" && mv "$control/done.part" "$control/done"   # whole or not there: the game reads it as soon as it exists
			fi
			sleep 0.2
		done
	}

	{
		# A failed setup still falls through to the cleanup below (the database may exist already).
		# The topics are created by the server and the worker at startup (auto-create is off on the broker).
		if ! psql -c "CREATE DATABASE $db" > /dev/null || ! epsql -d rpg_economy -c "CREATE DATABASE $db" > /dev/null \
			|| ! flush_redis "$index"; then
			echo "setup failed (database or Redis)" > "$result"
		elif ! start_server; then   # first: it creates the scenario's topics, which Economy's consumers then find at once
			echo "server never ready: $(tail -40 "$dir/server.log" | tr '\n' ' ')" > "$result"
		elif ! start_gateway; then
			echo "gateway never ready: $(tail -40 "$dir/gateway.log" | tr '\n' ' ')" > "$result"
		elif (( challenges )) && ! cpsql -d rpg_challenges -c "CREATE DATABASE $db" > /dev/null; then
			echo "setup failed (the challenges database)" > "$result"
		# Before Economy: it creates challenge.facts, which Economy's grant consumer then finds at once (it reads run.verified,
		# which the server created).
		elif (( challenges )) && ! start_challenges; then
			echo "challenges never ready: $(tail -40 "$dir/challenges.log" | tr '\n' ' ')" > "$result"
		elif (( challenges )) && ! wait_seed_challenges; then
			echo "the seed challenge catalog and rule never appeared (Challenges' seeder runs in the background)" > "$result"
		elif ! start_economy; then
			echo "economy never ready: $(tail -40 "$dir/economy.log" | tr '\n' ' ')" > "$result"
		elif ! wait_seed_rules; then
			echo "the seed reward rules never appeared (Economy's RewardRuleSeeder runs in the background)" > "$result"
		elif (( cards )) && ! wait_seed_cards; then
			echo "the card catalog and packs never appeared (Economy's CardSeeder runs in the background)" > "$result"
		elif (( want_worker )) && ! start_worker; then
			echo "worker never ready: $(tail -40 "$dir/worker.log" | tr '\n' ' ')" > "$result"
		elif (( inbox )) && ! ipsql -d rpg_inbox -c "CREATE DATABASE $db" > /dev/null; then
			echo "setup failed (the inbox database)" > "$result"
		elif (( inbox )) && ! start_inbox; then   # after Economy: it reads economy.facts, which Economy creates
			echo "inbox never ready: $(tail -40 "$dir/inbox.log" | tr '\n' ' ')" > "$result"
		elif (( analytics )) && ! apsql -d postgres -c "CREATE DATABASE $db" > /dev/null; then
			echo "setup failed (the analytics database)" > "$result"
		elif (( analytics )) && ! start_analytics; then
			echo "analytics never live: $(tail -40 "$dir/analytics.log" | tr '\n' ' ')" > "$result"
		else
			control_loop & loop_pid=$!
			"$root/tools/watch.sh" --name "e2e-$name" --timeout 600 --log "$dir/godot.log" -- \
				"$godot" --headless --path "$root/client-godot" --quit-after 2000000000 res://game/tools/dev_run.tscn -- \
				--script "$scenarios_dir/$name.txt" --out "$dir/state.json" ${content_root:+--content-root "$content_root"} \
				--server "http://127.0.0.1:$port" --player "e2e-$name" --roles economy-admin,ops-admin --control "$control"
			code=$?
			local failures=()
			(( code == 0 )) || failures+=("dev_run exit $code: $(grep -A3 'failed' "$dir/godot.log" | tail -4 | tr '\n' ' ')")
			if [[ -f $scenarios_dir/$name.sql ]]; then
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					# Verification is asynchronous (since spec economy-split: the worker, Kafka, then Runs' verdict consumer), and a
					# script's `wait verdict all` waits for the battles, not every step: a line is retried until it returns t or
					# 30 s pass, like the .analytics-sql lines. A line that stays false still fails.
					local value sql_until=$((SECONDS + 30))
					while true; do
						value=$(psql -d "$db" -c "$line" 2>&1 | tr -d '\r')
						[[ $value == t ]] || (( SECONDS >= sql_until )) && break
						sleep 1
					done
					echo "$value | $line" >> "$dir/sql.txt"
					[[ $value == t ]] || failures+=("sql: $line → $value")
				done < "$scenarios_dir/$name.sql"
			fi
			if [[ -f $scenarios_dir/$name.economy-sql ]]; then   # spec economy-split PR 4b: the same, against Economy's database
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					local value sql_until=$((SECONDS + 30))
					while true; do
						value=$(epsql -d "$db" -c "$line" 2>&1 | tr -d '\r')
						[[ $value == t ]] || (( SECONDS >= sql_until )) && break
						sleep 1
					done
					echo "$value | $line" >> "$dir/economy-sql.txt"
					[[ $value == t ]] || failures+=("economy sql: $line → $value")
				done < "$scenarios_dir/$name.economy-sql"
			fi
			if (( inbox )) && [[ -f $scenarios_dir/$name.inbox-sql ]]; then   # spec player-inbox 3.7: against the Inbox's database
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					local value sql_until=$((SECONDS + 30))
					while true; do
						value=$(ipsql -d "$db" -c "$line" 2>&1 | tr -d '\r')
						[[ $value == t ]] || (( SECONDS >= sql_until )) && break
						sleep 1
					done
					echo "$value | $line" >> "$dir/inbox-sql.txt"
					[[ $value == t ]] || failures+=("inbox sql: $line → $value")
				done < "$scenarios_dir/$name.inbox-sql"
			fi
			if (( challenges )) && [[ -f $scenarios_dir/$name.challenges-sql ]]; then   # spec challenges 6: against its database
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					local value sql_until=$((SECONDS + 30))
					while true; do
						value=$(cpsql -d "$db" -c "$line" 2>&1 | tr -d '\r')
						[[ $value == t ]] || (( SECONDS >= sql_until )) && break
						sleep 1
					done
					echo "$value | $line" >> "$dir/challenges-sql.txt"
					[[ $value == t ]] || failures+=("challenges sql: $line → $value")
				done < "$scenarios_dir/$name.challenges-sql"
			fi
			if [[ -f $scenarios_dir/$name.economy-facts ]]; then   # spec economy-split PR 5: the facts reached economy.facts
				local facts_until=$((SECONDS + 30)) facts_missing
				while true; do
					facts_missing=()
					# Bounded (review): a topic that was never created must fail the check, never hang the run.
					kafka_read "${prefix}economy.facts" > "$dir/economy-facts.jsonl" 2> "$dir/economy-facts.err"
					while IFS=' ' read -r fact_type fact_count || [[ -n $fact_type ]]; do
						fact_count=${fact_count%$'\r'}; [[ -z $fact_type ]] && continue
						local seen; seen=$(grep -c "\"key\":\"fact-type\",\"value\":\"$fact_type\"" "$dir/economy-facts.jsonl")
						(( seen >= fact_count )) || facts_missing+=("economy facts: $seen $fact_type, at least $fact_count expected $(head -2 "$dir/economy-facts.err" | tr '\n' ' ')")
					done < "$scenarios_dir/$name.economy-facts"
					(( ${#facts_missing[@]} == 0 )) || (( SECONDS >= facts_until )) && break
					sleep 1
				done
				failures+=("${facts_missing[@]}")
			fi
			if [[ -f $scenarios_dir/$name.metrics ]]; then
				[[ -s $pid_file ]] || start_server > /dev/null
				curl -s -m 5 "http://127.0.0.1:$rport/metrics" > "$dir/metrics.txt" 2>&1
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					if [[ $line == '! '* ]]; then  # "! <regex>": nothing may match (spec player-auth 6.4: no 401 was counted)
						grep -qE "${line:2}" "$dir/metrics.txt" && failures+=("metrics: unexpected match for ${line:2}")
					else
						grep -qE "$line" "$dir/metrics.txt" || failures+=("metrics: no match for $line")
					fi
				done < "$scenarios_dir/$name.metrics"
			fi
			if [[ -f $scenarios_dir/$name.gateway-metrics ]]; then   # spec api-gateway 6.4: presence, rate limits, the proxied requests
				[[ -s $gateway_pid_file ]] || start_gateway > /dev/null
				curl -s -m 5 "http://127.0.0.1:$port/metrics" > "$dir/gateway-metrics.txt" 2>&1
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					if [[ $line == '! '* ]]; then
						grep -qE "${line:2}" "$dir/gateway-metrics.txt" && failures+=("gateway metrics: unexpected match for ${line:2}")
					else
						grep -qE "$line" "$dir/gateway-metrics.txt" || failures+=("gateway metrics: no match for $line")
					fi
				done < "$scenarios_dir/$name.gateway-metrics"
			fi
			if [[ -f $scenarios_dir/$name.economy-metrics ]]; then
				[[ -s $economy_pid_file ]] || start_economy > /dev/null
				curl -s -m 5 "http://127.0.0.1:$eport/metrics" > "$dir/economy-metrics.txt" 2>&1
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					if [[ $line == '! '* ]]; then
						grep -qE "${line:2}" "$dir/economy-metrics.txt" && failures+=("economy metrics: unexpected match for ${line:2}")
					else
						grep -qE "$line" "$dir/economy-metrics.txt" || failures+=("economy metrics: no match for $line")
					fi
				done < "$scenarios_dir/$name.economy-metrics"
			fi
			if [[ -f $scenarios_dir/$name.worker-metrics ]]; then
				curl -s -m 5 "http://127.0.0.1:$wport/metrics" > "$dir/worker-metrics.txt" 2>&1
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					grep -qE "$line" "$dir/worker-metrics.txt" || failures+=("worker metrics: no match for $line")
				done < "$scenarios_dir/$name.worker-metrics"
			fi
			if (( analytics )) && [[ -f $scenarios_dir/$name.analytics-sql ]]; then
				local until=$((SECONDS + 90))   # spec game-analytics 6.4: within 90 s (the facts, then a refresh)
				while IFS= read -r line || [[ -n $line ]]; do
					line=${line%$'\r'}; [[ -z $line ]] && continue
					local value
					while true; do
						local query=$line economy_query economy_value
						while [[ $query =~ \{economy:([^}]*)\} ]]; do   # spec analytics-economy 6.4: a value from Economy's database
							economy_query=${BASH_REMATCH[1]}
							economy_value=$(epsql -d "$db" -c "$economy_query" 2>&1 | tr -d '\r')
							[[ $economy_value =~ ^-?[0-9]+$ ]] || economy_value="NULL"
							query=${query//"{economy:$economy_query}"/$economy_value}
						done
						value=$(apsql -d "$db" -c "$query" 2>&1 | tr -d '\r')
						[[ $value == t ]] || (( SECONDS >= until )) && break
						sleep 1
					done
					echo "$value | $line" >> "$dir/analytics-sql.txt"
					[[ $value == t ]] || failures+=("analytics sql: $line → $value")
				done < "$scenarios_dir/$name.analytics-sql"
			fi
			if (( analytics )) && [[ -f $scenarios_dir/$name.analytics-http ]]; then   # spec live-dashboard 6.5: as the dashboard reads it
				# The scenario's player signs in with the test realm's fixed password (TestAccounts.DevPassword, rpg-test only).
				python -I "$root/tools/e2e_analytics_http.py" --base "http://127.0.0.1:$aport" --realm "$authority" --user "e2e-$name" \
					--password "rpg-test-password-not-for-production" --checks "$(win "$scenarios_dir/$name.analytics-http")" \
					> "$dir/analytics-http.txt" 2>&1 \
					|| failures+=("analytics http: $(grep -E '^FAIL' "$dir/analytics-http.txt" | head -3 | tr '\n' ' ')")
			fi
			if (( traces )) && [[ -f $scenarios_dir/$name.traces ]]; then   # spec observability 6.3: the run's spans in Tempo
				local runs steps trace_until=$((SECONDS + 90)) trace_code
				runs=$(psql -d "$db" -c "SELECT string_agg(run_id::text, ' ') FROM runs" 2>&1 | tr -d '\r')
				steps=$(psql -d "$db" -c "SELECT count(*) FROM run_steps WHERE status = 'Verified'" 2>&1 | tr -d '\r')
				[[ $steps =~ ^[0-9]+$ ]] || steps=0
				while true; do   # the services export in batches (5 s) and Tempo indexes on arrival: retried for 90 s
					python -I "$root/tools/trace_check.py" --var "steps=$steps" "$tempo_url" "$(win "$scenarios_dir/$name.traces")" $runs > "$dir/traces.txt" 2>&1
					trace_code=$?
					(( trace_code == 0 )) || (( SECONDS >= trace_until )) && break
					sleep 3
				done
				(( trace_code == 0 )) || failures+=("traces: $(grep -E '^trace_check: (missing|Tempo|trace)' "$dir/traces.txt" | tr '\n' ' ')")
			fi
			if (( analytics )); then  # the scenario's facts, in topic and offset order (the golden stream's capture)
				kafka_read "${prefix}run.actions" "${prefix}run.facts" "${prefix}run.verified" \
					> "$dir/facts.jsonl" 2> "$dir/facts.err" || failures+=("could not read the fact topics: $(head -3 "$dir/facts.err" | tr '\n' ' ')")
			fi
			if (( ${#failures[@]} == 0 )); then echo ok > "$result"
			else printf '%s\n' "${failures[@]}" > "$result"; [[ $code == 124 ]] && echo 124 > "$dir/stalled"; fi
		fi
		[[ -n $loop_pid ]] && kill "$loop_pid" 2>/dev/null
		stop_analytics
		stop_inbox
		stop_challenges
		stop_worker
		stop_gateway   # before the next scenario on this index binds its port
		stop_server
		stop_economy
		(( keep )) || epsql -d rpg_economy -c "DROP DATABASE IF EXISTS $db WITH (FORCE)" > /dev/null 2>&1
		if (( inbox )); then
			(( keep )) || ipsql -d rpg_inbox -c "DROP DATABASE IF EXISTS $db WITH (FORCE)" > /dev/null 2>&1
		fi
		if (( challenges )); then
			(( keep )) || cpsql -d rpg_challenges -c "DROP DATABASE IF EXISTS $db WITH (FORCE)" > /dev/null 2>&1
		fi
		if (( analytics )); then
			(( keep )) || apsql -d postgres -c "DROP DATABASE IF EXISTS $db WITH (FORCE)" > /dev/null 2>&1
			delete_groups "${prefix}rpg-analytics" > /dev/null 2>&1
		fi
		if [[ -f $dir/kafka-stopped ]]; then  # never leave the shared broker down; up before its topics are deleted below
			docker start "$("${compose[@]}" ps -aq kafka)" > /dev/null 2>&1
			local ping=0
			until (( ping >= 60 )) || broker_ready; do
				ping=$((ping + 1)); sleep 1
			done
		fi
		if [[ -f $dir/keycloak-stopped ]]; then  # never leave the shared Keycloak down
			docker start rpg-keycloak-1 > /dev/null 2>&1
			keycloak_healthy 120
		fi
		if (( ! keep )); then psql -c "DROP DATABASE IF EXISTS $db WITH (FORCE)" > /dev/null 2>&1; fi
		flush_redis "$index" || echo "[e2e] Redis index $index was not flushed" >> "$dir/control.log"
		# This scenario's topics and groups only: [.] so the dots are literal (card_pack. must never match card_pack_bloodmoon.).
		kafka_cli kafka-topics --delete --if-exists --topic "^${prefix//./[.]}.*" > /dev/null 2>&1
		# A killed static member stays in its group until the session timeout (10 s): retry the delete past it.
		local gone=0 group_tries
		local -a groups=("${prefix}rpg-verifier" "${prefix}rpg-verifier-retry" "${prefix}rpg-runs-verdicts" "${prefix}rpg-economy-runs"
			"${prefix}rpg-economy-grants")   # rpg-economy-grants: spec challenges, in every scenario
		(( inbox )) && groups+=("${prefix}rpg-inbox-economy" "${prefix}rpg-inbox-challenges")
		(( challenges )) && groups+=("${prefix}rpg-challenges")
		for group_tries in $(seq 1 30); do
			delete_groups "${groups[@]}" && { gone=1; break; }
			sleep 1
		done
		(( gone )) || echo "[e2e] the consumer groups of $prefix were not deleted" >> "$dir/control.log"
		echo "$((SECONDS - started))" > "$dir/seconds"
	}
}

# --- Run, in parallel ------------------------------------------------------------------------------------------------
pids=()
cleanup() {
	for pid in "${pids[@]}"; do kill_tree "$pid"; done
	# The scenarios' services (gateway, server, worker, Economy, Inbox, Analytics, Challenges) outlive their scenario's process tree on
	# Windows: stop each from its pid file, or they keep their ports and the next run's scenarios can't start.
	local pid_file
	for pid_file in "$out"/*/*.pid; do
		[[ -s $pid_file ]] && kill_tree "$(cat "$pid_file")"
	done
	if (( ! keep )); then
		for name in "${picked[@]}"; do
			psql -c "DROP DATABASE IF EXISTS e2e_${stamp}_$name WITH (FORCE)" > /dev/null 2>&1
			epsql -d rpg_economy -c "DROP DATABASE IF EXISTS e2e_${stamp}_$name WITH (FORCE)" > /dev/null 2>&1
			if grep -qE '^#! challenges' "$scenarios_dir/$name.txt" 2> /dev/null; then
				cpsql -d rpg_challenges -c "DROP DATABASE IF EXISTS e2e_${stamp}_$name WITH (FORCE)" > /dev/null 2>&1
			fi
			if grep -qE '^#! inbox' "$scenarios_dir/$name.txt" 2> /dev/null; then
				ipsql -d rpg_inbox -c "DROP DATABASE IF EXISTS e2e_${stamp}_$name WITH (FORCE)" > /dev/null 2>&1
			fi
			if grep -qE '^#! analytics' "$scenarios_dir/$name.txt" 2> /dev/null; then
				apsql -d postgres -c "DROP DATABASE IF EXISTS e2e_${stamp}_$name WITH (FORCE)" \
					-c "DROP DATABASE IF EXISTS rpg_analytics_e2e_${stamp}_$name WITH (FORCE)" > /dev/null 2>&1
			fi
		done
	fi
	# This run's topics and consumer groups (every name starts e2e_<stamp>_), as each scenario's teardown deletes them: the topics
	# in one call; the groups once a second for up to 20 s for the whole run (a killed member stays in its group until its session
	# times out, so a group can't be deleted at once; one it still misses is empty and Kafka expires it).
	kafka_cli kafka-topics --delete --if-exists --topic "^e2e_${stamp}_.*" > /dev/null 2>&1
	local -a groups
	local tries
	for tries in $(seq 1 20); do
		mapfile -t groups < <(kafka_cli kafka-consumer-groups --list 2> /dev/null | tr -d '\r' | grep -oE "e2e_${stamp}_[A-Za-z0-9_]+[.][A-Za-z0-9_-]+")
		(( ${#groups[@]} )) || break
		delete_groups "${groups[@]}" > /dev/null 2>&1
		sleep 1
	done
}
trap 'echo "e2e.sh: interrupted"; cleanup; exit 130' INT TERM
index=0
for name in "${picked[@]}"; do
	while (( $(jobs -rp | wc -l) >= jobs )); do sleep 0.5; done
	index=$(( index % 15 + 1 ))
	run_scenario "$name" "$index" &
	pids+=($!)
done
wait
failed=0; stalled=0
for name in "${picked[@]}"; do
	result=$(cat "$out/$name/result" 2>/dev/null || echo "no result")
	seconds=$(cat "$out/$name/seconds" 2>/dev/null || echo "?")
	if [[ $result == ok ]]; then
		echo "ok   $name (${seconds}s)"
	else
		failed=$((failed + 1)); [[ -f $out/$name/stalled ]] && stalled=1
		echo "FAIL $name (${seconds}s), logs in $out/$name"
		sed 's/^/       /' <<< "$result"
	fi
done
echo "e2e.sh: $(( ${#picked[@]} - failed )) passed, $failed failed (build/e2e/$stamp)"
(( failed == 0 )) && exit 0
(( stalled )) && exit 124
exit 1
