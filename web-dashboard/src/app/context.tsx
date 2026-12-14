import { createContext, useContext } from 'react';
import type { DashboardConfig } from '../api/schemas';
import type { Session } from '../auth/session';

export interface AppContextValue {
  config: DashboardConfig;
  session: Session;
}

export const AppContext = createContext<AppContextValue | null>(null);

export function useApp(): AppContextValue {
  const value = useContext(AppContext);
  if (!value) throw new Error('useApp outside the signed-in app');
  return value;
}
