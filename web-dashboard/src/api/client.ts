// Spec live-dashboard L3, L11, F2, F6, F7: every read goes to Analytics' own origin under /api/v1/analytics/ and nowhere else.
// A 401 gets one silent renew and one retry, then the sign-in page (F6). A failed fetch (Analytics down) is a transient error the
// queries retry with backoff, keeping their last data (F2); a 403 is "No access" (F7) and is not retried.
import type { z } from 'zod';

export const apiBase = '/api/v1/analytics/';

/** What the API client needs from the sign-in (implemented by ../auth/session.ts; faked in tests). */
export interface TokenSource {
  /** The current access token, or null before sign-in. */
  token(): string | null;
  /** One silent renew (the refresh token); false when it failed. Concurrent callers share one renew. */
  renew(): Promise<boolean>;
  /**
   * Leaves for Keycloak's sign-in page; false when it will not, because a sign-in just happened and Analytics still answers 401
   * (a realm, issuer or audience Analytics does not accept): redirecting again would loop through Keycloak forever.
   */
  signIn(): boolean;
}

export class ApiError extends Error {
  constructor(
    readonly status: number,
    message: string,
    readonly errorCode?: number,
    /** No answer, but Analytics answered right after: the browser (an ad or tracker blocker) stopped the request. */
    readonly blocked = false,
  ) {
    super(message);
    this.name = 'ApiError';
  }

  /** No answer (network) or a server-side failure: worth retrying, keep showing the last data. */
  get transient(): boolean {
    return this.status === 0 || this.status >= 500;
  }
}

export const isTransient = (error: unknown): boolean => error instanceof ApiError && error.transient;
export const isBlocked = (error: unknown): boolean => error instanceof ApiError && error.blocked;
export const isForbidden = (error: unknown): boolean => error instanceof ApiError && error.status === 403;

/** GET a path of the Analytics API and parse it. <paramref name="path"/> is relative to /api/v1/analytics/. */
export async function getJson<S extends z.ZodType>(
  path: string,
  schema: S,
  auth: TokenSource | null,
  signal?: AbortSignal,
): Promise<z.infer<S>> {
  const url = apiBase + path.replace(/^\/+/, '');
  if (!url.startsWith(apiBase) || url.includes('..')) {
    throw new ApiError(400, `not an analytics path: ${path}`);
  }

  let response = await send(url, auth?.token() ?? null, signal);
  if (response.status === 401 && auth) {
    const renewed = await auth.renew();
    if (renewed) {
      response = await send(url, auth.token(), signal);
    }

    if (response.status === 401) {
      if (auth.signIn()) {
        throw new ApiError(401, 'signed out');
      }
      throw new ApiError(401, 'Analytics does not accept this sign-in (401 right after signing in): check the realm it trusts');
    }
  }

  if (!response.ok) {
    let errorCode: number | undefined;
    let detail = response.statusText;
    try {
      const problem = (await response.json()) as { errorCode?: unknown; detail?: unknown; title?: unknown };
      errorCode = typeof problem.errorCode === 'number' ? problem.errorCode : undefined;
      detail = String(problem.detail ?? problem.title ?? detail);
    } catch {
      // not a problem answer
    }
    throw new ApiError(response.status, detail || `HTTP ${response.status}`, errorCode);
  }

  const body: unknown = await response.json();
  const parsed = schema.safeParse(body);
  if (!parsed.success) {
    // L15: a contract drift is loud, not a silently empty table.
    throw new ApiError(-1, `unexpected answer from ${url}: ${parsed.error.message}`);
  }

  return parsed.data;
}

async function send(url: string, token: string | null, signal?: AbortSignal): Promise<Response> {
  try {
    return await fetch(url, {
      headers: token ? { Accept: 'application/json', Authorization: `Bearer ${token}` } : { Accept: 'application/json' },
      credentials: 'omit',
      signal,
    });
  } catch (error) {
    if (signal?.aborted) {
      throw error;
    }
    const blocked = await blockedByBrowser(url, signal);
    throw new ApiError(0, blocked ? 'blocked by the browser (an ad or tracker blocker?)' : 'Analytics unreachable', undefined, blocked);
  }
}

/**
 * A request got no answer: was it the browser? Blockers' filter lists match URL paths on any site, and paths like
 * /analytics/events look like tracking (Ghostery blocked exactly that one). JavaScript sees a blocked request and a dead server
 * alike, so ask Analytics for its small anonymous settings right after: an answer means the server is up and the request was
 * stopped in the browser. Never for the settings path itself (it would ask itself).
 */
async function blockedByBrowser(url: string, signal?: AbortSignal): Promise<boolean> {
  const probe = apiBase + 'dashboard-config';
  if (url.startsWith(probe)) return false;
  try {
    const answer = await fetch(probe, { headers: { Accept: 'application/json' }, credentials: 'omit', cache: 'no-store', signal });
    return answer.ok;
  } catch {
    return false;
  }
}
