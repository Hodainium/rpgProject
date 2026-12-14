// The callback a tab did not start (the verification link of a new account opens in a new tab; a reload of /callback): the
// dashboard starts one fresh sign-in instead of failing with "No matching state found in storage".
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const manager = vi.hoisted(() => ({
  signinRedirectCallback: vi.fn(),
  signinRedirect: vi.fn(async () => undefined),
  getUser: vi.fn(async () => null),
  events: { addUserLoaded: vi.fn() },
}));

vi.mock('oidc-client-ts', () => ({
  UserManager: vi.fn(function () { return manager; }),
  WebStorageStateStore: vi.fn(),
  InMemoryWebStorage: vi.fn(),
}));

const { startSession, callbackRetryMarker } = await import('./session');
const config = { authority: 'http://127.0.0.1:8080/realms/rpg-test', clientId: 'rpg-dashboard', grafanaUrl: null };

describe('startSession on /callback', () => {
  beforeEach(() => {
    sessionStorage.clear();
    manager.signinRedirectCallback.mockReset();
    manager.signinRedirect.mockClear();
  });
  afterEach(() => history.replaceState(null, '', '/'));

  it('a callback whose state this tab does not hold starts a fresh sign-in, once', async () => {
    history.replaceState(null, '', '/callback?code=c&state=from-another-tab');
    manager.signinRedirectCallback.mockRejectedValue(new Error('No matching state found in storage'));
    await expect(startSession(config)).resolves.toBeNull();
    expect(manager.signinRedirect).toHaveBeenCalledWith({ state: { returnTo: '/' } });
    expect(sessionStorage.getItem(callbackRetryMarker)).not.toBeNull();

    // The fresh sign-in fails the same way within the minute: the error shows, no loop.
    await expect(startSession(config)).rejects.toThrow('No matching state');
    expect(manager.signinRedirect).toHaveBeenCalledTimes(1);
  });

  it("Keycloak's own error on the callback is shown, never retried", async () => {
    history.replaceState(null, '', '/callback?error=access_denied&error_description=Denied%20by%20you');
    await expect(startSession(config)).rejects.toThrow('Denied by you');
    expect(manager.signinRedirectCallback).not.toHaveBeenCalled();
    expect(manager.signinRedirect).not.toHaveBeenCalled();
  });

  it('a good callback returns to the page the sign-in started on', async () => {
    history.replaceState(null, '', '/callback?code=c&state=s');
    manager.signinRedirectCallback.mockResolvedValue({ state: { returnTo: '/economy' }, access_token: 'x.e30.y', expired: false });
    await expect(startSession(config)).resolves.not.toBeNull();
    expect(location.pathname).toBe('/economy');
    expect(manager.signinRedirect).not.toHaveBeenCalled();
  });
});
