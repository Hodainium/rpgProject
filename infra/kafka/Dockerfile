# syntax=docker/dockerfile:1.7
# Spec apache-kafka AK1, AK5: the broker's image. The official Apache Kafka image (JVM), pinned; the same tag is
# StackFixture.KafkaImage in the tests (KafkaPinTests). Adds the Prometheus JMX exporter as a Java agent (Apache 2.0, pinned,
# checksum checked) and its allowlist, and a small entrypoint wrapper that hands the heap and the agent to the broker only
# (AK2: never container-wide, so a kafka-*.sh started by docker compose exec or the healthcheck neither reserves 1 GB nor
# binds the agent's port).
#
# Spec tiered-storage TS2: Aiven's remote storage plugin (Apache 2.0, pinned, checksum checked), which keeps the fact topics' closed
# segments in an S3 store. Its libraries stay in their own folders: the broker loads them in a class loader of their own.
FROM apache/kafka:4.4.0 AS tiered
ADD --checksum=sha256:8dab47726d459b9764796eca4952cfab79b1784ede93265911e423b83c11717a --chmod=0644 \
    https://github.com/Aiven-Open/tiered-storage-for-apache-kafka/releases/download/v1.2.1/core-1.2.1.tgz /tmp/core.tgz
ADD --checksum=sha256:9ae476e0f4a69e00a8adfa014e40ee179ee387bd92f58f02974f0cd942f18982 --chmod=0644 \
    https://github.com/Aiven-Open/tiered-storage-for-apache-kafka/releases/download/v1.2.1/s3-1.2.1.tgz /tmp/s3.tgz
USER root
RUN mkdir -p /tiered/core /tiered/s3 \
    && tar -xzf /tmp/core.tgz -C /tiered/core --strip-components=1 --no-same-owner \
    && tar -xzf /tmp/s3.tgz -C /tiered/s3 --strip-components=1 --no-same-owner \
    && chmod -R a+rX /tiered

FROM apache/kafka:4.4.0

ADD --checksum=sha256:0ad843261c567d1924a017d542e14c40f2afff523d940c25ee000742fde4b3a9 --chmod=0644 \
    https://github.com/prometheus/jmx_exporter/releases/download/1.7.0/jmx_prometheus_javaagent-1.7.0.jar \
    /opt/rpg/jmx_prometheus_javaagent.jar
COPY --chmod=0644 jmx-exporter.yml /etc/kafka/jmx-exporter.yml
COPY --chmod=0755 broker.sh /opt/rpg/broker.sh
COPY --from=tiered /tiered /opt/rpg/tiered

# The log directory on the named volume kafkadata: created here, owned by the image's user, so a fresh volume takes that owner. The
# plugin's cache of chunks read back from S3 stays in the container (the plugin empties it at each start).
USER root
RUN mkdir -p /var/lib/kafka/data /var/cache/kafka-chunks && chown appuser:appuser /var/lib/kafka/data /var/cache/kafka-chunks \
    && chmod 0755 /opt/rpg
USER appuser

CMD ["/opt/rpg/broker.sh"]
