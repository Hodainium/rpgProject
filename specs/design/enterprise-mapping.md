# Enterprise mapping

Internal design note, kept off the README on purpose. How each part of this project corresponds to the enterprise
infrastructure it is modelled on.

| Component | Tech here | Analogous to | Fit |
|---|---|---|---|
| Service layer | ASP.NET Core 10 REST (`src/Rpg.GameServerApi`) | BAS-style services: contracts, request context, deadlines | Conceptual |
| Replay verifiers | Headless Godot worker pool | Versioned calculation workers in a managed compute pool | Architectural, not technological |
| Work queues | RabbitMQ | BlazingMQ | Strong |
| Event log | None (spec `drop-kafka`, 2026-11-29: no reader existed; the tables are the record) | BMS Kafka | Deliberately not used; see `specs/design/kafka-decision.md` |
| Game analytics | Postgres views and aggregates over the tables, read by the dashboard | Reporting / data products over the system of record | Conceptual |
| Relational store | PostgreSQL | Managed Postgres; Comdb2 patterns | Strong, not one-to-one |
| Cache / coordination | Redis | Cache and duplicate-work suppression (not the source of correctness) | Strong |
| Observability | Prometheus + Grafana + OpenTelemetry | GUTS metrics, Grafana, distributed tracing | Strong |
| Admin UI | React/TS (`web-dashboard`) | BBUI-style web frontend | Strong |
| Load testing | Locust (`load-test`) | Load, capacity and failure testing | Strong |
