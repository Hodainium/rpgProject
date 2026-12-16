#!/usr/bin/env bash
# The transport baseline workload (spec kafka-jobs 5.3): real bots play The Descent in server mode against the local
# stack (one verifier worker, two slots, the real headless Godot on the real content) and the numbers of spec 5.2 are
# written per pass.
#   tools/load_baseline.sh --profile A|B|C [--runs R] [--parallel P] [--repeat N] [--transport rabbit|kafka]
#                          [--no-build] [--limit S]
#   A steady: R runs, P at a time, a new one starting as one ends.
#   B spike:  R runs started within 10 s.
#   C worker crash: A, and at minute 2 the worker is killed (whole process tree, no graceful stop) and started at once.
#   C2 (Kafka): A, and at minute 2 the worker is killed and NOT restarted: a second worker, started with the pass, takes its
#      partitions after the session timeout (10 s).
# DEV_STACK_DB names a database of the stack's own (passed on to dev_stack.sh and read by the report).
# Every bot and every build runs through tools/watch.sh. The stack is started with tools/dev_stack.sh (the dev database;
# the bots are players named l<MMDDhhmmss><profile><pass>-<n>, created before the timer, so the report reads only their runs). The worker is
# restarted before each pass, so its /metrics histograms hold that pass only.
# Since spec economy-split PR 6 the server (Runs, :5600 since spec api-gateway) and Economy (:5400) are scraped too, at the start and the end of each
# pass (they are not restarted, so the report takes the difference): the pickup delay (Runs records it since PR 2), the
# end-to-end verification, the run start's Economy call and the payout delay; and every 5 s their consumer lag gauges
# (lag.tsv), for the lag in the spike.
# Output: build/load/<stamp>-<transport>-<profile>-<pass>.json (git-ignored) and a short summary per pass, from
# tools/load_report.py. Bots and the scrapes are kept beside it in build/load/<stamp>-.../.
# The bot is excluded from the player build, so this runs from the editor project (client-godot/), like e2e.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
godot=${GODOT:-/h/Godot/Godot_v4.7.2-stable_mono_win64_console.exe}
api_url="http://127.0.0.1:5000"   # the gateway (spec api-gateway): the bots' and the accounts' URL
runs_url="http://127.0.0.1:5600"  # Runs itself, for its /metrics
worker_url="http://127.0.0.1:5100"
economy_url="http://127.0.0.1:5400"
state="$root/build/dev-stack"
# DEV_STACK: another copy of dev_stack.sh that serves prebuilt binaries (the RabbitMQ baseline after the switch was measured
# from build/load/bin-rabbit/dev_stack.sh, spec kafka-jobs 5.4); it never builds.
dev_stack=${DEV_STACK:-$root/tools/dev_stack.sh}
[[ $dev_stack != "$root/tools/dev_stack.sh" ]] && no_build_forced=1 || no_build_forced=0
party="demo.character.warrior,demo.character.cleric,demo.character.ranger,demo.character.arcanist"
profile=A runs=12 parallel=3 repeat=1 transport="" no_build=0 limit=3000
while [[ $# -gt 0 ]]; do
	case $1 in
		--profile) profile=$2; shift 2 ;;
		--runs) runs=$2; shift 2 ;;
		--parallel) parallel=$2; shift 2 ;;
		--repeat) repeat=$2; shift 2 ;;
		--transport) transport=$2; shift 2 ;;
		--no-build) no_build=1; shift ;;
		--limit) limit=$2; shift 2 ;;
		*) echo "load_baseline: unknown option $1" >&2; exit 2 ;;
	esac
done
[[ $profile =~ ^(A|B|C|C2)$ ]] || { echo "load_baseline: --profile is A, B, C or C2" >&2; exit 2; }
(( runs >= 1 && parallel >= 1 && repeat >= 1 )) || { echo "load_baseline: --runs, --parallel and --repeat are 1 or more" >&2; exit 2; }
say() { echo "load_baseline: $*"; }

