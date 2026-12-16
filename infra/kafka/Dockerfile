# syntax=docker/dockerfile:1.7
# Spec apache-kafka AK1, AK5: the broker's image. The official Apache Kafka image (JVM), pinned; the same tag is
# StackFixture.KafkaImage in the tests (KafkaPinTests). Adds the Prometheus JMX exporter as a Java agent (Apache 2.0, pinned,
# checksum checked) and its allowlist, and a small entrypoint wrapper that hands the heap and the agent to the broker only
# (AK2: never container-wide, so a kafka-*.sh started by docker compose exec or the healthcheck neither reserves 1 GB nor
# binds the agent's port). Slice 7c adds the tiered-storage plugin here.
FROM apache/kafka:4.4.0

ADD --checksum=sha256:0ad843261c567d1924a017d542e14c40f2afff523d940c25ee000742fde4b3a9 --chmod=0644 \
    https://github.com/prometheus/jmx_exporter/releases/download/1.7.0/jmx_prometheus_javaagent-1.7.0.jar \
    /opt/rpg/jmx_prometheus_javaagent.jar
COPY --chmod=0644 jmx-exporter.yml /etc/kafka/jmx-exporter.yml
COPY --chmod=0755 broker.sh /opt/rpg/broker.sh

# The log directory on the named volume kafkadata: created here, owned by the image's user, so a fresh volume takes that owner.
USER root
RUN mkdir -p /var/lib/kafka/data && chown appuser:appuser /var/lib/kafka/data && chmod 0755 /opt/rpg
USER appuser

CMD ["/opt/rpg/broker.sh"]
