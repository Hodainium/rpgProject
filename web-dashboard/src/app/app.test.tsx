// Spec live-dashboard 6.4: the pages against MSW. MSW fails on any request no handler expects (setup.ts), so every test also
// proves the dashboard asks nothing outside /api/v1/analytics/.
import { focusManager } from '@tanstack/react-query';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { MemoryRouter } from 'react-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import config from '../api/goldens/dashboard-config.json';
import feed from '../api/goldens/feed.json';
import leaderboard from '../api/goldens/leaderboard.json';
import now from '../api/goldens/now.json';
import type { DashboardConfig } from '../api/schemas';
import { fakeSession, goldenConfig, renderApp } from '../test/fakes';
import { server } from '../test/server';
import { Boot } from './App';

const base = '/api/v1/analytics';
const iso = (ms: number) => new Date(ms).toISOString();

/** Every read the Live page makes, answered fresh; records each request's path and query. */
function liveHandlers(overrides: { now?: object; feed?: object } = {}) {
  const seen: string[] = [];
  const record = (request: Request) => {
    const url = new URL(request.url);
    seen.push(url.pathname.replace(base + '/', '') + url.search);
  };
  server.use(
    http.get(`${base}/now`, ({ request }) => {
      record(request);
      return HttpResponse.json(overrides.now ?? { ...now, asOf: iso(Date.now()), latestFactAt: iso(Date.now() - 2_000) });
    }),
    http.get(`${base}/feed`, ({ request }) => {
      record(request);
      return HttpResponse.json(overrides.feed ?? feed);
    }),
    http.get(`${base}/live`, ({ request }) => {
      record(request);
      return HttpResponse.json({ asOf: iso(Date.now() - 30_000), hours: [] });
    }),
  );
  return seen;
}

const reader = ['analytics-reader'];
const ops = ['ops-admin'];

describe('sign-in and roles', () => {
  it('reads dashboard-config before sign-in, then signs in with it', async () => {
    const order: string[] = [];
    server.use(http.get(`${base}/dashboard-config`, () => {
      order.push('config');
      return HttpResponse.json(config);
    }));
    liveHandlers();
    const start = vi.fn(async (c: DashboardConfig) => {
      order.push(`sign-in ${c.clientId}`);
      return fakeSession(reader);
    });
    render(<MemoryRouter><Boot startSession={start} /></MemoryRouter>);
    expect(await screen.findByRole('heading', { name: 'Right now' })).toBeInTheDocument();
    expect(order).toEqual(['config', 'sign-in rpg-dashboard']);
  });

  it('back from Keycloak, the router follows the page the sign-in started on (review fix)', async () => {
    server.use(
      http.get(`${base}/dashboard-config`, () => HttpResponse.json(config)),
      http.get(`${base}/:area`, () =>
        HttpResponse.json({ asOf: iso(Date.now()), verifiedOnly: true, from: '2026-11-14', to: '2026-12-13', rows: [] })),
    );
    const start = vi.fn(async () => {
      history.replaceState(null, '', '/players');   // what startSession does after the callback
      return fakeSession(reader);
    });
    render(<MemoryRouter initialEntries={['/callback?code=x&state=y']}><Boot startSession={start} /></MemoryRouter>);
    expect(await screen.findByRole('heading', { name: 'Players' })).toBeInTheDocument();
    // Moving between pages never boots again (review round 2): one dashboard-config read, one session.
    await userEvent.click(screen.getByRole('link', { name: 'Economy' }));
    expect(await screen.findByRole('heading', { name: 'Economy' })).toBeInTheDocument();
    expect(start).toHaveBeenCalledTimes(1);
    history.replaceState(null, '', '/');
  });

  it('shows an error page when dashboard-config cannot be read', async () => {
    server.use(http.get(`${base}/dashboard-config`, () => HttpResponse.error()));
    const start = vi.fn();
    render(<MemoryRouter><Boot startSession={start} /></MemoryRouter>);
    expect(await screen.findByRole('heading', { name: 'The dashboard cannot start' })).toBeInTheDocument();
    expect(start).not.toHaveBeenCalled();
  });

  it('NoAccess_page (F7): no role, one page, nothing polled', async () => {
    const seen = liveHandlers();
    const { session } = renderApp(['economy-admin']);
    expect(screen.getByRole('heading', { name: 'No access' })).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Sign in as someone else' }));
    expect(session.signOut).toHaveBeenCalled();
    await new Promise((r) => setTimeout(r, 50));
    expect(seen).toEqual([]);
  });

  it('the Flags page only with ops-admin', async () => {
    liveHandlers();
    renderApp(reader);
    expect(screen.queryByRole('link', { name: 'Flags' })).not.toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Leaderboards' })).toBeInTheDocument();
  });

  it('ops-admin alone may read, and sees the flags', async () => {
    liveHandlers();
    renderApp(ops);
    expect(screen.getByRole('link', { name: 'Flags' })).toBeInTheDocument();
  });
});

