// Spec live-dashboard L7-L9, F1, F2: the live numbers and the feed every 5 s, the 24-hour chart every 60 s.
import { useEffect, useState, type ReactNode } from 'react';
import { Bar, BarChart, ResponsiveContainer, Tooltip, XAxis } from 'recharts';
import { feedSchema, liveSchema, nowSchema, type FeedItem, type Live } from '../api/schemas';
import { fastPollMs, slowPollMs, useAnalytics } from '../app/queries';
import { PlayerCell } from '../components/PlayerCell';
import { AsOf, QueryError, UnreachableBanner } from '../components/Status';
import { useNow } from '../components/useNow';
import { mergeFeed } from '../lib/feedMerge';
import { ageSeconds, clock, clockMinutes, n } from '../lib/format';

/** F1: no new fact for this long means the pipeline in front of Analytics stopped. */
export const staleFactsMs = 2 * 60_000;
export const feedLimit = 50;

export function LivePage() {
  const now = useNow();
  const nowQuery = useAnalytics(['now'], 'now', nowSchema, fastPollMs);
  const feedQuery = useAnalytics(['feed'], `feed?limit=${feedLimit}`, feedSchema, fastPollMs);
  const liveQuery = useAnalytics(['live', 24], 'live?hours=24', liveSchema, slowPollMs);
  const [feed, setFeed] = useState<FeedItem[]>([]);

  useEffect(() => {
    if (feedQuery.data) setFeed((current) => mergeFeed(current, feedQuery.data.items));
  }, [feedQuery.data]);

  const data = nowQuery.data;
  const latest = data?.latestFactAt ?? null;
  const factsStale = latest !== null && now - Date.parse(latest) > staleFactsMs;

  return (
    <>
      <div className="title-row">
        <h1>Right now</h1>
        <span className="muted">
          as received from the game, not yet verified
          {latest ? ` · newest data ${clock(latest)} (${ageSeconds(latest, now)} s ago)` : data ? ' · no data yet' : ''} · every 5 s
        </span>
      </div>
      <UnreachableBanner queries={[nowQuery, feedQuery, liveQuery]} asOf={data?.asOf} />
      {factsStale && latest && (
        <div role="status" className="banner muted-banner">
          No new data since {clockMinutes(latest)}. Counts fall as the windows pass; open Grafana for the cause.
        </div>
      )}
      <QueryError query={nowQuery} />

      <section aria-label="Now" className="tiles">
        <Tile label="Active players" value={data?.activePlayers} sub="did something in the last 5 min" />
        <Tile label="Runs in progress" value={data?.runsInProgress} sub="active in the last 15 min" />
        <Tile label="Battles" value={data?.battlesLast5Min} sub="uploaded in the last 5 min" />
        <Tile label="Rollbacks" value={data?.rollbacksLastHour}
          sub={`in the last hour${data ? ` · ${n(data.terminalRollbacksLastHour)} terminal` : ''}`} />
      </section>

      <div className="split">
        <section aria-label="Last 24 hours" className="panel chart-panel">
          <div className="panel-title">
            <h2>Last 24 hours</h2>
            <span className="muted">verified only · per hour, UTC ·{' '}</span>
            <AsOf asOf={liveQuery.data?.asOf} now={now} every="every 60 s" />
          </div>
          <QueryError query={liveQuery} />
          {liveQuery.data && <DayChart live={liveQuery.data} now={now} />}
        </section>

        <section aria-label="Live feed" className="panel feed-panel">
          <div className="panel-title">
            <h2>Live feed</h2>
            <span className="muted">newest first · every 5 s · paused while the tab is hidden</span>
          </div>
          <QueryError query={feedQuery} />
          <FeedTable items={feed} />
        </section>
      </div>
    </>
  );
}

function Tile({ label, value, sub }: { label: string; value: number | undefined; sub: string }) {
  return (
    <div className="tile">
      <span className="tile-label">{label}</span>
      <span className="tile-value">{value === undefined ? '–' : n(value)}</span>
      <span className="tile-sub">{sub}</span>
    </div>
  );
}

const series = [
  ['runsStarted', 'Runs started'],
  ['runsWon', 'Runs won'],
  ['battles', 'Battles'],
  ['itemsTaken', 'Items taken'],
] as const;

