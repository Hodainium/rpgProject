// Spec live-dashboard 2.1: read dashboard-config (anonymous) first, then sign in; then the pages. Without analytics-reader or
// ops-admin the app shows "No access" and polls nothing (F7).
import { QueryClientProvider, type QueryClient } from '@tanstack/react-query';
import { useEffect, useMemo, useState } from 'react';
import { Navigate, Route, Routes } from 'react-router';
import { getJson } from '../api/client';
import { dashboardConfigSchema, economyAreas, runAreas, type DashboardConfig } from '../api/schemas';
import { callbackPath, canRead, canSeeFlags, type Session } from '../auth/session';
import { AreaPage } from '../pages/AreaPage';
import { FlagsPage } from '../pages/FlagsPage';
import { Layout } from '../pages/Layout';
import { LeaderboardsPage } from '../pages/LeaderboardsPage';
import { LivePage } from '../pages/LivePage';
import { NoAccess, StartupError } from '../pages/NoAccess';
import { AppContext } from './context';
import { createQueryClient } from './queries';

export type StartSession = (config: DashboardConfig) => Promise<Session | null>;

type BootState =
  | { kind: 'loading' }
  | { kind: 'error'; message: string }
  | { kind: 'ready'; config: DashboardConfig; session: Session; landing: string };

export function Boot({ startSession }: { startSession: StartSession }) {
  const [state, setState] = useState<BootState>({ kind: 'loading' });

  useEffect(() => {
    let live = true;
    (async () => {
      let config: DashboardConfig;
      try {
        config = await getJson('dashboard-config', dashboardConfigSchema, null);
      } catch (error) {
        if (live) setState({ kind: 'error', message: `Analytics did not give the dashboard its settings (${(error as Error).message}).` });
        return;
      }
      try {
        const session = await startSession(config);
        if (live && session) {
          // Back from Keycloak the browser's URL is the page the sign-in started on (startSession set it with
          // history.replaceState) while the router still holds /callback: its callback route moves there (see SignedIn).
          setState({ kind: 'ready', config, session, landing: window.location.pathname + window.location.search });
        }
      } catch (error) {
        if (live) setState({ kind: 'error', message: `Sign-in failed (${(error as Error).message}).` });
      }
    })();
    return () => {
      live = false;
    };
  }, [startSession]);

  switch (state.kind) {
    case 'loading':
      return <div className="center-page"><p className="muted">Signing in…</p></div>;
    case 'error':
      return <StartupError message={state.message} />;
    case 'ready':
      return <SignedIn config={state.config} session={state.session} landing={state.landing} />;
  }
}

export function SignedIn({ config, session, queryClient, landing = '/' }: {
  config: DashboardConfig; session: Session; queryClient?: QueryClient; landing?: string;
}) {
  const client = useMemo(() => queryClient ?? createQueryClient(), [queryClient]);
  const context = useMemo(() => ({ config, session }), [config, session]);
  const account = session.account();
  if (!canRead(account)) {
    return <NoAccess onSignOut={() => session.signOut()} />;
  }

  return (
    <AppContext.Provider value={context}>
      <QueryClientProvider client={client}>
        <Routes>
          <Route element={<Layout />}>
            <Route index element={<LivePage />} />
            <Route path="players" element={
              <AreaPage key="players" title="Players" subtitle="what players pick and how far they get" areas={runAreas} verifiedSwitch />} />
            <Route path="economy" element={
              <AreaPage key="economy" title="Economy" subtitle="packs, cards, currencies, gifts and challenges" areas={economyAreas}
                verifiedSwitch={false} />} />
            <Route path="leaderboards" element={<LeaderboardsPage />} />
            {canSeeFlags(account) && <Route path="flags" element={<FlagsPage />} />}
            <Route path={callbackPath.slice(1)} element={<Navigate to={landing.startsWith(callbackPath) ? '/' : landing} replace />} />
            <Route path="*" element={<Navigate to="/" replace />} />
          </Route>
        </Routes>
      </QueryClientProvider>
    </AppContext.Provider>
  );
}
