#!/usr/bin/env bash
# The whole local backend for playing the game in server mode, started and stopped in one command:
#   docker infra (Postgres, Redis, Kafka)  +  Rpg.Gateway on :5000 (the URL the game uses; spec api-gateway)
#   +  Rpg.GameServerApi (Runs) on :5600  +  the verifier worker on :5100
#   +  Rpg.Analytics on :5200 with its own Postgres (analytics-postgres on :5433; spec game-analytics)
#   +  Rpg.EconomyApi on :5400 with its own Postgres (economy-postgres on :5434; spec economy-split: always, the API needs it)
#   +  Rpg.Inbox on :5500 with its own Postgres (inbox-postgres on :5436; spec player-inbox: without it the inbox paths answer 503)
#   +  Rpg.Challenges on :5300 with its own Postgres (challenges-postgres on :5435; spec challenges: without it its paths answer 503)
#   +  the data lake: every fact archived (SeaweedFS on :8333, Kafka Connect on :8083; spec data-lake; tools/lake.sh check).
#      start first sets every fact topic to keep everything, and back to 30 days once all that read them are up; with one left
#      out (the lake, the inbox, challenges, analytics) or a start that fails it stays so until the next full start (or tools/lake.sh expire).
#
#   tools/dev_stack.sh start [--no-worker] [--no-analytics] [--no-inbox] [--no-challenges] [--no-lake] [--observability] [--no-build]
#                            [--dashboard | --dashboard-dev] [--realm rpg-test|rpg]
#     --observability: also Prometheus, Grafana, Tempo and the store exporters, and every service sends its traces to Tempo
#       (spec observability)
#     --dashboard: builds the web dashboard once (tools/dashboard.sh build) and Analytics serves web-dashboard/dist on
#       http://127.0.0.1:5200/ (spec live-dashboard L16, L18); a later tools/dashboard.sh build goes live without a restart.
#       Sign in with a rpg-test account that tools/dashboard_user.sh gave the roles (Development trusts rpg-test).
#     --dashboard-dev: the same, plus the Vite dev server with live reload on http://127.0.0.1:5173
#     --realm rpg: every service trusts the player realm rpg (the production shape) instead of rpg-test (the default; spec
#       player-auth A3). Sign in and register through the real login page (mail in Mailpit, http://127.0.0.1:8025); admin
#       and staff roles: tools/dashboard_user.sh <name> --realm rpg. The service clients' secrets, which Keycloak generated
#       when it imported rpg, are read through its admin API at each start and passed only in the services' environment.
#       Tools that make test accounts (the game's debug sign-in, e2e, the test suites) need rpg-test. Changing the realm
#       restarts the running services. Data is shared with rpg-test unless DEV_STACK_DB names other databases.
#   tools/dev_stack.sh stop  [--keep-infra]
#   tools/dev_stack.sh restart [same options as start]
#   tools/dev_stack.sh status
#   tools/dev_stack.sh logs [api|gateway|worker|analytics|economy|inbox|challenges]   (the last lines, then follows; Ctrl+C leaves the stack running)
#
# start: brings the docker infra up and waits until it is healthy, builds the server and the worker (unless
# --no-build), starts both hidden in the background (they outlive this terminal), and waits until they answer. The server
# runs in Development (accepts any ruleset version, dev tokens on) with the secrets from `dotnet user-secrets`; the worker
# replays steps in the real headless Godot on the real content, so a run played in the game reaches Verified. The game
# needs no setting changes (its Settings server url is http://localhost:5000).
# stop: stops the worker and the server (the whole process trees), then `docker compose stop` on the infra (the data is
# kept); --keep-infra leaves the containers running. Safe to run when nothing is up.
#
# The worker only verifies a build whose ruleset version is its own: the version is computed from the project's source, so
# re-export the full build (tools/build_tools/build_full.bat) after any source change before testing server mode with it.
# DEV_STACK_DB: optional, a database of its own for the server and the worker (the load baseline, spec kafka-jobs 5.3).
# State and logs: build/dev-stack/ (api.log, worker.log, *.pid). Secrets come from infra/.env and user-secrets and are never
# printed. Never touches the e2e harness's throwaway databases.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
state="$root/build/dev-stack"
godot=${GODOT:-/h/Godot/Godot_v4.7.2-stable_mono_win64_console.exe}
# Spec observability: the Docker CLI (compose included) exports its own spans when OTEL_EXPORTER_OTLP_ENDPOINT is set, which
# is exported here for our services; its span names carry container ids. An empty value turns it off, so Tempo holds only
# the services' traces.
docker() { OTEL_EXPORTER_OTLP_ENDPOINT= command docker "$@"; }
compose=(docker compose -f "$root/infra/docker-compose.yml")
# Spec api-gateway GW1, GW11: the game talks to the gateway; Runs moved to :5600, where the internal callers (the worker, Economy) reach it.
gateway_url="http://localhost:5000"
gateway_dir="$root/src/Rpg.Gateway/bin/Debug/net10.0"
api_url="http://localhost:5600"
# A second worker for the load baseline's profile C2 (spec kafka-jobs 5.3): WORKER_NAME=worker2 WORKER_PORT=5101
# WORKER_INSTANCE=dev-worker-2 tools/dev_stack.sh start --no-build (its own pid and log files; the same database and broker).
worker_name=${WORKER_NAME:-worker}
worker_url="http://127.0.0.1:${WORKER_PORT:-5100}"
server_dir="$root/src/Rpg.GameServerApi/bin/Debug/net10.0"
worker_dir="$root/src/Rpg.VerifierWorker/bin/Debug/net10.0"
analytics_url="http://127.0.0.1:5200"
analytics_dir="$root/src/Rpg.Analytics/bin/Debug/net10.0"
dashboard_dist="$root/web-dashboard/dist"   # spec live-dashboard L18: what a host-run Analytics serves with --dashboard
dashboard_dev_url="http://127.0.0.1:5173"
economy_url="http://127.0.0.1:5400"
economy_dir="$root/src/Rpg.EconomyApi/bin/Debug/net10.0"
inbox_url="http://127.0.0.1:5500"
inbox_dir="$root/src/Rpg.Inbox/bin/Debug/net10.0"
challenges_url="http://127.0.0.1:5300"
challenges_dir="$root/src/Rpg.Challenges/bin/Debug/net10.0"
keycloak_url="http://127.0.0.1:8080"
# The realm every service trusts (--realm; spec player-auth A3), its issuer and token endpoint, set after the options are read.
realm=rpg-test issuer="" token_endpoint=""
# Spec economy-split E11: the service clients' secrets. rpg-test's are fixed, non-production values; rpg's are read from
# Keycloak at start (read_realm_secrets).
runs_secret=rpg-runs-secret-not-for-production
verifier_secret=rpg-verifier-secret-not-for-production
economy_secret=rpg-economy-secret-not-for-production