/** The last 24 UTC hours, oldest first, with the hours the API left out (nothing happened) as zeros. */
export function hourBuckets(live: Live, now: number) {
  const hourMs = 3_600_000;
  const current = Math.floor(now / hourMs) * hourMs;
  const byHour = new Map(live.hours.map((h) => [Date.parse(h.hour), h]));
  return Array.from({ length: 24 }, (_, i) => {
    const start = current - (23 - i) * hourMs;
    const bucket = byHour.get(start);
    return {
      hour: new Date(start).toISOString().slice(11, 16),
      runsStarted: bucket?.runsStarted ?? 0,
      runsWon: bucket?.runsWon ?? 0,
      battles: bucket?.battles ?? 0,
      itemsTaken: bucket?.itemsTaken ?? 0,
    };
  });
}

function DayChart({ live, now }: { live: Live; now: number }) {
  const hours = hourBuckets(live, Math.floor(now / 60_000) * 60_000);
  return (
    <div className="series-list">
      {series.map(([key, name]) => {
        const total = hours.reduce((sum, h) => sum + h[key], 0);
        const peak = Math.max(0, ...hours.map((h) => h[key]));
        return (
          <div key={key} className="series">
            <div className="series-head"><span>{name}</span><span className="series-total">{n(total)} in 24 h</span></div>
            <div role="img" aria-label={`${name} per hour over the last 24 hours, ${total} in all, peak ${peak}`} className="series-chart">
              <ResponsiveContainer width="100%" height={56}>
                <BarChart data={hours} margin={{ top: 2, right: 0, bottom: 0, left: 0 }} barCategoryGap={1}>
                  <XAxis dataKey="hour" hide />
                  <Tooltip cursor={{ fill: 'rgba(255,255,255,0.08)' }} contentStyle={{ background: '#121a5a', border: '1px solid #9aa2d4' }}
                    labelFormatter={(label) => `${String(label)} UTC`} formatter={(value) => [String(value), name]} />
                  <Bar dataKey={key} fill="#ffe28a" radius={[3, 3, 0, 0]} minPointSize={2} isAnimationActive={false} />
                </BarChart>
              </ResponsiveContainer>
            </div>
          </div>
        );
      })}
      <div className="series-axis"><span>{hours[0]?.hour} UTC</span><span>now</span></div>
    </div>
  );
}

const kindNames: Record<FeedItem['kind'], string> = {
  RunStarted: 'Run started',
  RunEnded: 'Run ended',
  Battle: 'Battle',
  Rollback: 'Rollback',
  PackOpened: 'Pack opened',
  ChallengeTier: 'Challenge',
};

/** The detail column by kind (spec 3.1). Ids are shown as stored; floors as stored (0-based, as the facts carry them). */
export function detail(item: FeedItem): ReactNode {
  const parts = (...values: (string | null | undefined | false)[]) => values.filter(Boolean).join(' · ');
  switch (item.kind) {
    case 'RunStarted':
      return parts(item.runStructureId, item.characterIds?.join(', '));
    case 'RunEnded':
      return parts(item.runStructureId, item.status, item.floor !== null && `floor ${item.floor}`);
    case 'Battle':
      return (
        <>
          {parts(item.encounterId, item.outcome, item.floor !== null && `floor ${item.floor}`)}
          {item.verified !== null && <> · <span className={item.verified ? 'ok' : 'muted'}>{item.verified ? 'verified' : 'verifying'}</span></>}
        </>
      );
    case 'Rollback':
      return parts(item.reason === 'ReplayMismatch' ? 'Replay mismatch (2002)' : item.reason, item.terminal ? 'terminal' : 'not terminal');
    case 'PackOpened':
      return parts(item.packId, item.rarity && `best: ${item.rarity}`);
    case 'ChallengeTier':
      return parts(item.challengeId, item.tier !== null && `tier ${item.tier}`, item.daily && 'daily');
  }
}

export function FeedTable({ items }: { items: readonly FeedItem[] }) {
  return (
    <div className="table-scroll">
      <table className="t feed">
        <thead>
          <tr>
            <th scope="col" className="w-time">Time</th>
            <th scope="col" className="w-kind">What</th>
            <th scope="col" className="w-player">Player (name, tag, account id)</th>
            <th scope="col">Detail</th>
          </tr>
        </thead>
        <tbody>
          {items.length === 0 ? (
            <tr><td colSpan={4} className="muted">Nothing received yet.</td></tr>
          ) : (
            items.map((item) => (
              <tr key={item.id} data-testid="feed-row">
                <td className="num-plain">{clock(item.at)}</td>
                <td className={item.kind === 'Rollback' ? 'kind attention' : 'kind'}>{kindNames[item.kind]}</td>
                <td><PlayerCell playerId={item.playerId} displayName={item.displayName} /></td>
                <td>{detail(item)}</td>
              </tr>
            ))
          )}
        </tbody>
      </table>
    </div>
  );
}