stamp=$(date +%Y%m%d_%H%M%S)
mkdir -p "$root/build/load"
machine="$(powershell.exe -NoProfile -Command "(Get-CimInstance Win32_Processor | Select-Object -First 1).Name" 2> /dev/null | tr -d '\r' | head -1), $(nproc) logical cores, $(powershell.exe -NoProfile -Command "[math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)" 2> /dev/null | tr -d '\r') GB RAM, docker $(docker info --format '{{.NCPU}} CPUs {{.MemTotal}} bytes' 2> /dev/null)"
say "machine: $machine"

if (( no_build || no_build_forced )); then "$dev_stack" start --no-build || exit 1
else "$dev_stack" start || exit 1; fi
(( no_build_forced )) && [[ -z $transport ]] && { echo "load_baseline: with DEV_STACK, name the --transport" >&2; exit 2; }
if [[ -z $transport ]]; then  # what the stack runs on: the broker container that is up (asked once the stack is started)
	docker inspect -f '{{.State.Running}}' rpg-kafka-1 2> /dev/null | grep -q true && transport=kafka || transport=rabbit
fi

restart_worker() {
	local pid name
	for name in worker worker2; do   # worker2: profile C2's second worker from an earlier pass
		if [[ -s $state/$name.pid ]]; then
			pid=$(tr -d '\r\n ' < "$state/$name.pid")
			taskkill //F //T //PID "$pid" > /dev/null 2>&1 || true
			rm -f "$state/$name.pid"
		fi
	done
	"$dev_stack" start --no-build > /dev/null || { say "the worker did not come back"; return 1; }
}

