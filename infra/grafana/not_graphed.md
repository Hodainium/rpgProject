# Instruments on no panel and no alert

Spec observability O14: every instrument a service publishes is read by a panel in `provisioning/dashboards/` or a rule in
`infra/prometheus/alerts.yml`, or is listed here with one line why. `DashboardTests.Every_instrument_is_graphed_or_listed`
(`tests/Rpg.Hosting.Tests`) checks it both ways: a new instrument fails until it is graphed or listed, and a listed one fails
once a panel reads it or it is gone. One line per instrument, its Prometheus name first:

- `rpg_build_info`: always 1; its labels (`service`, `version`) say which build runs. An info metric to read in Explore or
  join onto another query (`* on(job) group_left(version) rpg_build_info`), not a series to watch.
- `rpg_proxy_unavailable_total`: the gateway's own 503, 504 and 502 by cluster and error (spec `api-gateway` 5.1). Graphed and
  alerted (`gateway.json`, `GatewayUpstreamUnreachable`) in the slice's PR 2; this line leaves with it.
