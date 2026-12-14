#!/usr/bin/env bash
# Spec live-dashboard 6.5b: the Analytics image serves the dashboard it was built with (L18). On demand and before a PR that
# changes the image or the site (Docker required; the first build pulls the Node and .NET images).
#   tools/analytics_image_check.sh [--no-build] [--image NAME] [--port N]
# Builds infra/analytics/Dockerfile (through tools/watch.sh), starts the image on its own (127.0.0.1:<port>, default 5290) with the
# compose service's realm and no database, broker or Redis: none of these checks needs them, and the service starts while its
# dependencies are down. It never touches the compose stack or a host-run Analytics on :5200. Then, over HTTP:
#   /                         index.html, with the Content-Security-Policy and no-cache
#   a hashed asset of it      served with its type and "immutable"
#   a page path (/players)    falls back to index.html
#   dashboard-config          anonymous, names the compose realm (rpg-test) and the rpg-dashboard client
#   /api/v1/analytics/now     401 without a token
#   an unknown /api/ path     404, not the page
# and that the image holds no node_modules (the runtime stage copies dist only). Exit 0 all pass, 1 any failure, 124 a stall.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
image=rpg-analytics:check
port=5290
build=1
while [[ $# -gt 0 ]]; do
	case $1 in
		--no-build) build=0; shift ;;
		--image) image=$2; shift 2 ;;
		--port) port=$2; shift 2 ;;
		*) echo "analytics_image_check.sh: unknown option $1" >&2; exit 2 ;;
	esac
done
docker() { OTEL_EXPORTER_OTLP_ENDPOINT= command docker "$@"; }
command -v docker > /dev/null 2>&1 || { echo "analytics_image_check.sh: docker not found"; exit 1; }
out="$root/build/image_check/analytics-$(date +%Y%m%d_%H%M%S)"
mkdir -p "$out"
realm="http://127.0.0.1:8080/realms/rpg-test"   # the compose analytics service's Auth__Authority
base="http://127.0.0.1:$port"
container="rpg-analytics-check-$$"
failures=0
ok() { echo "ok   $*"; }
fail() { echo "FAIL $*"; failures=$((failures + 1)); }

if (( build )); then
	echo "analytics_image_check.sh: building $image"
	"$root/tools/watch.sh" --name analytics-image-build --idle 600 --timeout 3600 --log "$out/build.log" -- \
		docker build -f "$root/infra/analytics/Dockerfile" -t "$image" "$root"
	code=$?
	(( code == 124 )) && { echo "FAIL the build stalled, see $out/build.log"; exit 124; }
	(( code == 0 )) || { echo "FAIL build (exit $code), see $out/build.log"; tail -20 "$out/build.log" | tr -d '\r'; exit 1; }
fi

cleanup() { docker rm -f "$container" > /dev/null 2>&1 || true; }
trap cleanup EXIT
MSYS_NO_PATHCONV=1 docker run -d --name "$container" -p "127.0.0.1:$port:5200" \
	-e ASPNETCORE_ENVIRONMENT=Development -e Urls=http://0.0.0.0:5200 \
	-e "Auth__Authority=$realm" -e Auth__RequireHttpsMetadata=false \
	-e "ConnectionStrings__Analytics=Host=127.0.0.1;Port=1;Database=none;Username=none" \
	-e "ConnectionStrings__Redis=127.0.0.1:1,abortConnect=false" -e Kafka__BootstrapServers=127.0.0.1:1 \
	-e Analytics__ConsumerEnabled=false -e Analytics__EconomyConsumerEnabled=false -e Analytics__ChallengesConsumerEnabled=false \
	-e Analytics__RefreshEnabled=false \
	"$image" > "$out/container.id" 2> "$out/run.err" || { echo "FAIL could not start $image"; cat "$out/run.err"; exit 1; }

up=0
for _ in $(seq 1 120); do
	curl -sf -m 2 "$base/health/live" > /dev/null 2>&1 && { up=1; break; }
	sleep 0.5
done
if (( ! up )); then
	echo "FAIL the image did not answer on $base/health/live within 60 s"
	docker logs "$container" > "$out/container.log" 2>&1; tail -20 "$out/container.log" | tr -d '\r'
	exit 1
fi

get() {  # <path> <name>: headers to $out/<name>.headers, body to $out/<name>.body; prints the status
	curl -s -m 10 -D "$out/$2.headers" -o "$out/$2.body" -w '%{http_code}' "$base$1"
}
header() { grep -i "^$2:" "$out/$1.headers" | head -1 | cut -d: -f2- | tr -d '\r' | sed 's/^ *//'; }

status=$(get / index)
csp=$(header index content-security-policy)
if [[ $status == 200 && $(header index content-type) == text/html* && $csp == *"script-src 'self'"* \
	&& $csp == *"connect-src 'self' http://127.0.0.1:8080"* && $(header index cache-control) == *no-cache* ]] \
	&& grep -q '<div id="root">' "$out/index.body"; then
	ok "/ is index.html with the CSP and no-cache"
else
	fail "/: status $status, type '$(header index content-type)', csp '$csp', cache '$(header index cache-control)'"
fi

asset=$(grep -oE '/assets/[A-Za-z0-9._-]+\.js' "$out/index.body" | head -1)
if [[ -n $asset ]]; then
	status=$(get "$asset" asset)
	if [[ $status == 200 && $(header asset content-type) == text/javascript* && $(header asset cache-control) == *immutable* ]]; then
		ok "$asset is served with its type and immutable"
	else
		fail "$asset: status $status, type '$(header asset content-type)', cache '$(header asset cache-control)'"
	fi
else
	fail "index.html names no hashed script under /assets/"
fi

status=$(get /players page)
if [[ $status == 200 ]] && cmp -s "$out/index.body" "$out/page.body"; then ok "/players falls back to index.html"; else fail "/players: status $status, not index.html"; fi

status=$(get /api/v1/analytics/dashboard-config config)
if [[ $status == 200 ]] && grep -q "\"authority\":\"$realm\"" "$out/config.body" && grep -q '"clientId":"rpg-dashboard"' "$out/config.body"; then
	ok "dashboard-config is anonymous and names $realm"
else
	fail "dashboard-config: status $status, $(head -c 300 "$out/config.body")"
fi

status=$(get /api/v1/analytics/now now)
[[ $status == 401 ]] && ok "/api/v1/analytics/now without a token is 401" || fail "/api/v1/analytics/now without a token: $status"

status=$(get /api/v1/nothing/here unknown)
if [[ $status == 404 ]] && ! grep -q '<div id="root">' "$out/unknown.body"; then ok "an unknown /api/ path is 404, not the page"; else fail "an unknown /api/ path: status $status"; fi

modules=$(MSYS_NO_PATHCONV=1 docker run --rm --entrypoint sh "$image" -c 'find / -xdev -type d -name node_modules 2> /dev/null | head -3' | tr -d '\r')
[[ -z $modules ]] && ok "the image holds no node_modules" || fail "the image holds node_modules: $modules"

docker logs "$container" > "$out/container.log" 2>&1
echo "analytics_image_check.sh: $failures failure(s) (logs in $out)"
(( failures == 0 ))
