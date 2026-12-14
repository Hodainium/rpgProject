// F7: signed in, but neither analytics-reader nor ops-admin. Nothing is polled.
export function NoAccess({ onSignOut }: { onSignOut: () => void }) {
  return (
    <div className="center-page">
      <div className="window">
        <h1>No access</h1>
        <p className="muted">
          This account can sign in, but the dashboard needs the analytics-reader or ops-admin role. Ask an operator to grant it,
          then sign in again.
        </p>
        <button type="button" className="button big" onClick={onSignOut}>Sign in as someone else</button>
      </div>
    </div>
  );
}

/** The page could not start: dashboard-config did not answer (Analytics down) or sign-in failed. */
export function StartupError({ message }: { message: string }) {
  return (
    <div className="center-page">
      <div className="window">
        <h1>The dashboard cannot start</h1>
        <p className="muted">{message}</p>
        <button type="button" className="button big" onClick={() => location.assign('/')}>Try again</button>
      </div>
    </div>
  );
}
