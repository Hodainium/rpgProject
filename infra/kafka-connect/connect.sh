#!/usr/bin/env bash
# Spec data-lake DL2: starts the Connect worker. The heap and the metrics agent reach this process only (as infra/kafka/broker.sh
# does for the broker), so a CLI started in the container inherits neither. Settings that differ between compose and the tests
# come from the environment: the broker's address, and RPG_CONNECT_EXTRA (more worker settings, one per line; tests only).
set -euo pipefail
properties=/tmp/worker.properties
{
	cat /etc/kafka-connect/worker.properties
	echo
	echo "bootstrap.servers=${RPG_CONNECT_BOOTSTRAP:?the broker to connect to}"
	echo "${RPG_CONNECT_EXTRA:-}"
} > "$properties"
export KAFKA_HEAP_OPTS="${RPG_CONNECT_HEAP:--Xms256m -Xmx512m}"
export KAFKA_OPTS="-javaagent:/opt/rpg/jmx_prometheus_javaagent.jar=9404:/etc/kafka-connect/jmx-exporter.yml"
exec /opt/kafka/bin/connect-distributed.sh "$properties"
