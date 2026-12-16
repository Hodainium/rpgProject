#!/usr/bin/env bash
# Spec apache-kafka AK2 (review fix 1): the broker's JVM flags reach the broker process only. Compose sets RPG_BROKER_HEAP and
# RPG_BROKER_AGENT, never KAFKA_HEAP_OPTS / KAFKA_OPTS, which every kafka-*.sh in the container would inherit. They are
# exported here, in the broker's own process tree, and the image's start script runs as usual. (Its one-off storage setup step
# runs before the broker in this same tree, so it also gets them; it exits before the broker binds the agent's port.)
set -euo pipefail
export KAFKA_HEAP_OPTS="${RPG_BROKER_HEAP:-}"
export KAFKA_OPTS="${RPG_BROKER_AGENT:-}"
exec /etc/kafka/docker/run "$@"
