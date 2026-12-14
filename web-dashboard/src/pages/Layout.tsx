import { NavLink, Outlet } from 'react-router';
import { useApp } from '../app/context';
import { canSeeFlags } from '../auth/session';

export function Layout() {
  const { config, session } = useApp();
  const account = session.account();
  const pages: [string, string][] = [['/', 'Live'], ['/players', 'Players'], ['/economy', 'Economy'], ['/leaderboards', 'Leaderboards']];
  if (canSeeFlags(account)) pages.push(['/flags', 'Flags']);

  return (
    <div className="app">
      <header className="header">
        <div className="header-inner">
          <div className="brand">rpgDemo <span>· Live dashboard</span></div>
          <nav aria-label="Pages" className="nav">
            {pages.map(([to, name]) => (
              <NavLink key={to} to={to} end={to === '/'} className={({ isActive }) => (isActive ? 'nav-link active' : 'nav-link')}>
                {name}
              </NavLink>
            ))}
          </nav>
          <div className="account">
            {config.grafanaUrl && (
              <a className="outline-button" href={config.grafanaUrl} target="_blank" rel="noopener noreferrer">Open Grafana ↗</a>
            )}
            <span>{account.name} · {account.roles.filter((r) => r === 'analytics-reader' || r === 'ops-admin').join(', ')}</span>
            <button type="button" className="button" onClick={() => session.signOut()}>Sign out</button>
          </div>
        </div>
      </header>
      <main className="main">
        <Outlet />
      </main>
    </div>
  );
}
