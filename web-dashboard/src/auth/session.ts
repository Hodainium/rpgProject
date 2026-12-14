// Spec live-dashboard L5: sign-in at the realm's public client rpg-dashboard, Authorization Code + PKCE (oidc-client-ts). Tokens
// live in memory only (InMemoryWebStorage), never in localStorage; a reload signs in again through Keycloak, silently while its
// session lives. Only the PKCE state of the one redirect in flight is kept in sessionStorage. The roles shown and checked here
// are for the UI only: Analytics checks every token itself.
import { InMemoryWebStorage, UserManager, WebStorageStateStore, type User } from 'oidc-client-ts';
import type { TokenSource } from '../api/client';
import type { DashboardConfig } from '../api/schemas';

export const readerRole = 'analytics-reader';
export const opsRole = 'ops-admin';
export const callbackPath = '/callback';

export interface Account {
  name: string;
  roles: string[];
}

/** analytics-reader or ops-admin may read the dashboard; only ops-admin sees the flags. */
export const canRead = (account: Account): boolean => account.roles.includes(readerRole) || account.roles.includes(opsRole);
export const canSeeFlags = (account: Account): boolean => account.roles.includes(opsRole);

/** The flat "roles" claim of the access token (a mapper on the client, as on rpg-game). */
export function rolesOf(accessToken: string): string[] {
  try {
    const payload = accessToken.split('.')[1] ?? '';
    const json = atob(payload.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(payload.length / 4) * 4, '='));
    const roles = (JSON.parse(json) as { roles?: unknown }).roles;
    return Array.isArray(roles) ? roles.filter((r): r is string => typeof r === 'string') : [];
  } catch {
    return [];
  }
}

/** Only a path of this site is a place to return to after sign-in (no open redirect). */
export function safeReturnPath(value: unknown): string {
  return typeof value === 'string' && value.startsWith('/') && !value.startsWith('//') && !value.startsWith('/\\') ? value : '/';
}

/** When the last sign-in redirect started (sessionStorage), so a 401 right after it shows an error instead of looping. */
export const signInMarker = 'rpg-dashboard:sign-in-at';
export const signInLoopWindowMs = 60_000;

/** False while a sign-in started less than a minute ago in this tab; otherwise records this one and returns true. */
export function mayRedirectToSignIn(now = Date.now(), storage: Storage = window.sessionStorage): boolean {
  const last = Number(storage.getItem(signInMarker) ?? 0);
  if (now - last < signInLoopWindowMs) return false;
  storage.setItem(signInMarker, String(now));
  return true;
}

export interface Session extends TokenSource {
  account(): Account;
  signOut(): void;
}

class OidcSession implements Session {
  private renewing: Promise<boolean> | null = null;

  constructor(
    private readonly manager: UserManager,
    private user: User,
  ) {
    manager.events.addUserLoaded((loaded) => {
      this.user = loaded;
    });
  }

  token(): string | null {
    return this.user.access_token || null;
  }

  account(): Account {
    const profile = this.user.profile;
    return { name: String(profile.preferred_username ?? profile.sub), roles: rolesOf(this.user.access_token) };
  }

  renew(): Promise<boolean> {
    this.renewing ??= this.manager
      .signinSilent()
      .then((user) => {
        if (user) this.user = user;
        return user !== null;
      })
      .catch(() => false)
      .finally(() => {
        this.renewing = null;
      });
    return this.renewing;
  }

  signIn(): boolean {
    if (!mayRedirectToSignIn()) return false;
    void this.manager.signinRedirect({ state: { returnTo: location.pathname + location.search } });
    return true;
  }

  signOut(): void {
    void this.manager.signoutRedirect({ id_token_hint: this.user.id_token });
  }
}

export function createManager(config: DashboardConfig): UserManager {
  return new UserManager({
    authority: config.authority,
    client_id: config.clientId,
    redirect_uri: location.origin + callbackPath,
    post_logout_redirect_uri: location.origin + '/',
    response_type: 'code',
    scope: 'openid',
    userStore: new WebStorageStateStore({ store: new InMemoryWebStorage() }),
    stateStore: new WebStorageStateStore({ store: window.sessionStorage }),
    automaticSilentRenew: true, // with the refresh token, before the access token expires
    monitorSession: false,
    loadUserInfo: false,
  });
}

/**
 * Finishes a redirect back from Keycloak, or starts one. Resolves to the session, or to null while the browser leaves for the
 * sign-in page.
 */
export async function startSession(config: DashboardConfig): Promise<Session | null> {
  const manager = createManager(config);
  if (location.pathname === callbackPath) {
    const user = await manager.signinRedirectCallback();
    history.replaceState(null, '', safeReturnPath((user.state as { returnTo?: unknown } | undefined)?.returnTo));
    return new OidcSession(manager, user);
  }

  const user = await manager.getUser();
  if (user && !user.expired) {
    return new OidcSession(manager, user);
  }

  window.sessionStorage.setItem(signInMarker, String(Date.now()));   // a page load's own sign-in: always; it starts the window
  await manager.signinRedirect({ state: { returnTo: location.pathname + location.search } });
  return null;
}
