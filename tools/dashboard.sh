#!/usr/bin/env bash
# Spec live-dashboard L16: the web dashboard's steps, each through tools/watch.sh (a stall is killed and reported, exit 124).
#   tools/dashboard.sh install   npm ci (the committed package-lock.json; Node 22, web-dashboard/.nvmrc)
#   tools/dashboard.sh test      the type check, the Vitest suite and a production build (spec 6.4)
#   tools/dashboard.sh build     writes web-dashboard/dist, which Rpg.Analytics serves (Analytics:DashboardPath); a host-run
#                                Analytics (tools/dev_stack.sh start --dashboard) serves the new files at the next page load
#   tools/dashboard.sh dev       the Vite dev server on http://127.0.0.1:5173 with live reload, forwarding /api/v1/analytics/ to
#                                the Analytics on :5200; runs until Ctrl+C (not watched: it is meant to stay up)
# install runs on its own when web-dashboard/node_modules is missing. dotnet build never runs Node: this script is the one entry.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
web="$root/web-dashboard"
logs="$root/build/dashboard"
mkdir -p "$logs"

command -v npm > /dev/null 2>&1 || { echo "dashboard.sh: npm not found (Node 22, see web-dashboard/.nvmrc)" >&2; exit 1; }
major=$(node -p 'process.versions.node.split(".")[0]' 2> /dev/null)
[[ $major == "$(tr -d '\r\n ' < "$web/.nvmrc")" ]] || echo "dashboard.sh: note: Node $(node -v) here, web-dashboard/.nvmrc asks for $(tr -d '\r\n' < "$web/.nvmrc")"

step() {  # <name> <timeout s> <npm args...>
	local name=$1 timeout=$2; shift 2
	(cd "$web" && "$root/tools/watch.sh" --name "dashboard-$name" --idle 300 --timeout "$timeout" --log "$logs/$name.log" -- npm "$@")
	local code=$?
	if (( code == 0 )); then
		echo "ok   $name"
	else
		echo "FAIL $name (exit $code), see $logs/$name.log"
		tail -25 "$logs/$name.log" | tr -d '\r'
	fi
	return $code
}

install() { step install 900 ci --no-fund --no-audit; }
ensure_installed() { [[ -d $web/node_modules ]] || install; }

case ${1:-} in
	install) install ;;
	test)
		ensure_installed || exit $?
		step typecheck 600 run typecheck || exit $?
		step vitest 900 run test || exit $?
		step build 600 run build || exit $?
		grep -E "Tests +[0-9]+ passed" "$logs/vitest.log" | tr -d '\r' | sed 's/\x1b\[[0-9;]*m//g' ;;
	build)
		ensure_installed || exit $?
		step build 600 run build || exit $?
		echo "dashboard.sh: built $web/dist" ;;
	dev)
		ensure_installed || exit $?
		cd "$web" && exec npm run dev ;;
	*) sed -n 2,10p "$0" | sed 's/^# \{0,1\}//'; exit 2 ;;
esac