describe('Live page', () => {
  it('shows the four numbers with their windows and the feed', async () => {
    liveHandlers();
    renderApp(reader);
    const tiles = screen.getByRole('region', { name: 'Now' });
    await waitFor(() => expect(within(tiles).getByText('12')).toBeInTheDocument());
    expect(within(tiles).getByText('did something in the last 5 min')).toBeInTheDocument();
    expect(within(tiles).getByText('7')).toBeInTheDocument();
    expect(within(tiles).getByText('active in the last 15 min')).toBeInTheDocument();
    expect(within(tiles).getByText('31')).toBeInTheDocument();
    expect(within(tiles).getByText('in the last hour · 1 terminal')).toBeInTheDocument();
    expect(await screen.findAllByTestId('feed-row')).toHaveLength(6);
    expect(screen.getByText('Replay mismatch (2002) · not terminal')).toBeInTheDocument();
  });

  it('every player cell: the name or —, the tag, the full id and a copy button that copies it', async () => {
    liveHandlers();
    const writeText = vi.fn(async () => {});
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    renderApp(reader);
    const rows = await screen.findAllByTestId('feed-row');
    const named = rows[0]!;
    expect(within(named).getByText('vlad')).toBeInTheDocument();
    expect(within(named).getByText('019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01')).toBeInTheDocument();
    await waitFor(() => expect(within(named).getByTestId('player-tag')).toHaveTextContent('#86B49B'));
    const unnamed = rows.find((r) => within(r).queryByText('019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a09'))!;
    expect(within(unnamed).getByText('—')).toBeInTheDocument();
    await userEvent.click(within(named).getByRole('button', { name: /^Copy account id/ }));
    expect(writeText).toHaveBeenCalledWith('019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01');
  });

  it('the Grafana link comes from dashboard-config and is hidden without one', async () => {
    liveHandlers();
    const { unmount } = renderApp(reader);
    expect(screen.getByRole('link', { name: /Open Grafana/ })).toHaveAttribute('href', config.grafanaUrl);
    unmount();
    renderApp(reader, '/', { config: { ...config, grafanaUrl: null } });
    expect(screen.queryByRole('link', { name: /Open Grafana/ })).not.toBeInTheDocument();
  });

  it('Stale_facts_badge (F1): no new fact for 2 minutes', async () => {
    const latest = Date.now() - 3 * 60_000;
    liveHandlers({ now: { ...now, asOf: iso(Date.now()), latestFactAt: iso(latest) } });
    renderApp(reader);
    expect(await screen.findByText(/^No new data since/)).toBeInTheDocument();
  });

  it('no badge while facts are fresh', async () => {
    liveHandlers();
    renderApp(reader);
    await screen.findByText(/newest data/);
    expect(screen.queryByText(/^No new data since/)).not.toBeInTheDocument();
  });

  it('Stale_asOf_badge (F9): views older than 5 minutes', async () => {
    liveHandlers();
    server.use(http.get(`${base}/live`, () => HttpResponse.json({ asOf: iso(Date.now() - 6 * 60_000), hours: [] })));
    renderApp(reader);
    expect(await screen.findByText(/^data as of/)).toBeInTheDocument();
  });

  it('Feed_merge_dedups_and_orders (F8): a repeated poll adds no row; a newer copy replaces its row', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    let poll = 0;
    liveHandlers();
    server.use(http.get(`${base}/feed`, () => {
      poll += 1;
      const items = poll === 1 ? feed.items : feed.items.map((i) => (i.kind === 'RunEnded' ? { ...i, status: 'Rejected' } : i));
      return HttpResponse.json({ ...feed, items });
    }));
    renderApp(reader);
    expect(await screen.findAllByTestId('feed-row')).toHaveLength(6);
    expect(screen.getByText('Won · floor 9')).toBeInTheDocument();
    await act(() => vi.advanceTimersByTimeAsync(5_000));
    await waitFor(() => expect(screen.getByText('Rejected · floor 9')).toBeInTheDocument());
    expect(screen.getAllByTestId('feed-row')).toHaveLength(6);
  });

  it('Banner_on_network_error (F2): keeps the last data and says Analytics is unreachable', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    liveHandlers();
    renderApp(reader);
    const tiles = screen.getByRole('region', { name: 'Now' });
    await waitFor(() => expect(within(tiles).getByText('12')).toBeInTheDocument());
    server.use(
      http.get(`${base}/now`, () => HttpResponse.error()),
      http.get(`${base}/feed`, () => HttpResponse.error()),
      http.get(`${base}/dashboard-config`, () => HttpResponse.error()),   // down: the check fails too
    );
    await act(() => vi.advanceTimersByTimeAsync(5_000));
    expect(await screen.findByText(/^Analytics unreachable, retrying\. Showing the last data, as of/)).toBeInTheDocument();
    expect(within(tiles).getByText('12')).toBeInTheDocument();
    expect(screen.getAllByTestId('feed-row')).toHaveLength(6);
  });

  it('a request the browser blocks, while Analytics answers, names the blocker instead', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    liveHandlers();
    server.use(
      http.get(`${base}/feed`, () => HttpResponse.error()),
      http.get(`${base}/dashboard-config`, () => HttpResponse.json(goldenConfig)),
    );
    renderApp(reader);
    expect(await screen.findByText(/^Your browser blocked a request to Analytics, probably an ad or tracker blocker/)).toBeInTheDocument();
    expect(screen.queryByText(/^Analytics unreachable/)).not.toBeInTheDocument();
  });
});

