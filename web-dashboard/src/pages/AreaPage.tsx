// Spec live-dashboard L12: Players (the seven run areas, a window and the verified switch) and Economy (the seven economy areas, no
// verified switch: AE5). Changing a tab, the window or the switch fetches at once; then every 60 s.
import { useState } from 'react';
import type { z } from 'zod';
import { areaPageSchemas, type Area, type AreaRow } from '../api/schemas';
import { slowPollMs, useAnalytics } from '../app/queries';
import { DataTable, type Column } from '../components/DataTable';
import { AsOf, QueryError, UnreachableBanner } from '../components/Status';
import { Tabs } from '../components/Tabs';
import { useNow } from '../components/useNow';
import { windowDays } from '../lib/format';
import { areaCaptions, areaColumns, areaNames } from './areas';

export const windows = [7, 30, 90] as const;
export const areaRowLimit = 100;

export function AreaPage<A extends Area>({ title, subtitle, areas, verifiedSwitch }: {
  title: string;
  subtitle: string;
  areas: readonly A[];
  verifiedSwitch: boolean;
}) {
  const now = useNow();
  const [area, setArea] = useState<A>(areas[0]!);
  const [days, setDays] = useState<(typeof windows)[number]>(30);
  const [verified, setVerified] = useState(true);
  const { from, to } = windowDays(days, Math.floor(now / 86_400_000) * 86_400_000);
  const query = new URLSearchParams({ from, to, limit: String(areaRowLimit) });
  if (verifiedSwitch) query.set('verified', String(verified));
  const path = `${area}?${query.toString()}`;
  // The schema of this area's page (indexing by a generic key loses the row type, so it is named here).
  const schema = areaPageSchemas[area] as unknown as z.ZodType<{ asOf: string; rows: AreaRow<A>[] }>;
  const result = useAnalytics(['area', path], path, schema, slowPollMs);
  const rows = result.data?.rows ?? [];
  const columns = areaColumns[area] as unknown as Column<AreaRow<A>>[];

  return (
    <>
      <div className="title-row">
        <h1>{title}</h1>
        <span className="muted">{subtitle}</span>
        <span className="spacer" />
        <div role="group" aria-label="Window" className="segmented">
          {windows.map((w) => (
            <button key={w} type="button" aria-pressed={w === days} className="segment" onClick={() => setDays(w)}>{w} days</button>
          ))}
        </div>
        {verifiedSwitch && (
          <label className="check">
            <input type="checkbox" checked={verified} onChange={(e) => setVerified(e.target.checked)} />
            Verified runs only
          </label>
        )}
      </div>
      <Tabs label="Areas" tabs={areas} value={area} onChange={setArea} names={areaNames} />
      <UnreachableBanner queries={[result]} asOf={result.data?.asOf} />
      <section className="panel">
        <div className="panel-title">
          <h2>{areaNames[area]}</h2>
          <span className="muted">
            {areaCaptions[area]} · {from} to {to} UTC{verifiedSwitch ? (verified ? ' · verified runs only' : ' · all runs') : ''}
          </span>
          <span className="spacer" />
          <AsOf asOf={result.data?.asOf} now={now} every="refreshes every 60 s" />
        </div>
        <QueryError query={result} />
        {result.data ? (
          <DataTable columns={columns} rows={rows} rowKey={(_, i) => `${area}-${i}`} />
        ) : (
          !result.error && <p className="muted">Loading…</p>
        )}
      </section>
    </>
  );
}
