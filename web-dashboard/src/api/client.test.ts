// F6, F7, F2, L3: the API client's rules.
import { http, HttpResponse } from 'msw';
import { describe, expect, it, vi } from 'vitest';
import now from './goldens/now.json';
import { server } from '../test/server';
import { fakeSession, goldenConfig } from '../test/fakes';
import { ApiError, getJson } from './client';
import { nowSchema } from './schemas';

describe('getJson', () => {
  it('sends the bearer token to the Analytics path', async () => {
    let auth: string | null = null;
    server.use(http.get('/api/v1/analytics/now', ({ request }) => {
      auth = request.headers.get('Authorization');
      return HttpResponse.json(now);
    }));
    const result = await getJson('now', nowSchema, fakeSession(['analytics-reader']));
    expect(result.runsInProgress).toBe(7);
    expect(auth).toBe('Bearer access-token');
  });

  it('Expired_token_renews_once_then_signs_in (F6): a 401 renews silently and retries once', async () => {
    let calls = 0;
    server.use(http.get('/api/v1/analytics/now', ({ request }) => {
      calls += 1;
      return request.headers.get('Authorization') === 'Bearer renewed' ? HttpResponse.json(now) : new HttpResponse(null, { status: 401 });
    }));
    let token = 'expired';
    const session = { ...fakeSession(['analytics-reader']), token: () => token };
    session.renew.mockImplementation(async () => { token = 'renewed'; return true; });
    await expect(getJson('now', nowSchema, session)).resolves.toMatchObject({ activePlayers: 12 });
    expect(session.renew).toHaveBeenCalledTimes(1);
    expect(session.signIn).not.toHaveBeenCalled();
    expect(calls).toBe(2);
  });

  it('F6: renew failed, or still 401 after it, then the sign-in page', async () => {
    server.use(http.get('/api/v1/analytics/now', () => new HttpResponse(null, { status: 401 })));
    const failed = fakeSession(['analytics-reader']);
    await expect(getJson('now', nowSchema, failed)).rejects.toMatchObject({ status: 401 });
    expect(failed.renew).toHaveBeenCalledTimes(1);
    expect(failed.signIn).toHaveBeenCalledTimes(1);

    const renewed = fakeSession(['analytics-reader']);
    renewed.renew.mockResolvedValue(true);
    await expect(getJson('now', nowSchema, renewed)).rejects.toMatchObject({ status: 401 });
    expect(renewed.renew).toHaveBeenCalledTimes(1);
    expect(renewed.signIn).toHaveBeenCalledTimes(1);
  });

  it('F7: a 403 carries its code and is not transient', async () => {
    server.use(http.get('/api/v1/analytics/now', () =>
      HttpResponse.json({ title: 'Role required', status: 403, errorCode: 1302 }, { status: 403 })));
    const error = await getJson('now', nowSchema, fakeSession([])).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({ status: 403, errorCode: 1302, transient: false });
  });

  it('F2: no answer is a transient error', async () => {
    server.use(
      http.get('/api/v1/analytics/now', () => HttpResponse.error()),
      http.get('/api/v1/analytics/dashboard-config', () => HttpResponse.error()),   // Analytics down: the check fails too
    );
    await expect(getJson('now', nowSchema, fakeSession(['analytics-reader']))).rejects.toMatchObject({
      status: 0, transient: true, blocked: false,
    });
  });

  it('no answer while Analytics answers its settings: blocked by the browser, still retried', async () => {
    server.use(
      http.get('/api/v1/analytics/events', () => HttpResponse.error()),
      http.get('/api/v1/analytics/dashboard-config', () => HttpResponse.json(goldenConfig)),
    );
    await expect(getJson('events', nowSchema, fakeSession(['analytics-reader']))).rejects.toMatchObject({
      status: 0, transient: true, blocked: true,
    });
  });

  it('a failed settings read never checks itself', async () => {
    let calls = 0;
    server.use(http.get('/api/v1/analytics/dashboard-config', () => {
      calls += 1;
      return HttpResponse.error();
    }));
    await expect(getJson('dashboard-config', nowSchema, null)).rejects.toMatchObject({ status: 0, blocked: false });
    expect(calls).toBe(1);
  });

  it('L15: an answer that does not parse is an error, not empty data', async () => {
    server.use(http.get('/api/v1/analytics/now', () => HttpResponse.json({ ...now, activePlayers: 'many' })));
    await expect(getJson('now', nowSchema, fakeSession(['analytics-reader']))).rejects.toMatchObject({ status: -1 });
  });

  it('L3: never leaves /api/v1/analytics/', async () => {
    const fetch = vi.spyOn(globalThis, 'fetch');
    await expect(getJson('../../runs/current', nowSchema, null)).rejects.toMatchObject({ status: 400 });
    expect(fetch).not.toHaveBeenCalled();
  });
});

describe('the sign-in loop guard (review fix)', () => {
  it('a 401 right after a sign-in is an error on the page, not another redirect', async () => {
    server.use(http.get('/api/v1/analytics/now', () => new HttpResponse(null, { status: 401 })));
    const session = fakeSession(['analytics-reader']);
    session.signIn.mockReturnValue(false);
    await expect(getJson('now', nowSchema, session)).rejects.toMatchObject({
      status: 401, message: expect.stringContaining('does not accept this sign-in'),
    });
    expect(session.signIn).toHaveBeenCalledTimes(1);
  });

  it('mayRedirectToSignIn: once a minute per tab', async () => {
    const { mayRedirectToSignIn, signInLoopWindowMs } = await import('../auth/session');
    sessionStorage.clear();
    expect(mayRedirectToSignIn(1_000_000)).toBe(true);
    expect(mayRedirectToSignIn(1_000_000 + signInLoopWindowMs - 1)).toBe(false);
    expect(mayRedirectToSignIn(1_000_000 + signInLoopWindowMs)).toBe(true);
    sessionStorage.clear();
  });
});