describe('polling (L11)', () => {
  beforeEach(() => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
  });
  afterEach(() => {
    focusManager.setFocused(undefined);
    Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true });
  });

  const count = (seen: string[], prefix: string) => seen.filter((s) => s.startsWith(prefix)).length;

  it('now and feed every 5 s, the chart every 60 s', async () => {
    const seen = liveHandlers();
    renderApp(reader);
    await waitFor(() => expect(count(seen, 'now')).toBe(1));
    await act(() => vi.advanceTimersByTimeAsync(5_000));
    await waitFor(() => expect(count(seen, 'now')).toBe(2));
    expect(count(seen, 'feed')).toBe(2);
    expect(count(seen, 'live')).toBe(1);
    await act(() => vi.advanceTimersByTimeAsync(55_000));
    await waitFor(() => expect(count(seen, 'live')).toBe(2));
    expect(count(seen, 'now')).toBeGreaterThanOrEqual(12);
    expect(seen).toContain('feed?limit=50');
    expect(seen).toContain('live?hours=24');
  });

  it('no request while the tab is hidden', async () => {
    const seen = liveHandlers();
    renderApp(reader);
    await waitFor(() => expect(count(seen, 'now')).toBe(1));
    Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
    act(() => document.dispatchEvent(new Event('visibilitychange')));
    const before = seen.length;
    await act(() => vi.advanceTimersByTimeAsync(65_000));
    expect(seen.length).toBe(before);
  });

  it('backs off after errors, doubling', async () => {
    let calls = 0;
    liveHandlers();
    server.use(
      http.get(`${base}/now`, () => {
        calls += 1;
        return HttpResponse.error();
      }),
      http.get(`${base}/dashboard-config`, () => HttpResponse.error()),
    );
    renderApp(reader);
    await waitFor(() => expect(calls).toBe(1));
    await act(() => vi.advanceTimersByTimeAsync(900));
    expect(calls).toBe(1);   // the first retry waits 1 s
    await act(() => vi.advanceTimersByTimeAsync(200));
    expect(calls).toBe(2);
    await act(() => vi.advanceTimersByTimeAsync(1_700));
    expect(calls).toBe(2);   // the next waits 2 s
    await act(() => vi.advanceTimersByTimeAsync(400));
    expect(calls).toBe(3);
    await act(() => vi.advanceTimersByTimeAsync(3_700));
    expect(calls).toBe(3);   // then 4 s
    await act(() => vi.advanceTimersByTimeAsync(400));
    expect(calls).toBe(4);
  });
});