win() { cygpath -m "$1" 2> /dev/null || echo "$1"; }  # Windows form of a path (env values are not converted by Git Bash)
say() { echo "dev_stack: $*"; }
die() { echo "dev_stack: $*" >&2; exit 1; }

alive() {  # <pid file>: the process of that Windows pid is running
	local pid
	[[ -s $1 ]] || return 1
	pid=$(tr -d '\r\n ' < "$1")
	tasklist //FI "PID eq $pid" //NH 2> /dev/null | tr -d '\r' | grep -q " $pid "
}
healthy() { curl -sf -m 2 "$1" > /dev/null 2>&1; }  # <url>
wait_for() {  # <what> <url> <seconds>
	local tries
	for tries in $(seq 1 $(($3 * 2))); do
		healthy "$2" && return 0
		sleep 0.5
	done
	say "$1 did not answer at $2 within $3 s: see $state/"
	return 1
}

spawn() {  # <name> <workdir> <executable> <argument>: starts it hidden and detached, logs to $state/<name>.log, records the pid
	# The pid goes to a file written by PowerShell, and PowerShell's own output is discarded: the started process inherits
	# PowerShell's stdout, so reading it through a pipe would block until the server exits.
	local name=$1 dir=$2 exe=$3 args=$4 tries pid=""
	rm -f "$state/$name.pid"
	powershell.exe -NoProfile -NonInteractive -Command "\$p = Start-Process -FilePath '$exe' -ArgumentList '$args' -WorkingDirectory '$(win "$dir")' -WindowStyle Hidden -PassThru -RedirectStandardOutput '$(win "$state/$name.log")' -RedirectStandardError '$(win "$state/$name.err.log")'; Set-Content -Path '$(win "$state/$name.pid")' -Value \$p.Id -Encoding ascii" > /dev/null 2>&1
	for tries in $(seq 1 20); do
		[[ -s $state/$name.pid ]] && pid=$(tr -d '\r\n ' < "$state/$name.pid")
		[[ $pid =~ ^[0-9]+$ ]] && return 0
		sleep 0.25
	done
	die "could not start $name"
}

stop_one() {  # <name>
	local file="$state/$1.pid" pid
	if alive "$file"; then
		pid=$(tr -d '\r\n ' < "$file")
		taskkill //F //T //PID "$pid" > /dev/null 2>&1 || true
		say "stopped $1 (pid $pid)"
	fi
	rm -f "$file"
}

ensure_db() {  # DEV_STACK_DB: create the database when it does not exist yet
	[[ -n ${DEV_STACK_DB:-} ]] || return 0
	[[ $DEV_STACK_DB =~ ^[a-z_][a-z0-9_]*$ ]] || die "DEV_STACK_DB is lower-case letters, digits and _ only"
	local found
	found=$("${compose[@]}" exec -T postgres psql -U "$POSTGRES_USER" -d postgres -tAc \
		"SELECT 1 FROM pg_database WHERE datname = '$DEV_STACK_DB'" < /dev/null 2> /dev/null | tr -d '\r ')
	[[ $found == 1 ]] && return 0
	"${compose[@]}" exec -T postgres psql -U "$POSTGRES_USER" -d postgres -c "CREATE DATABASE $DEV_STACK_DB" < /dev/null > /dev/null \
		|| die "could not create the database $DEV_STACK_DB"
	say "created the database $DEV_STACK_DB"
}

wait_healthy() {  # <compose service>: at most three minutes
	local service=$1 tries status
	for tries in $(seq 1 180); do
		status=$(docker inspect -f '{{.State.Health.Status}}' "rpg-$service-1" 2> /dev/null | tr -d '\r')
		[[ $status == healthy ]] && return 0
		sleep 1
	done
	die "$service is not healthy (status: ${status:-unknown}): docker compose logs $service"
}

hold_facts() {
	"$root/tools/lake.sh" hold || say "WARNING: facts older than 30 days may be deleted before everyone has read them: tools/lake.sh hold"
}
readers_up() {  # everyone who reads the facts runs already, on this stack (a start that only replaces a worker): nothing to hold
	local name
	for name in economy inbox challenges analytics; do
		[[ $(cat "$state/$name.db" 2> /dev/null) == "${DEV_STACK_DB:-default}@$realm"* ]] && alive "$state/$name.pid" || return 1
	done
}
built() { (( ! no_build )) || [[ -f $1 ]]; }  # <dll>

