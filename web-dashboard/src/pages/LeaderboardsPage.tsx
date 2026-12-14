// Spec live-dashboard L12, game-analytics G17: the four verified boards, for every player's runs or one character's.
import { useState } from 'react';
import { areaPageSchemas, leaderboardBoards, leaderboardSchema, type LeaderboardBoard } from '../api/schemas';
import { slowPollMs, useAnalytics } from '../app/queries';
import { PlayerCell } from '../components/PlayerCell';
import { QueryError, UnreachableBanner } from '../components/Status';
import { Tabs } from '../components/Tabs';
import { useNow } from '../components/useNow';
import { clockMinutes, n, when, windowDays } from '../lib/format';

const boardNames: Record<LeaderboardBoard, string> = {
  'fewest-moves': 'Fewest moves', 'deepest-floor': 'Deepest floor', clears: 'Clears', streak: 'Best win streak',
};
const valueNames: Record<LeaderboardBoard, string> = {
  'fewest-moves': 'Party moves', 'deepest-floor': 'Floor reached', clears: 'Verified wins', streak: 'Best streak',
};

export function LeaderboardsPage() {
  const now = useNow();
  const [board, setBoard] = useState<LeaderboardBoard>('fewest-moves');
  const [scope, setScope] = useState('all');
  const path = `leaderboards/${board}?scope=${encodeURIComponent(scope)}`;
  const result = useAnalytics(['board', board, scope], path, leaderboardSchema, slowPollMs);
  // The scopes: every character that was in a party in the last year (the board's scope is any such character).
  const year = windowDays(366, Math.floor(now / 86_400_000) * 86_400_000);
  const characters = useAnalytics(['scopes', year.to], `characters?verified=false&from=${year.from}&to=${year.to}&limit=500`,
    areaPageSchemas.characters, slowPollMs);
  const scopes = [...new Set((characters.data?.rows ?? []).map((r) => r.characterId))].sort();

  return (
    <>
      <div className="title-row">
        <h1>Leaderboards</h1>
        <span className="muted">verified runs only</span>
        <span className="spacer" />
        <label className="check">
          Scope
          <select value={scope} onChange={(e) => setScope(e.target.value)} className="select">
            <option value="all">All characters</option>
            {scopes.map((s) => <option key={s} value={s}>{s}</option>)}
          </select>
        </label>
      </div>
      <Tabs label="Boards" tabs={leaderboardBoards} value={board} onChange={setBoard} names={boardNames} />
      <UnreachableBanner queries={[result]} />
      <section className="panel">
        <div className="panel-title">
          <h2>{boardNames[board]}</h2>
          <span className="spacer" />
          <span className="muted">
            {result.dataUpdatedAt ? `read ${clockMinutes(new Date(result.dataUpdatedAt).toISOString())}` : 'loading…'} · every 60 s
          </span>
        </div>
        <QueryError query={result} />
        <div className="table-box">
          <table className="t">
            <thead>
              <tr>
                <th scope="col" className="w-rank">Rank</th>
                <th scope="col">Player (name, tag, account id)</th>
                <th scope="col" className="num">{valueNames[board]}</th>
                <th scope="col">Achieved</th>
              </tr>
            </thead>
            <tbody>
              {(result.data?.entries ?? []).length === 0 ? (
                <tr><td colSpan={4} className="muted">{result.data ? 'No verified entry yet.' : 'Loading…'}</td></tr>
              ) : (
                result.data!.entries.map((e) => (
                  <tr key={`${e.rank}-${e.playerId}-${e.runId}`}>
                    <td className={e.rank === 1 ? 'rank first' : 'rank'}>{e.rank}</td>
                    <td><PlayerCell playerId={e.playerId} displayName={e.displayName} /></td>
                    <td className="num">{n(e.value)}</td>
                    <td>{when(e.achievedAt)}</td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>
      </section>
    </>
  );
}
