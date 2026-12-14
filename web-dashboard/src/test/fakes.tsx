import { render } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { vi } from 'vitest';
import type { DashboardConfig } from '../api/schemas';
import { SignedIn } from '../app/App';
import { createQueryClient } from '../app/queries';
import type { Session } from '../auth/session';
import config from '../api/goldens/dashboard-config.json';

export const goldenConfig = config as DashboardConfig;

export function fakeSession(roles: string[], name = 'analyst') {
  return {
    token: (): string | null => 'access-token',
    account: () => ({ name, roles }),
    renew: vi.fn<() => Promise<boolean>>(async () => false),
    signIn: vi.fn<() => boolean>(() => true),
    signOut: vi.fn<() => void>(),
  } satisfies Session;
}

export function renderApp(roles: string[], path = '/', options: { config?: DashboardConfig } = {}) {
  const session = fakeSession(roles);
  const queryClient = createQueryClient();
  const view = render(
    <MemoryRouter initialEntries={[path]}>
      <SignedIn config={options.config ?? goldenConfig} session={session} queryClient={queryClient} />
    </MemoryRouter>,
  );
  return { session, queryClient, ...view };
}
