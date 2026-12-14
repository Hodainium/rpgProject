// F2: Analytics unreachable (an open page keeps its last data). F9: views older than 5 minutes. Both are hints next to the data.
import type { UseQueryResult } from '@tanstack/react-query';
import { isBlocked, isTransient } from '../api/client';
import { clockMinutes, neverMs } from '../lib/format';

export const staleAsOfMs = 5 * 60_000;

/**
 * Shown while any of the queries is failing because no answer came; names the age of what is shown. When Analytics itself
 * answers (see ../api/client.ts, blockedByBrowser), the browser stopped the request, and the banner says that instead.
 */
export function UnreachableBanner({ queries, asOf }: { queries: UseQueryResult<unknown>[]; asOf?: string | null }) {
  const errors = queries.filter((q) => q.failureCount > 0).map((q) => q.failureReason ?? q.error).filter(isTransient);
  if (errors.length === 0) return null;
  const last = asOf ? ` Showing the last data, as of ${clockMinutes(asOf)}.` : '';
  return (
    <div role="status" className="banner warn">
      {errors.some(isBlocked)
        ? `Your browser blocked a request to Analytics, probably an ad or tracker blocker (such as Ghostery or uBlock Origin): allow this site in it. Retrying.${last}`
        : `Analytics unreachable, retrying.${last}`}
    </div>
  );
}

/** "as of hh:mm" with a yellow badge when the views are older than 5 minutes (or were never refreshed). */
export function AsOf({ asOf, now, every }: { asOf: string | undefined; now: number; every: string }) {
  if (!asOf) return <span className="muted">loading…</span>;
  const at = Date.parse(asOf);
  if (at <= neverMs) {
    return <span className="badge warn" role="status">no data yet: the views were never refreshed</span>;
  }
  const stale = now - at > staleAsOfMs;
  return (
    <span className="muted">
      {stale ? (
        <span className="badge warn" role="status">data as of {clockMinutes(asOf)}</span>
      ) : (
        <>as of {clockMinutes(asOf)}</>
      )}{' '}
      · {every}
    </span>
  );
}

/** A failed read that retrying will not fix (a 4xx or an answer that does not parse). */
export function QueryError({ query }: { query: UseQueryResult<unknown> }) {
  if (!query.error || isTransient(query.error)) return null;
  return <div role="alert" className="banner error">Could not read this: {query.error.message}</div>;
}