describe('Players and Economy', () => {
  function areaHandler() {
    const seen: URL[] = [];
    server.use(http.get(`${base}/:area`, ({ request }) => {
      const url = new URL(request.url);
      seen.push(url);
      return HttpResponse.json({ asOf: iso(Date.now() - 20_000), verifiedOnly: true, from: '2026-11-14', to: '2026-12-13', rows: [] });
    }));
    return seen;
  }

  it('switching tab, window and the verified switch refetches with the right query', async () => {
    const seen = areaHandler();
    renderApp(reader, '/players');
    await waitFor(() => expect(seen).toHaveLength(1));
    const first = seen[0]!;
    expect(first.pathname).toBe(`${base}/characters`);
    expect(first.searchParams.get('verified')).toBe('true');
    expect(first.searchParams.get('limit')).toBe('100');
    const from = Date.parse(first.searchParams.get('from')!);
    const to = Date.parse(first.searchParams.get('to')!);
    expect((to - from) / 86_400_000).toBe(29);

    await userEvent.click(screen.getByRole('tab', { name: 'Moves' }));
    await waitFor(() => expect(seen.at(-1)!.pathname).toBe(`${base}/moves`));

    await userEvent.click(screen.getByRole('button', { name: '7 days' }));
    await waitFor(() => {
      const last = seen.at(-1)!;
      expect((Date.parse(last.searchParams.get('to')!) - Date.parse(last.searchParams.get('from')!)) / 86_400_000).toBe(6);
    });

    await userEvent.click(screen.getByRole('checkbox', { name: 'Verified runs only' }));
    await waitFor(() => expect(seen.at(-1)!.searchParams.get('verified')).toBe('false'));
    expect(seen.at(-1)!.pathname).toBe(`${base}/moves`);
  });

  it('Economy: its seven tabs and no verified switch', async () => {
    const seen = areaHandler();
    renderApp(reader, '/economy');
    await waitFor(() => expect(seen).toHaveLength(1));
    expect(seen[0]!.pathname).toBe(`${base}/packs`);
    expect(seen[0]!.searchParams.has('verified')).toBe(false);
    expect(screen.queryByRole('checkbox', { name: 'Verified runs only' })).not.toBeInTheDocument();
    expect(screen.getAllByRole('tab').map((t) => t.textContent)).toEqual(
      ['Packs', 'Pulls', 'Cards', 'Currency', 'Balances', 'Gifts', 'Challenges']);
  });
});

describe('Leaderboards and Flags', () => {
  it('a board shows the name, tag and id of each player', async () => {
    server.use(
      http.get(`${base}/leaderboards/:board`, () => HttpResponse.json(leaderboard)),
      http.get(`${base}/characters`, () => HttpResponse.json({ asOf: iso(Date.now()), verifiedOnly: false, from: '2025-12-13', to: '2026-12-13',
        rows: [{ characterId: 'warrior', runs: 3, wins: 1, endedRuns: 2, floorsReachedSum: 4 }] })),
    );
    renderApp(reader, '/leaderboards');
    expect(await screen.findByText('vlad')).toBeInTheDocument();
    expect(screen.getByText('019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a09')).toBeInTheDocument();
    expect(await screen.findByRole('option', { name: 'warrior' })).toBeInTheDocument();
  });

  it('the flags highlight a value at its threshold and not just below', async () => {
    server.use(http.get(`${base}/flags`, () => HttpResponse.json({
      asOf: iso(Date.now()), verifiedOnly: false, from: '2026-12-06', to: '2026-12-13',
      rows: [
        { playerId: '00000000-0000-4000-8000-000000000001', runs: 10, abandoned: 5, rollbacks: 2, fastGapActions: 50, displayName: 'at' },
        { playerId: '00000000-0000-4000-8000-000000000002', runs: 10, abandoned: 4, rollbacks: 1, fastGapActions: 49, displayName: null },
      ],
    })));
    renderApp(ops, '/flags');
    const at = (await screen.findByText('at')).closest('tr')!;
    const below = screen.getByText('00000000-0000-4000-8000-000000000002').closest('tr')!;
    const flagged = (row: HTMLElement) => Array.from(row.querySelectorAll('td[data-flagged]')).map((c) => c.getAttribute('data-flagged'));
    expect(flagged(at)).toEqual(['true', 'true', 'true']);
    expect(flagged(below)).toEqual(['false', 'false', 'false']);
  });
});
