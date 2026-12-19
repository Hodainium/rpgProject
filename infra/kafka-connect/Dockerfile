# syntax=docker/dockerfile:1.7
# Spec data-lake DL2: the Kafka Connect worker that copies every fact into the lake. The same pinned Apache Kafka image as the
# broker (LakePinTests), with Confluent's S3 sink connector from Confluent Hub (Confluent Community License 1.0: free to use and
# run; it bars only offering it as a competing service) and the Prometheus JMX exporter agent the broker has (apache-kafka AK5).
# Both downloads are pinned and their checksums checked.
FROM apache/kafka:4.4.0 AS plugins
USER root
ADD --checksum=sha256:53442ec54558901395ae83e1eb1ae1874c7f25b4262a12a469315202e7acd61d \
    https://hub-downloads.confluent.io/api/plugins/confluentinc/kafka-connect-s3/versions/12.1.16/confluentinc-kafka-connect-s3-12.1.16.zip \
    /tmp/s3.zip
RUN mkdir -p /opt/rpg/plugins && unzip -q -o /tmp/s3.zip -d /opt/rpg/plugins

FROM apache/kafka:4.4.0
COPY --from=plugins /opt/rpg/plugins /opt/rpg/plugins
ADD --checksum=sha256:0ad843261c567d1924a017d542e14c40f2afff523d940c25ee000742fde4b3a9 --chmod=0644 \
    https://github.com/prometheus/jmx_exporter/releases/download/1.7.0/jmx_prometheus_javaagent-1.7.0.jar \
    /opt/rpg/jmx_prometheus_javaagent.jar
COPY --chmod=0644 jmx-exporter.yml worker.properties /etc/kafka-connect/
COPY --chmod=0755 connect.sh /opt/rpg/connect.sh

# --chmod applies to the folders COPY creates as well: make them readable for the image's user again.
USER root
RUN chmod 0755 /opt/rpg /etc/kafka-connect
USER appuser

CMD ["/opt/rpg/connect.sh"]