{ _xtrace=$-; set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a; [[ $_xtrace == *x* ]] && set -x   # never traced: infra/.env holds secrets
psql() { timeout 30 docker compose -f "$root/infra/docker-compose.yml" exec -T postgres psql -U "$POSTGRES_USER" -d "${DEV_STACK_DB:-$POSTGRES_DB}" -tA -c "$1" < /dev/null; }
pending_of() {  # <prefix>: steps of these players' runs still undecided (Pending, not dead-lettered)
	psql "SELECT count(*) FROM run_steps s JOIN runs r USING (run_id) JOIN players p USING (player_id) WHERE p.display_name LIKE '$1-%' AND s.status = 'Pending' AND s.dead_lettered_at IS NULL" 2> /dev/null | tr -d '\r '
}

sampler_pid=""   # the running pass's lag sampler, killed when the pass ends and on any exit
trap '[[ -n $sampler_pid ]] && kill "$sampler_pid" 2> /dev/null' EXIT

run_pass() {  # <pass number>
	# The bots' names are their Keycloak usernames and so the players' display names (spec player-auth 6.4): at most 20
	# lowercase characters, or TestAccounts hashes them and the report can't find them by prefix. l<MMDDhhmmss><profile><pass>.
	local pass=$1 prefix dir="$root/build/load/$stamp-$transport-$profile-$1"
	prefix="l${stamp:4:4}${stamp:9:6}${profile,,}$1"
	(( ${#prefix} + 1 + ${#runs} <= 20 )) || { say "pass $pass: bot names like $prefix-$runs are over 20 characters (fewer --runs or --repeat)"; return 1; }
	local script="$dir/bot.txt" crash="" started n
	mkdir -p "$dir/bots"
	printf '%s\n' "# spec kafka-jobs 5.3: one bot, The Descent on a fixed four-member party, the smart policy (loadplay: autorun across the stairs)" \
		"new $party run=demo.run.descent" "wait run" "loadplay $limit" "wait ended 900" > "$script"
	say "pass $pass ($profile, $runs runs, $parallel at a time): restarting the worker for clean histograms"
	restart_worker || return 1
	# Every bot's account exists before the timer starts: the measured window holds only sign-ins, never the Keycloak admin
	# calls that create users (spec player-auth 6.4).
	"$root/tools/watch.sh" --name "load-accounts" --timeout 600 --log "$dir/accounts.log" -- \
		dotnet run "$root/tools/test_accounts.cs" -- "$api_url" $(for n in $(seq 1 "$runs"); do echo "$prefix-$n"; done) > /dev/null 2>&1 \
		|| { say "pass $pass: the bot accounts could not be created, see $dir/accounts.log"; return 1; }
	scrape() {  # <url> <file>: one /metrics scrape, bounded; a failed one (HTTP error, timeout) leaves no file, so no delta
		curl -sf -m 5 "$1/metrics" > "$2" || { rm -f "$2"; say "pass $pass: no scrape of $1"; }
	}
	lag_sampler() {  # every 5 s: <unix s> <series> <value> for the consumer lag gauges of Runs and Economy
		while :; do
			local now; now=$(date +%s.%N)
			{ curl -s -m 3 "$runs_url/metrics"; curl -s -m 3 "$economy_url/metrics"; } 2> /dev/null \
				| grep -E '^rpg_(verify|economy)_consumer_lag\{' | awk -v t="$now" '{ print t "\t" $1 "\t" $2 }' >> "$dir/lag.tsv"
			sleep 5
		done
	}
	started=$(date +%s)
	local -a bots=()
	bot() {  # <n>
		RPG_TEST_ACCOUNTS_READY=1 RPG_DEV_COMMANDS_DIR="$dir/bots/$1-commands" "$root/tools/watch.sh" --name "load-$1" --timeout $((limit + 1200)) --log "$dir/bots/$1.log" -- \
			"$godot" --headless --path "$root/client-godot" --quit-after 2000000000 res://game/tools/dev_run.tscn -- \
			--script "$script" --commands "$root/tools/load_commands" --out "$dir/bots/$1.json" --server "$api_url" --player "$prefix-$1" > /dev/null 2>&1
		echo $? > "$dir/bots/$1.exit"
	}
	if [[ $profile == C2 ]]; then  # the second worker joins the group before the bots start (its own static id)
		WORKER_NAME=worker2 WORKER_PORT=5101 WORKER_INSTANCE=dev-worker-2 "$dev_stack" start --no-build > "$dir/worker2.log" 2>&1 \
			|| { say "the second worker did not start"; return 1; }
	fi
	# From here the pass always reaches the sampler's kill below (no early return); the EXIT trap covers an interrupt.
	scrape "$runs_url" "$dir/server-metrics-start.txt"
	scrape "$economy_url" "$dir/economy-metrics-start.txt"
	lag_sampler & sampler_pid=$!
	crasher() {  # profile C: the kill at minute 2, then an immediate start (as the restart policy would); C2: no restart
		sleep 120
		curl -s -m 5 "$worker_url/metrics" > "$dir/worker-metrics-before-crash.txt"
		date +%s.%N > "$dir/crash-at"
		local pid; pid=$(tr -d '\r\n ' < "$state/worker.pid")
		taskkill //F //T //PID "$pid" > /dev/null 2>&1
		rm -f "$state/worker.pid"
		if [[ $profile == C ]]; then
			"$dev_stack" start --no-build > "$dir/crash-restart.log" 2>&1
			date +%s.%N > "$dir/restarted-at"
		fi
	}
	local crash_pid=""
	[[ $profile == C* ]] && { crasher & crash_pid=$!; }
	for n in $(seq 1 "$runs"); do
		if [[ $profile == B ]]; then
			bot "$n" & bots+=($!)
			sleep "$(awk -v r="$runs" 'BEGIN { printf "%.2f", 10 / r }')"
		else
			while (( $(jobs -rp | grep -vcE "^(${crash_pid:-x}|$sampler_pid)$") >= parallel )); do sleep 1; done   # bots only
			bot "$n" & bots+=($!)
		fi
	done
	for pid in "${bots[@]}"; do wait "$pid"; done
	[[ -n $crash_pid ]] && wait "$crash_pid"
	say "pass $pass: every bot ended; waiting for the last verdicts"
	local left until=$((SECONDS + 1200))
	while (( SECONDS < until )); do
		left=$(pending_of "$prefix")
		[[ $left == 0 ]] && break
		sleep 2
	done
	# Economy pays after Runs' relay publishes the ActionVerified: wait (bounded) until Runs' outbox is drained and Economy's
	# payout group has read everything, so the end scrape holds the pass's last payouts too. Both are gauges recomputed every
	# Monitors:Interval (15 s), so a zero counts only once it is read again at least 16 s later (never a stale first zero).
	# No Economy on this stack (a pre-4b build, the RabbitMQ baseline): no payouts to wait for.
	local paid_until=$((SECONDS + 300)) idle_since=-1 drained
	[[ -f $dir/economy-metrics-start.txt ]] || paid_until=$SECONDS
	while (( SECONDS < paid_until )); do
		# A failed scrape or a gauge not published yet prints "?", never a zero.
		drained=$( { curl -sf -m 3 "$runs_url/metrics" \
				| awk '/^rpg_outbox_pending\{/ && /destination="kafka"/ { s += $2; n++ } END { print "outbox " (n ? s + 0 : "?") }'
			curl -sf -m 3 "$economy_url/metrics" \
				| awk '/^rpg_economy_consumer_lag\{/ && /group="rpg-economy-runs"/ { s += $2; n++ } END { print "lag " (n ? s + 0 : "?") }'
			} 2> /dev/null | tr '\n' ' ')
		if [[ $drained == "outbox 0 lag 0 " ]]; then
			(( idle_since < 0 )) && idle_since=$SECONDS
			(( SECONDS - idle_since >= 16 )) && break
		else
			idle_since=-1
		fi
		sleep 2
	done
	[[ -f $dir/economy-metrics-start.txt ]] && (( SECONDS >= paid_until )) && say "pass $pass: Runs' outbox or Economy's payouts not drained after 300 s; the payout delay misses the tail"
	kill "$sampler_pid" 2> /dev/null; wait "$sampler_pid" 2> /dev/null; sampler_pid=""
	curl -s -m 5 "$worker_url/metrics" > "$dir/worker-metrics-end.txt"
	scrape "$runs_url" "$dir/server-metrics-end.txt"
	scrape "$economy_url" "$dir/economy-metrics-end.txt"
	[[ $profile == C2 ]] && curl -s -m 5 "http://127.0.0.1:5101/metrics" > "$dir/worker2-metrics-end.txt"
	local failed; failed=$(grep -Lx 0 "$dir"/bots/*.exit 2> /dev/null | wc -l)
	(( failed )) && say "pass $pass: $failed bot(s) did not exit 0, see $dir/bots/"
	local -a metrics=()
	for scrape in "$dir"/worker-metrics-end.txt "$dir"/worker2-metrics-end.txt; do
		[[ -s $scrape ]] && metrics+=(--metrics "$scrape")
	done
	[[ -f $dir/worker-metrics-before-crash.txt ]] && metrics+=(--metrics "$dir/worker-metrics-before-crash.txt") \
		&& crash=$(cat "$dir/crash-at")
	python -I "$root/tools/load_report.py" --prefix "$prefix" --transport "$transport" --profile "$profile" \
		--out "$root/build/load/$stamp-$transport-$profile-$pass.json" "${metrics[@]}" ${crash:+--crash "$crash"} \
		--started "$started" --bots "$dir/bots" --machine "$machine" \
		--server-metrics "$dir/server-metrics-start.txt" "$dir/server-metrics-end.txt" \
		--economy-metrics "$dir/economy-metrics-start.txt" "$dir/economy-metrics-end.txt" --lag "$dir/lag.tsv"
}

code=0
for pass in $(seq 1 "$repeat"); do run_pass "$pass" || code=1; done
say "done: build/load/$stamp-$transport-$profile-*.json"
exit $code
