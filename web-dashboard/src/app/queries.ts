// Spec live-dashboard L11: TanStack Query is the poll loop. Live numbers and the feed every 5 s; the chart, the areas, the boards
// and the flags every 60 s (the views refresh every 60 s). Nothing is fetched while the tab is hidden (refetchIntervalInBackground
// off; retries pause too). Errors from an unreachable Analytics are retried with a doubling delay capped at 60 s, keeping the last
// data (F2); a 4xx is not retried.
import { QueryClient, useQuery, type UseQueryResult } from '@tanstack/react-query';
import type { z } from 'zod';
import { getJson, isTransient } from '../api/client';
import { useApp } from './context';

export const fastPollMs = 5_000;
export const slowPollMs = 60_000;
export const maxBackoffMs = 60_000;

/** The wait before retry n (0-based): 1 s, 2 s, 4 s, ... at most 60 s. */
export const backoff = (attempt: number): number => Math.min(1_000 * 2 ** attempt, maxBackoffMs);

export function createQueryClient(): QueryClient {
  return new QueryClient({
    defaultOptions: {
      queries: {
        retry: (_count, error) => isTransient(error),
        retryDelay: backoff,
        refetchIntervalInBackground: false,
        refetchOnWindowFocus: true,
        staleTime: 0,
      },
    },
  });
}

/** One read of the Analytics API, polled every <paramref name="intervalMs"/> while the tab is visible. */
export function useAnalytics<S extends z.ZodType>(
  key: readonly unknown[],
  path: string,
  schema: S,
  intervalMs: number,
  enabled = true,
): UseQueryResult<z.infer<S>> {
  const { session } = useApp();
  return useQuery({
    queryKey: key,
    queryFn: ({ signal }) => getJson(path, schema, session, signal),
    refetchInterval: intervalMs,
    enabled,
  });
}
