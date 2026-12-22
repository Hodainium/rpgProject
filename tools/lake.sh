#!/usr/bin/env bash
# Spec data-lake: the fact archive (the Kafka Connect sink of compose profile lake and its bucket). Replaced by Kafka's tiered storage
# (spec tiered-storage), which removes it in its second PR.
#   tools/lake.sh check    is the lake complete? Reads every file of the five fact topics and compares them with the topics and the
#                          sink's offsets. Exit 0: complete; 1: not (each reason is printed); 2: Kafka or the store did not answer.
#   DEV_STACK_DB=<name>    that stack's topics, as in tools/dev_stack.sh.
# Local only: the compose infra of infra/docker-compose.yml. Secrets come from infra/.env and are never printed.
# Needs Rpg.Analytics built (tools/dev_stack.sh start builds it).
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
die() { echo "lake: $*" >&2; exit 2; }
[[ ${1:-} == check ]] || { sed -n 2,9p "$0" | sed 's/^# \{0,1\}//'; exit 2; }
if [[ -n ${DEV_STACK_DB:-} ]]; then
	[[ $DEV_STACK_DB =~ ^[a-z_][a-z0-9_]*$ ]] || die "DEV_STACK_DB is lower-case letters, digits and _ only"
	export "Kafka__TopicPrefix=$DEV_STACK_DB."
fi
[[ -f $root/infra/.env ]] || die "infra/.env is missing (copy infra/.env.example)"
{ set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a   # never traced: secrets
export "Lake__AccessKey=${LAKE_ACCESS_KEY:-}" "Lake__SecretKey=${LAKE_SECRET_KEY:-}"
analytics=${LAKE_ANALYTICS_DIR:-$root/src/Rpg.Analytics/bin/Debug/net10.0}   # tools/analytics_rebuild.sh has a build of its own
[[ -f $analytics/Rpg.Analytics.dll ]] || die "Rpg.Analytics is not built: dotnet build src/Rpg.Analytics"
cd "$analytics" && ASPNETCORE_ENVIRONMENT=Development exec dotnet Rpg.Analytics.dll --lake-check
