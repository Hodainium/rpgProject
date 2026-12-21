#!/usr/bin/env bash
# Spec tiered-storage F7: the five fact topics keep every fact. On a tiered topic a finite retention deletes the copy in S3 too.
#   tools/fact_topics.sh check   names this stack's fact topics that expire (DEV_STACK_DB as in tools/dev_stack.sh). Exit 0: none.
#   tools/fact_topics.sh keep    every stack's fact topics on the broker that expire keep everything again (tools/dev_stack.sh start
#                                runs it: a topic made before 7d may still have 30 days, and services never change a topic).
# Exit 1: some expire (still); 2: Kafka did not answer.
set -uo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
[[ ${1:-} == check || ${1:-} == keep ]] || { sed -n 2,6p "$0" | sed 's/^# \{0,1\}//'; exit 2; }
kafka_cli() {  # <tool> [args]: without the broker's JVM flags (spec apache-kafka AK2)
	local tool=$1; shift
	MSYS2_ARG_CONV_EXCL='/opt/kafka/' docker compose -f "$root/infra/docker-compose.yml" exec -T -e KAFKA_OPTS= -e KAFKA_HEAP_OPTS=-Xmx256m kafka \
		timeout 60 "/opt/kafka/bin/$tool.sh" --bootstrap-server localhost:9092 "$@" < /dev/null 2>&1
}
expiring() {  # a topic without a retention of its own has the broker's 30 days
	local described own=""
	[[ $1 == check ]] && own="${DEV_STACK_DB:+$DEV_STACK_DB.}"
	described=$(kafka_cli kafka-topics --describe) || return 1
	tr -d '\r' <<< "$described" | awk -v own="$own" -v all="$([[ $1 == keep ]] && echo 1)" '
		$1 == "Topic:" && /PartitionCount:/ {
			name = $2
			if (name !~ /(^|[.])(run[.](actions|facts|verified)|economy[.]facts|challenge[.]facts)$/) next
			rest = name; sub(/(run[.](actions|facts|verified)|economy[.]facts|challenge[.]facts)$/, "", rest)
			if (!all && rest != own) next
			configs = $0; sub(/.*Configs: */, "", configs)
			configs = "," configs ","
			if (configs !~ /,retention[.]ms=-1,/ || (configs ~ /,retention[.]bytes=/ && configs !~ /,retention[.]bytes=-1,/)) print name
		}'
}
names=$(expiring "$1") || { echo "fact_topics: Kafka did not answer" >&2; exit 2; }
[[ -n $names ]] || exit 0
if [[ $1 == keep ]]; then
	for topic in $names; do kafka_cli kafka-configs --alter --entity-type topics --entity-name "$topic" --add-config retention.ms=-1,retention.bytes=-1 > /dev/null; done
	left=$(expiring keep) || { echo "fact_topics: Kafka did not answer" >&2; exit 2; }
	[[ -n $left ]] || { echo "fact_topics: kept only for a time until now, they keep every fact again: $(xargs <<< "$names")"; exit 0; }
	names=$left
fi
echo "fact_topics: these delete facts after a time: $(xargs <<< "$names")"
exit 1
