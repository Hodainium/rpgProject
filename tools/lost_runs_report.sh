#!/usr/bin/env bash
# Lost runs by verification state (spec game-analytics G14, run-verify 2.6; user 2026-12-05). Since 2026-12-05 every queued
# end closes a final step and a Lost run is verified once that step's replay ended the run Lost, whatever killed the party.
# So a Lost run started after that shows `verified`, or `still verifying` while steps are pending (a rejected one becomes a
# Rejected run, not listed). An `unverified tail` row (by the action before the end) is a run that ended before the rule:
# nothing re-runs older runs. A report, NOT a test; any new unverified tail is worth a look.
#   tools/lost_runs_report.sh [days, default 30]        (DEV_STACK_DB picks the database, as in tools/dev_stack.sh)
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
days=${1:-30}
[[ $days =~ ^[0-9]+$ ]] || { echo "usage: tools/lost_runs_report.sh [days]" >&2; exit 2; }
[[ -f $root/infra/.env ]] || { echo "lost_runs_report: infra/.env missing (copy infra/.env.example)" >&2; exit 1; }
{ _xtrace=$-; set +x; } 2> /dev/null; set -a; source <(tr -d '\r' < "$root/infra/.env"); set +a; [[ $_xtrace == *x* ]] && set -x   # never traced: infra/.env holds secrets
db=${DEV_STACK_DB:-$POSTGRES_DB}
[[ $db =~ ^[A-Za-z0-9_]+$ ]] || { echo "lost_runs_report: odd database name: $db" >&2; exit 2; }

echo "Lost runs of the last $days day(s) in $db, by verification state:"
docker compose -f "$root/infra/docker-compose.yml" exec -T postgres psql -U "$POSTGRES_USER" -d "$db" -v ON_ERROR_STOP=1 \
	-P footer=off -c "
WITH lost AS (
  SELECT r.run_id, r.last_seq, r.verified_seq,
         EXISTS (SELECT 1 FROM run_steps s WHERE s.run_id = r.run_id AND s.epoch = r.epoch AND s.status = 'Pending') AS pending,
         (SELECT a.type FROM run_actions a WHERE a.run_id = r.run_id AND a.seq = r.last_seq - 1) AS dying
  FROM runs r
  WHERE r.status = 'Lost' AND r.ended_at >= now() - make_interval(days => $days)
    AND (r.compacted_at IS NOT NULL OR EXISTS (SELECT 1 FROM run_steps s WHERE s.run_id = r.run_id))   -- run-verify runs only (a compacted one kept no steps)
)
SELECT CASE
         WHEN verified_seq >= last_seq THEN 'verified'
         WHEN pending THEN 'still verifying'
         ELSE 'unverified tail, the action before the end: ' || coalesce(dying, '?')
       END AS state,
       count(*) AS runs,
       round(100.0 * count(*) / sum(count(*)) OVER (), 1) AS pct,
       round(avg(last_seq - verified_seq), 1) AS avg_unverified_actions
FROM lost GROUP BY 1 ORDER BY 2 DESC" < /dev/null
