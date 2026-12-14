// Spec live-dashboard L10: every player shows the display name ("—" while unknown), the short tag and the full account id with a
// copy button.
import { useEffect, useState } from 'react';
import { playerTag } from '../lib/playerTag';

export function PlayerCell({ playerId, displayName }: { playerId: string; displayName: string | null }) {
  const [tag, setTag] = useState<string>('');
  const [copied, setCopied] = useState(false);

  useEffect(() => {
    let live = true;
    void playerTag(playerId).then((value) => live && setTag(value));
    return () => {
      live = false;
    };
  }, [playerId]);

  useEffect(() => {
    if (!copied) return;
    const timer = setTimeout(() => setCopied(false), 1500);
    return () => clearTimeout(timer);
  }, [copied]);

  const copy = () => {
    void navigator.clipboard?.writeText(playerId).then(() => setCopied(true), () => setCopied(false));
  };

  return (
    <div className="player">
      <span className={displayName ? 'player-name' : 'player-name unknown'}>{displayName ?? '—'}</span>
      <span className="player-tag" data-testid="player-tag">{tag}</span>
      <code className="player-id">{playerId}</code>
      <button type="button" className="icon-button" onClick={copy}
        aria-label={`Copy account id ${playerId}`} title={copied ? 'Copied' : 'Copy account id'}>
        {copied ? (
          <svg width="16" height="16" viewBox="0 0 24 24" aria-hidden="true"><path d="M5 12l5 5L20 7" /></svg>
        ) : (
          <svg width="16" height="16" viewBox="0 0 24 24" aria-hidden="true">
            <rect x="9" y="9" width="12" height="12" rx="2" /><path d="M5 15V5a2 2 0 0 1 2-2h10" />
          </svg>
        )}
      </button>
      <span className="sr-only" aria-live="polite">{copied ? 'Copied' : ''}</span>
    </div>
  );
}
