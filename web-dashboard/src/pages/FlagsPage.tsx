// Spec live-dashboard L12 (ops-admin only), game-analytics G16: hints for a person to review, never evidence.
import { flagsSchema } from '../api/schemas';
import { slowPollMs, useAnalytics } from '../app/queries';
import { PlayerCell } from '../components/PlayerCell';
import { AsOf, QueryError, UnreachableBanner } from '../components/Status';
import { useNow } from '../components/useNow';
import { flagThresholds, highlights } from '../lib/flags';
import { n } from '../lib/format';

export function FlagsPage() {
  const now = useNow();
  const result = useAnalytics(['flags'], 'flags?limit=200', flagsSchema, slowPollMs);
  const rows = result.data?.rows ?? [];
  const mark = (on: boolean) => (on ? 'num attention' : 'num');

  return (
    <>
      <div className="title-row">
        <h1>Review flags</h1>
        <span className="muted">ops-admin only · runs started in the last 7 days ·{' '}</span>
        <AsOf asOf={result.data?.asOf} now={now} every="every 60 s" />
      </div>
      <div role="note" className="banner muted-banner">
        Hints for a person to look at, never evidence. Nothing here acts on an account. A player is listed with at least one
        abandoned run, rollback or fast-gap action; sorted by fast-gap actions, then rollbacks, then abandoned runs.
      </div>
      <UnreachableBanner queries={[result]} asOf={result.data?.asOf} />
      <QueryError query={result} />
      <div className="table-box panel-flat">
        <table className="t">
          <thead>
            <tr>
              <th scope="col">Player (name, tag, account id)</th>
              <th scope="col" className="num">Runs</th>
              <th scope="col" className="num">Abandoned</th>
              <th scope="col" className="num">Rollbacks</th>
              <th scope="col" className="num">Fast-gap actions</th>
            </tr>
          </thead>
          <tbody>
            {rows.length === 0 ? (
              <tr><td colSpan={5} className="muted">{result.data ? 'Nothing to review.' : 'Loading…'}</td></tr>
            ) : (
              rows.map((row) => {
                const h = highlights(row);
                return (
                  <tr key={row.playerId}>
                    <td><PlayerCell playerId={row.playerId} displayName={row.displayName} /></td>
                    <td className="num">{n(row.runs)}</td>
                    <td className={mark(h.abandoned)} data-flagged={h.abandoned}>{n(row.abandoned)}</td>
                    <td className={mark(h.rollbacks)} data-flagged={h.rollbacks}>{n(row.rollbacks)}</td>
                    <td className={mark(h.fastGap)} data-flagged={h.fastGap}>{n(row.fastGapActions)}</td>
                  </tr>
                );
              })
            )}
          </tbody>
        </table>
      </div>
      <p className="footnote">
        Fast-gap: actions played very soon after the previous one (Analytics:FastGapMs, client clock). Orange marks a value worth a
        look: {flagThresholds.abandonedShare * 100} % or more of the runs abandoned, {flagThresholds.rollbacksPerRun} or more
        rollbacks per run, {flagThresholds.fastGapActions} or more fast-gap actions. The colour is a hint; the numbers carry the meaning.
      </p>
    </>
  );
}