infra_up() {
	docker info > /dev/null 2>&1 || die "docker is not running: start Docker Desktop first"
	say "starting the docker infra"
	local service tries status
	# Spec data-lake 9.4: no fact expires before everyone who reads it is up (do_start then undoes it). First of all: whatever fails or
	# takes long below, Kafka may delete expired facts 15 minutes after its start. Every stack's topics: they share the broker.
	"${compose[@]}" up -d --remove-orphans kafka > "$state/docker.log" 2>&1 || die "kafka did not start, see $state/docker.log"
	wait_healthy kafka
	readers_up && joining=0 || hold_facts
	"${compose[@]}" up -d --remove-orphans postgres redis kafka keycloak-postgres keycloak mailpit >> "$state/docker.log" 2>&1 || die "docker compose up failed, see $state/docker.log"
	for service in postgres redis; do wait_healthy "$service"; done
	(( want_lake )) && start_lake
	# A missing password leaves its service out, below; with --no-build, so does a missing build.
	(( lake_up )) || away="the data lake"
	(( want_inbox )) && [[ -n ${INBOX_POSTGRES_PASSWORD:-} ]] && built "$inbox_dir/Rpg.Inbox.dll" || away+="${away:+, }the inbox"
	(( want_challenges )) && [[ -n ${CHALLENGES_POSTGRES_PASSWORD:-} ]] && built "$challenges_dir/Rpg.Challenges.dll" || away+="${away:+, }challenges"
	(( want_analytics )) && [[ -n ${ANALYTICS_POSTGRES_PASSWORD:-} ]] && built "$analytics_dir/Rpg.Analytics.dll" || away+="${away:+, }analytics"
	unset Kafka__FactRetention   # new fact topics keep everything here: the 30 days come from tools/lake.sh expire alone, with its checks
	if [[ -n $away ]]; then
		say "without $away: the fact topics keep everything"
		hold_facts   # again: above it was skipped if the services ran already
	fi
	# Keycloak (spec player-auth) imports its realms on a first start: give it up to three minutes.
	for service in keycloak-postgres keycloak; do wait_healthy "$service"; done
	# Spec economy-split E1: the Economy service's own Postgres (profile economy). Required: the API forwards the card, pack and
	# wallet paths to Economy and asks it at every run start.
	[[ -n ${ECONOMY_POSTGRES_PASSWORD:-} ]] || die "ECONOMY_POSTGRES_PASSWORD is not in infra/.env (see .env.example): Economy needs it"
	"${compose[@]}" --profile economy up -d economy-postgres >> "$state/docker.log" 2>&1 || die "economy-postgres did not start, see $state/docker.log"
	for tries in $(seq 1 60); do
		status=$(docker inspect -f '{{.State.Health.Status}}' rpg-economy-postgres-1 2> /dev/null | tr -d '\r')
		[[ $status == healthy ]] && break
		sleep 1
	done
	[[ $status == healthy ]] || die "economy-postgres is not healthy (status: ${status:-unknown})"
	if (( want_analytics )); then
		# Spec game-analytics G2: the Analytics service's own Postgres (profile analytics); its password is in infra/.env.
		if [[ -z ${ANALYTICS_POSTGRES_PASSWORD:-} ]]; then
			say "ANALYTICS_POSTGRES_PASSWORD is not in infra/.env (see .env.example): analytics is skipped"
			want_analytics=0
		else
			"${compose[@]}" --profile analytics up -d analytics-postgres >> "$state/docker.log" 2>&1 || die "analytics-postgres did not start, see $state/docker.log"
			for tries in $(seq 1 60); do
				status=$(docker inspect -f '{{.State.Health.Status}}' rpg-analytics-postgres-1 2> /dev/null | tr -d '
')
				[[ $status == healthy ]] && break
				sleep 1
			done
			[[ $status == healthy ]] || die "analytics-postgres is not healthy (status: ${status:-unknown})"
		fi
	fi
	if (( want_inbox )); then
		# Spec player-inbox I1: the Inbox service's own Postgres (profile inbox); its password is in infra/.env.
		if [[ -z ${INBOX_POSTGRES_PASSWORD:-} ]]; then
			say "INBOX_POSTGRES_PASSWORD is not in infra/.env (see .env.example): the inbox is skipped"
			want_inbox=0
		else
			"${compose[@]}" --profile inbox up -d inbox-postgres >> "$state/docker.log" 2>&1 || die "inbox-postgres did not start, see $state/docker.log"
			for tries in $(seq 1 60); do
				status=$(docker inspect -f '{{.State.Health.Status}}' rpg-inbox-postgres-1 2> /dev/null | tr -d '\r')
				[[ $status == healthy ]] && break
				sleep 1
			done
			[[ $status == healthy ]] || die "inbox-postgres is not healthy (status: ${status:-unknown})"
		fi
	fi
	if (( want_challenges )); then
		# Spec challenges J2: the Challenges service's own Postgres (profile challenges); its password is in infra/.env.
		if [[ -z ${CHALLENGES_POSTGRES_PASSWORD:-} ]]; then
			say "CHALLENGES_POSTGRES_PASSWORD is not in infra/.env (see .env.example): challenges are skipped"
			want_challenges=0
		else
			"${compose[@]}" --profile challenges up -d challenges-postgres >> "$state/docker.log" 2>&1 || die "challenges-postgres did not start, see $state/docker.log"
			for tries in $(seq 1 60); do
				status=$(docker inspect -f '{{.State.Health.Status}}' rpg-challenges-postgres-1 2> /dev/null | tr -d '\r')
				[[ $status == healthy ]] && break
				sleep 1
			done
			[[ $status == healthy ]] || die "challenges-postgres is not healthy (status: ${status:-unknown})"
		fi
	fi
	if (( observability )); then
		# Spec observability O11: the store exporters too (the Overview's "Stores and broker" row).
		"${compose[@]}" --profile observability up -d prometheus grafana tempo postgres-exporter redis-exporter >> "$state/docker.log" 2>&1 \
			|| say "prometheus/grafana/tempo/the exporters did not start, see $state/docker.log"
		# Spec observability O2: every service started below exports its spans to Tempo (unset = no export).
		export OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317
	fi
}

start_lake() {
	# Spec data-lake DL16: the sink runs from the start, so the lake sees every fact. If it cannot start, nothing is lost: infra_up
	# then lets the fact topics keep everything and the sink reads them from where it stopped, so the stack goes on.
	if [[ -z ${LAKE_ACCESS_KEY:-} || -z ${LAKE_SECRET_KEY:-} ]]; then
		say "WARNING: LAKE_ACCESS_KEY and LAKE_SECRET_KEY are not in infra/.env (see .env.example): the data lake is skipped, facts are not archived"
		want_lake=0
		return 0
	fi
	say "starting the data lake (the first time builds the Kafka Connect image)"
	if (( ! no_build )); then
		"${compose[@]}" --profile lake build kafka-connect >> "$state/docker.log" 2>&1 \
			|| say "the Kafka Connect image could not be built (no network?), using the one there is: see $state/docker.log"
	fi
	if "${compose[@]}" --profile lake up -d --wait seaweedfs kafka-connect >> "$state/docker.log" 2>&1 \
		&& "${compose[@]}" --profile lake run --rm -T lake-init < /dev/null >> "$state/docker.log" 2>&1; then
		lake_up=1
		say "the data lake is up (tools/lake.sh check: is it complete?)"
	else
		say "WARNING: the data lake did not start, facts are not archived until it does: see $state/docker.log"
	fi
	return 0
}

build() {
	say "building the server and the worker (about a minute the first time)"
	"$root/tools/watch.sh" --name dev-build-api --timeout 600 --log "$state/build-api.log" -- \
		dotnet build "$root/src/Rpg.GameServerApi/Rpg.GameServerApi.csproj" -v q \
		|| die "the server build failed, see $state/build-api.log"
	"$root/tools/watch.sh" --name dev-build-gateway --timeout 600 --log "$state/build-gateway.log" -- \
		dotnet build "$root/src/Rpg.Gateway/Rpg.Gateway.csproj" -v q \
		|| die "the gateway build failed, see $state/build-gateway.log"
	"$root/tools/watch.sh" --name dev-build-economy --timeout 600 --log "$state/build-economy.log" -- \
		dotnet build "$root/src/Rpg.EconomyApi/Rpg.EconomyApi.csproj" -v q \
		|| die "the economy build failed, see $state/build-economy.log"
	(( want_inbox )) && { "$root/tools/watch.sh" --name dev-build-inbox --timeout 600 --log "$state/build-inbox.log" -- \
		dotnet build "$root/src/Rpg.Inbox/Rpg.Inbox.csproj" -v q \
		|| die "the inbox build failed, see $state/build-inbox.log"; }
	(( want_challenges )) && { "$root/tools/watch.sh" --name dev-build-challenges --timeout 600 --log "$state/build-challenges.log" -- \
		dotnet build "$root/src/Rpg.Challenges/Rpg.Challenges.csproj" -v q \
		|| die "the challenges build failed, see $state/build-challenges.log"; }
	(( want_analytics )) && { "$root/tools/watch.sh" --name dev-build-analytics --timeout 600 --log "$state/build-analytics.log" -- \
		dotnet build "$root/src/Rpg.Analytics/Rpg.Analytics.csproj" -v q \
		|| die "the analytics build failed, see $state/build-analytics.log"; }
	(( want_worker )) && { "$root/tools/watch.sh" --name dev-build-worker --timeout 600 --log "$state/build-worker.log" -- \
		dotnet build "$root/src/Rpg.VerifierWorker/Rpg.VerifierWorker.csproj" -v q \
		|| die "the worker build failed, see $state/build-worker.log"; }
	return 0
}

start_api() {
	local db=${DEV_STACK_DB:-default}@$realm   # what it runs on: a change of database or realm restarts it
	if alive "$state/api.pid" && healthy "$api_url/health/live"; then
		if [[ $(cat "$state/api.db" 2> /dev/null) == "$db" ]]; then say "the server is already running"; return 0; fi
		say "the server runs on another database or realm: restarting it on $db"
	fi
	stop_one api
	healthy "$api_url/health/live" && die "something else already answers on $api_url (another server?): stop it first"
	: > "$state/api.log"
	# The same environment as launchSettings.json's http profile, with absolute seed-file paths (the secrets are user-secrets).
	(
		export ASPNETCORE_ENVIRONMENT=Development "ASPNETCORE_URLS=$api_url" ${DEV_STACK_DB:+"ConnectionStrings__Postgres=Host=127.0.0.1;Port=5432;Database=$DEV_STACK_DB;Username=$POSTGRES_USER;Password=$POSTGRES_PASSWORD"} ${DEV_STACK_DB:+"Kafka__TopicPrefix=$DEV_STACK_DB."} \
			"Auth__Authority=$issuer" "Economy__BaseUrl=$economy_url" "Economy__TokenEndpoint=$token_endpoint" "Economy__ClientSecret=$runs_secret"
		spawn api "$server_dir" dotnet Rpg.GameServerApi.dll
	)
	echo "$db" > "$state/api.db"
	say "starting the server"
	wait_for "the server" "$api_url/health/ready" 90 || { tail -5 "$state/api.err.log" 2> /dev/null; return 1; }
	say "the server is up: $api_url"
}

start_gateway() {  # spec api-gateway GW11: on the host like Runs; its upstreams are appsettings.Development.json's (127.0.0.1)
	local db=$realm   # the realm it trusts: a change restarts it
	if alive "$state/gateway.pid" && healthy "$gateway_url/health/live"; then
		if [[ $(cat "$state/gateway.db" 2> /dev/null) == "$db" ]]; then say "the gateway is already running"; return 0; fi
		say "the gateway trusts another realm: restarting it on $db"
	fi
	stop_one gateway
	healthy "$gateway_url/health/live" && die "something else already answers on $gateway_url (an old server on :5000?): stop it first"
	: > "$state/gateway.log"
	(
		export ASPNETCORE_ENVIRONMENT=Development "ASPNETCORE_URLS=$gateway_url" "Auth__Authority=$issuer" \
			"ReverseProxy__Clusters__runs__Destinations__main__Address=$api_url"
		spawn gateway "$gateway_dir" dotnet Rpg.Gateway.dll
	)
	echo "$db" > "$state/gateway.db"
	say "starting the gateway"
	wait_for "the gateway" "$gateway_url/health/ready" 60 || { tail -5 "$state/gateway.err.log" 2> /dev/null; return 1; }
	say "the gateway is up: $gateway_url (Runs behind it on $api_url)"
}

start_worker() {
	local db=${DEV_STACK_DB:-default}@$realm@$api_url   # what it runs on: a change of database, realm or Runs' address (spec api-gateway: :5000 → :5600) restarts it
	if alive "$state/$worker_name.pid" && healthy "$worker_url/health/ready"; then
		if [[ $(cat "$state/$worker_name.db" 2> /dev/null) == "$db" ]]; then say "the $worker_name is already running"; return 0; fi
		say "the $worker_name runs on another database, realm or Runs address: restarting it on $db"
	fi
	stop_one "$worker_name"
	[[ -x $godot ]] || die "godot not found at $godot (set GODOT to its console exe)"
	: > "$state/$worker_name.log"
	# The server's Kafka (and topic prefix); each step's input from the server (spec economy-split E4: the worker has no
	# database and no Redis) with a client-credentials token of rpg-verifier from the test realm the Development API trusts;
	# the real headless Godot on the real content (ContentRoot empty).
	# A fixed static member id (spec kafka-jobs K7): a restarted worker takes its partitions back at once.
	(
		export "Runs__BaseUrl=$api_url" "Runs__TokenEndpoint=$token_endpoint" 			"Runs__ClientSecret=$verifier_secret" 			"Kafka__BootstrapServers=127.0.0.1:19092" "Verifier__InstanceId=${WORKER_INSTANCE:-dev-$worker_name}" ${DEV_STACK_DB:+"Kafka__TopicPrefix=$DEV_STACK_DB."} 			"Urls=$worker_url" "Verifier__GodotPath=$(win "$godot")" "Verifier__ProjectPath=$(win "$root/client-godot")" 			Verifier__ContentRoot= Verifier__Segment__Concurrency=2
		spawn "$worker_name" "$worker_dir" dotnet Rpg.VerifierWorker.dll
	)
	echo "$db" > "$state/$worker_name.db"
	say "starting the verifier worker (it asks Godot for the ruleset version first)"
	wait_for "the worker" "$worker_url/health/ready" 120 || { tail -5 "$state/$worker_name.err.log" 2> /dev/null; return 1; }
	say "the worker is up: $worker_url"
}

start_analytics() {
	local db=${DEV_STACK_DB:-default}@$realm   # what it runs on: a change of database or realm restarts it
	# DEV_STACK_DB gets its own analytics database too (rpg_analytics_<name>), as it gets its own Runs database and topic
	# prefix: a load test's runs never mix into the default dashboard.
	local analytics_db=rpg_analytics${DEV_STACK_DB:+_$DEV_STACK_DB}
	local site=off; (( dashboard )) && site=on
	if alive "$state/analytics.pid" && healthy "$analytics_url/health/live"; then
		if [[ $(cat "$state/analytics.db" 2> /dev/null) == "$db" && $(cat "$state/analytics.site" 2> /dev/null) == "$site" ]]; then
			say "analytics is already running"; return 0
		fi
		say "analytics reads another topic prefix or realm, or serves the dashboard differently: restarting it on $db (dashboard $site)"
	fi
	[[ -f $analytics_dir/Rpg.Analytics.dll ]] || { say "Rpg.Analytics is not built (start without --no-build to build it): analytics is skipped"; return 0; }
	stop_one analytics
	healthy "$analytics_url/health/live" && die "something else already answers on $analytics_url (the compose analytics container?): stop it first"
	if [[ -n ${DEV_STACK_DB:-} ]]; then
		local found
		found=$("${compose[@]}" exec -T analytics-postgres psql -U analytics -d rpg_analytics -tAc \
			"SELECT 1 FROM pg_database WHERE datname = '$analytics_db'" < /dev/null 2> /dev/null | tr -d '\r ')
		[[ $found == 1 ]] || "${compose[@]}" exec -T analytics-postgres psql -U analytics -d rpg_analytics \
			-c "CREATE DATABASE $analytics_db" < /dev/null > /dev/null || die "could not create the database $analytics_db"
	fi
	: > "$state/analytics.log"
	# Its own database (analytics-postgres); the same broker and Keycloak realm as the server; DEV_STACK_DB's topic prefix.
	(
		export ASPNETCORE_ENVIRONMENT=Development "Urls=$analytics_url" "Auth__Authority=$issuer" \
			"ConnectionStrings__Analytics=Host=127.0.0.1;Port=5433;Database=$analytics_db;Username=analytics;Password=$ANALYTICS_POSTGRES_PASSWORD" \
			${DEV_STACK_DB:+"Kafka__TopicPrefix=$DEV_STACK_DB."} ${DEV_STACK_DB:+"Analytics__RedisKeyPrefix=$DEV_STACK_DB.analytics:"}
		# Spec live-dashboard L3: the site from disk (no restart for a rebuild); without --dashboard, none (the API as before).
		(( dashboard )) && export "Analytics__DashboardPath=$(win "$dashboard_dist")"
		spawn analytics "$analytics_dir" dotnet Rpg.Analytics.dll
	)
	echo "$db" > "$state/analytics.db"
	echo "$site" > "$state/analytics.site"
	say "starting analytics on $analytics_db"
	wait_for "analytics" "$analytics_url/health/ready" 90 || { tail -5 "$state/analytics.err.log" 2> /dev/null; return 1; }
	say "analytics is up: $analytics_url"
	(( dashboard )) && say "the dashboard: $analytics_url/ (sign in with a $realm account; roles: tools/dashboard_user.sh <name> --realm $realm)"
	return 0
}

build_dashboard() {  # spec live-dashboard L16: once per start; with --no-build only when there is no build yet
	if (( no_build )) && [[ -f $dashboard_dist/index.html ]]; then return 0; fi
	say "building the web dashboard"
	"$root/tools/dashboard.sh" build > "$state/build-dashboard.log" 2>&1 || { tail -15 "$state/build-dashboard.log"; die "the dashboard build failed, see $state/build-dashboard.log"; }
}

start_dashboard_dev() {  # the Vite dev server (live reload), forwarding /api/v1/analytics/ to :5200
	if alive "$state/dashboard-dev.pid" && healthy "$dashboard_dev_url/"; then say "the dashboard dev server is already running"; return 0; fi
	stop_one dashboard-dev
	healthy "$dashboard_dev_url/" && die "something else already answers on $dashboard_dev_url: stop it first"
	spawn dashboard-dev "$root/web-dashboard" npm.cmd "run dev"
	wait_for "the dashboard dev server" "$dashboard_dev_url/" 60 || return 1
	say "the dashboard dev server is up: $dashboard_dev_url/ (live reload)"
}

start_economy() {
	local db=${DEV_STACK_DB:-default}@$realm@$api_url   # what it runs on: a change of database, realm or Runs' address (spec api-gateway: :5000 → :5600) restarts it
	# DEV_STACK_DB gets its own economy database too (rpg_economy_<name>), as it gets its own Runs database and topic prefix.
	local economy_db=rpg_economy${DEV_STACK_DB:+_$DEV_STACK_DB}
	if alive "$state/economy.pid" && healthy "$economy_url/health/live"; then
		if [[ $(cat "$state/economy.db" 2> /dev/null) == "$db" ]]; then say "economy is already running"; return 0; fi
		say "economy runs on another database, realm or Runs address: restarting it on $db"
	fi
	stop_one economy
	healthy "$economy_url/health/live" && die "something else already answers on $economy_url (the compose economy container?): stop it first"
	if [[ -n ${DEV_STACK_DB:-} ]]; then
		local found
		found=$("${compose[@]}" exec -T economy-postgres psql -U economy -d rpg_economy -tAc \
			"SELECT 1 FROM pg_database WHERE datname = '$economy_db'" < /dev/null 2> /dev/null | tr -d '\r ')
		[[ $found == 1 ]] || "${compose[@]}" exec -T economy-postgres psql -U economy -d rpg_economy \
			-c "CREATE DATABASE $economy_db" < /dev/null > /dev/null || die "could not create the database $economy_db"
	fi
	: > "$state/economy.log"
	# Its own database (economy-postgres); the same broker, Redis and Keycloak realm as the server; DEV_STACK_DB's topic prefix;
	# the demo's catalog, card economy and reward rules; Runs (for the orphan check) with rpg-economy's token.
	(
		export ASPNETCORE_ENVIRONMENT=Development "Urls=$economy_url" \
			"ConnectionStrings__Economy=Host=127.0.0.1;Port=5434;Database=$economy_db;Username=economy;Password=$ECONOMY_POSTGRES_PASSWORD" \
			${DEV_STACK_DB:+"Kafka__TopicPrefix=$DEV_STACK_DB."} \
			"Economy__SeedFile=$(win "$root/infra/economy/reward_rules.json")" \
			"Cards__CatalogFile=$(win "$root/infra/economy/card_catalog.json")" "Cards__SeedFile=$(win "$root/infra/economy/card_economy.json")" \
			"Runs__BaseUrl=$api_url" "Runs__TokenEndpoint=$token_endpoint" Runs__ClientId=rpg-economy \
			"Runs__ClientSecret=$economy_secret" "Auth__Authority=$issuer"
		spawn economy "$economy_dir" dotnet Rpg.EconomyApi.dll
	)
	echo "$db" > "$state/economy.db"
	say "starting economy on $economy_db"
	wait_for "economy" "$economy_url/health/ready" 90 || { tail -5 "$state/economy.err.log" 2> /dev/null; return 1; }
	say "economy is up: $economy_url"
}

start_inbox() {
	local db=${DEV_STACK_DB:-default}@$realm   # what it runs on: a change of database or realm restarts it
	# DEV_STACK_DB gets its own inbox database too (rpg_inbox_<name>), as it gets its own topic prefix.
	local inbox_db=rpg_inbox${DEV_STACK_DB:+_$DEV_STACK_DB}
	if alive "$state/inbox.pid" && healthy "$inbox_url/health/live"; then
		if [[ $(cat "$state/inbox.db" 2> /dev/null) == "$db" ]]; then say "inbox is already running"; return 0; fi
		say "inbox reads another topic prefix or realm: restarting it on $db"
	fi
	[[ -f $inbox_dir/Rpg.Inbox.dll ]] || { say "Rpg.Inbox is not built (start without --no-build to build it): the inbox is skipped"; return 0; }
	stop_one inbox
	healthy "$inbox_url/health/live" && die "something else already answers on $inbox_url (the compose inbox container?): stop it first"
	if [[ -n ${DEV_STACK_DB:-} ]]; then
		local found
		found=$("${compose[@]}" exec -T inbox-postgres psql -U inbox -d rpg_inbox -tAc \
			"SELECT 1 FROM pg_database WHERE datname = '$inbox_db'" < /dev/null 2> /dev/null | tr -d '\r ')
		[[ $found == 1 ]] || "${compose[@]}" exec -T inbox-postgres psql -U inbox -d rpg_inbox \
			-c "CREATE DATABASE $inbox_db" < /dev/null > /dev/null || die "could not create the database $inbox_db"
	fi
	: > "$state/inbox.log"
	# Its own database (inbox-postgres); the same broker and Keycloak realm as the server; DEV_STACK_DB's topic prefix.
	(
		export ASPNETCORE_ENVIRONMENT=Development "Urls=$inbox_url" "Auth__Authority=$issuer" \
			"ConnectionStrings__Inbox=Host=127.0.0.1;Port=5436;Database=$inbox_db;Username=inbox;Password=$INBOX_POSTGRES_PASSWORD" \
			${DEV_STACK_DB:+"Kafka__TopicPrefix=$DEV_STACK_DB."}
		spawn inbox "$inbox_dir" dotnet Rpg.Inbox.dll
	)
	echo "$db" > "$state/inbox.db"
	say "starting inbox on $inbox_db"
	wait_for "inbox" "$inbox_url/health/ready" 90 || { tail -5 "$state/inbox.err.log" 2> /dev/null; return 1; }
	say "inbox is up: $inbox_url"
}

start_challenges() {
	local db=${DEV_STACK_DB:-default}@$realm   # what it runs on: a change of database or realm restarts it
	# DEV_STACK_DB gets its own challenges database too (rpg_challenges_<name>), as it gets its own topic prefix.
	local challenges_db=rpg_challenges${DEV_STACK_DB:+_$DEV_STACK_DB}
	if alive "$state/challenges.pid" && healthy "$challenges_url/health/live"; then
		if [[ $(cat "$state/challenges.db" 2> /dev/null) == "$db" ]]; then say "challenges is already running"; return 0; fi
		say "challenges reads another topic prefix or realm: restarting it on $db"
	fi
	[[ -f $challenges_dir/Rpg.Challenges.dll ]] || { say "Rpg.Challenges is not built (start without --no-build to build it): challenges are skipped"; return 0; }
	stop_one challenges
	healthy "$challenges_url/health/live" && die "something else already answers on $challenges_url (the compose challenges container?): stop it first"
	if [[ -n ${DEV_STACK_DB:-} ]]; then
		local found
		found=$("${compose[@]}" exec -T challenges-postgres psql -U challenges -d rpg_challenges -tAc \
			"SELECT 1 FROM pg_database WHERE datname = '$challenges_db'" < /dev/null 2> /dev/null | tr -d '\r ')
		[[ $found == 1 ]] || "${compose[@]}" exec -T challenges-postgres psql -U challenges -d rpg_challenges \
			-c "CREATE DATABASE $challenges_db" < /dev/null > /dev/null || die "could not create the database $challenges_db"
	fi
	# Without a catalog the consumer holds run.verified and waits (nothing is lost, ChallengesLagging fires): say so up front.
	[[ -f $root/infra/challenges/challenge_catalog.json ]] || say "WARNING: infra/challenges/challenge_catalog.json is missing (export it: Godot dev command 'challenges export'): Challenges waits for a catalog and counts nothing until one is seeded or PUT"
	: > "$state/challenges.log"
	# Its own database (challenges-postgres); the same broker and Keycloak realm as the server; absolute seed paths.
	(
		export ASPNETCORE_ENVIRONMENT=Development "Urls=$challenges_url" "Auth__Authority=$issuer" \
			"ConnectionStrings__Challenges=Host=127.0.0.1;Port=5435;Database=$challenges_db;Username=challenges;Password=$CHALLENGES_POSTGRES_PASSWORD" \
			"Challenges__SeedCatalog=$(win "$root/infra/challenges/challenge_catalog.json")" \
			"Challenges__SeedRewardRules=$(win "$root/infra/challenges/reward_rules.json")" \
			${DEV_STACK_DB:+"Kafka__TopicPrefix=$DEV_STACK_DB."}
		spawn challenges "$challenges_dir" dotnet Rpg.Challenges.dll
	)
	echo "$db" > "$state/challenges.db"
	say "starting challenges on $challenges_db"
	wait_for "challenges" "$challenges_url/health/ready" 90 || { tail -5 "$state/challenges.err.log" 2> /dev/null; return 1; }
	say "challenges is up: $challenges_url"
}

read_realm_secrets() {  # --realm rpg: the service clients' secrets Keycloak generated at import (never printed or stored)
	[[ $realm == rpg ]] || return 0
	[[ -n ${KEYCLOAK_ADMIN:-} && -n ${KEYCLOAK_ADMIN_PASSWORD:-} ]] || die "KEYCLOAK_ADMIN and KEYCLOAK_ADMIN_PASSWORD are not in infra/.env (see .env.example)"
	local secrets
	# Everything through python's environment, nothing in a process's arguments (a process list would show them).
	{ _xtrace=$-; set +x; } 2> /dev/null
	secrets=$(KC_URL=$keycloak_url KC_REALM=$realm python -I -c '
import json, os, sys, urllib.parse, urllib.request
base, realm = os.environ["KC_URL"], os.environ["KC_REALM"]
form = urllib.parse.urlencode({"grant_type": "password", "client_id": "admin-cli",
                               "username": os.environ["KEYCLOAK_ADMIN"], "password": os.environ["KEYCLOAK_ADMIN_PASSWORD"]}).encode()
try:
    token = json.load(urllib.request.urlopen(f"{base}/realms/master/protocol/openid-connect/token", form, timeout=20))["access_token"]
except Exception as error:
    sys.exit(f"cannot sign in to the admin API on {base}: {error}")
def get(path):
    request = urllib.request.Request(f"{base}/admin/realms/{realm}{path}", headers={"Authorization": f"Bearer {token}"})
    return json.load(urllib.request.urlopen(request, timeout=20))
for client in ("rpg-runs", "rpg-verifier", "rpg-economy"):
    found = get("/clients?" + urllib.parse.urlencode({"clientId": client}))
    if not found:
        sys.exit(f"realm {realm} has no client {client} (tools/keycloak_reimport.sh --add-missing?)")
    client_id = found[0]["id"]
    value = get(f"/clients/{client_id}/client-secret").get("value")
    if not value:
        sys.exit(f"client {client} of realm {realm} has no secret yet")
    print(value)
') || { [[ $_xtrace == *x* ]] && set -x; die "could not read the service clients' secrets of realm $realm from Keycloak's admin API"; }
	{ read -r runs_secret; read -r verifier_secret; read -r economy_secret; } <<< "$secrets"
	[[ $_xtrace == *x* ]] && set -x
	say "realm $realm: the services trust $issuer (the service clients' secrets read from Keycloak)"
}

expire_again() {  # spec data-lake 9.4: the 30 days a hold took from this stack's topics, once everyone has read them
	local prefix=${DEV_STACK_DB:+$DEV_STACK_DB.} topic tries mine=0
	for topic in run.actions run.facts run.verified economy.facts challenge.facts; do
		grep -qxF "$prefix$topic" "$state/lake-held" 2> /dev/null && mine=1
	done
	(( mine )) && [[ -z $away ]] || return 0   # never had the 30 days, or someone is away
	for tries in 1 2 3 4 5 6; do   # the consumers need a moment to join their groups
		(( tries == 1 )) || { (( joining )) && sleep 10 || break; }
		"$root/tools/lake.sh" expire > "$state/lake-expire.log" 2>&1 && { say "the fact topics keep 30 days again"; return 0; }
	done
	say "the fact topics keep everything until the next start or tools/lake.sh expire: $(tail -1 "$state/lake-expire.log")"
}

do_start() {
	infra_up
	read_realm_secrets
	ensure_db
	(( no_build )) || build
	start_api || exit 1        # first: it creates the topics (a new DEV_STACK_DB prefix's too) Economy's consumers read
	start_gateway || exit 1    # the game's one URL, in front of Runs, Economy, the Inbox and Challenges
	start_economy || exit 1
	(( want_challenges )) && { start_challenges || exit 1; }   # after the API (run.verified); creates challenge.facts
	(( want_inbox )) && { start_inbox || exit 1; }   # after Economy: it reads economy.facts, which Economy creates
	(( want_worker )) && { start_worker || exit 1; }
	if (( dashboard )); then
		(( want_analytics )) || die "--dashboard needs Analytics (it serves the dashboard): drop --no-analytics"
		build_dashboard
	fi
	(( want_analytics )) && { start_analytics || exit 1; }
	(( dashboard_dev )) && { start_dashboard_dev || exit 1; }
	expire_again
	echo
	say "everything is up. Play in server mode (the game's Settings url is $gateway_url)."
	say "status: tools/dev_stack.sh status   logs: tools/dev_stack.sh logs   stop: tools/dev_stack.sh stop"
}

do_stop() {
	stop_one worker2   # profile C2's second worker, if one ran
	stop_one worker
	stop_one dashboard-dev
	stop_one analytics
	stop_one gateway
	stop_one api
	stop_one economy
	stop_one inbox
	stop_one challenges
	if (( keep_infra )); then
		docker info > /dev/null 2>&1 && hold_facts   # Kafka goes on, and nobody reads
		say "the docker infra keeps running (--keep-infra)"
	elif docker info > /dev/null 2>&1; then
		"${compose[@]}" --profile analytics --profile economy --profile inbox --profile challenges --profile lake --profile observability stop > "$state/docker.log" 2>&1 && say "stopped the docker infra (data kept)" || say "docker compose stop failed, see $state/docker.log"
	fi
	say "stopped"
}

do_status() {
	local line service
	if alive "$state/gateway.pid"; then
		healthy "$gateway_url/health/ready" && line="up, ready" || line="running, not ready"
		echo "gateway  $gateway_url  pid $(tr -d '\r\n' < "$state/gateway.pid")  $line"
	else
		healthy "$gateway_url/health/live" && echo "gateway  $gateway_url  answers, but not started by dev_stack.sh" || echo "gateway  $gateway_url  DOWN"
	fi
	if alive "$state/api.pid"; then
		healthy "$api_url/health/ready" && line="up, ready" || line="running, not ready"
		echo "server   $api_url  pid $(tr -d '\r\n' < "$state/api.pid")  $line"
	else
		healthy "$api_url/health/live" && echo "server   $api_url  answers, but not started by dev_stack.sh" || echo "server   $api_url  DOWN"
	fi
	if alive "$state/worker.pid"; then
		healthy "$worker_url/health/ready" && line="up, ready" || line="running, not ready"
		echo "worker   $worker_url  pid $(tr -d '\r\n' < "$state/worker.pid")  $line"
	else
		echo "worker   $worker_url  DOWN"
	fi
	if alive "$state/analytics.pid"; then
		healthy "$analytics_url/health/ready" && line="up, ready" || line="running, not ready"
		echo "analytics $analytics_url  pid $(tr -d '\r\n' < "$state/analytics.pid")  $line"
	else
		echo "analytics $analytics_url  DOWN"
	fi
	if alive "$state/dashboard-dev.pid"; then
		echo "dashboard dev $dashboard_dev_url  pid $(tr -d '\r\n' < "$state/dashboard-dev.pid")"
	fi
	if alive "$state/economy.pid"; then
		healthy "$economy_url/health/ready" && line="up, ready" || line="running, not ready"
		echo "economy  $economy_url  pid $(tr -d '\r\n' < "$state/economy.pid")  $line"
	else
		echo "economy  $economy_url  DOWN"
	fi
	if alive "$state/inbox.pid"; then
		healthy "$inbox_url/health/ready" && line="up, ready" || line="running, not ready"
		echo "inbox    $inbox_url  pid $(tr -d '\r\n' < "$state/inbox.pid")  $line"
	else
		echo "inbox    $inbox_url  DOWN"
	fi
	if alive "$state/challenges.pid"; then
		healthy "$challenges_url/health/ready" && line="up, ready" || line="running, not ready"
		echo "challenges $challenges_url  pid $(tr -d '\r\n' < "$state/challenges.pid")  $line"
	else
		echo "challenges $challenges_url  DOWN"
	fi
	if docker info > /dev/null 2>&1; then
		for service in postgres redis kafka keycloak-postgres keycloak analytics-postgres economy-postgres inbox-postgres challenges-postgres seaweedfs kafka-connect; do
			echo "docker   $service  $(docker inspect -f '{{.State.Status}} / {{.State.Health.Status}}' "rpg-$service-1" 2> /dev/null | tr -d '\r' || echo missing)"
		done
		line=$(curl -s -m 2 http://127.0.0.1:8083/connectors/lake-sink/status | grep -oE '"id":[0-9]+,"state":"[A-Z]+"' | grep -oE '[A-Z]+' | sort | uniq -c | xargs)
		echo "lake     sink tasks: ${line:-none (the sink is not up)}"
	else
		echo "docker   not running"
	fi
	[[ -f $state/api.db ]] && echo "realm    ${state:+$(tr -d '\r\n' < "$state/api.db" | sed 's/.*@//')} (the server's, at its last start)"
	echo "logs     $state/"
}

do_logs() {
	local which=${1:-api}
	[[ -f $state/$which.log ]] || die "no log for '$which' (api, gateway, worker, analytics, economy, inbox or challenges)"
	tail -n 40 -f "$state/$which.log"
}

# --- Main ------------------------------------------------------------------------------------------------------------
command=${1:-}
shift || true
want_worker=1 want_analytics=1 want_inbox=1 want_challenges=1 want_lake=1 lake_up=0 away="" joining=1 no_build=0 keep_infra=0 observability=0 dashboard=0 dashboard_dev=0
expect_realm=0
for arg in "$@"; do
	if (( expect_realm )); then realm=$arg; expect_realm=0; continue; fi
	case $arg in
		--realm) expect_realm=1 ;;
		--realm=*) realm=${arg#--realm=} ;;
		--no-worker) want_worker=0 ;;
		--no-analytics) want_analytics=0 ;;
		--no-inbox) want_inbox=0 ;;
		--no-challenges) want_challenges=0 ;;
		--no-lake) want_lake=0 ;;
		--no-build) no_build=1 ;;
		--keep-infra) keep_infra=1 ;;
		--observability) observability=1 ;;
		--dashboard) dashboard=1 ;;
		--dashboard-dev) dashboard=1; dashboard_dev=1 ;;
		api | gateway | worker | analytics | economy | inbox | challenges) log_which=$arg ;;
		*) die "unknown option $arg" ;;
	esac
done
(( expect_realm )) && die "--realm needs a value: rpg-test or rpg"
[[ $realm == rpg-test || $realm == rpg ]] || die "--realm is rpg-test or rpg, not $realm"
issuer="$keycloak_url/realms/$realm"
token_endpoint="$issuer/protocol/openid-connect/token"
mkdir -p "$state"
case $command in
	start | restart)
		[[ $command == restart ]] && do_stop
		# infra/.env: the database credentials for the worker (the server reads its own from user-secrets).
		[[ -f $root/infra/.env ]] || die "infra/.env is missing (copy infra/.env.example)"
		{ _xtrace=$-; set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a; [[ $_xtrace == *x* ]] && set -x   # never traced: infra/.env holds secrets
		do_start ;;
	stop) do_stop ;;
	status) do_status ;;
	logs) do_logs "${log_which:-api}" ;;
	*) sed -n 2,30p "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
esac
