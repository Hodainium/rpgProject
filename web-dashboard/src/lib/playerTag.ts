// Spec live-dashboard L10: the short tag beside a player's name and id, "#" + the first 6 hex digits (upper case) of SHA-256 of
// the account id as the API sends it (lower case). Presentation only: never sent anywhere.
const cache = new Map<string, Promise<string>>();

export function playerTag(playerId: string): Promise<string> {
  const id = playerId.toLowerCase();
  let tag = cache.get(id);
  if (!tag) {
    tag = crypto.subtle.digest('SHA-256', new TextEncoder().encode(id)).then((hash) => {
      const hex = Array.from(new Uint8Array(hash).slice(0, 3), (b) => b.toString(16).padStart(2, '0')).join('');
      return '#' + hex.toUpperCase();
    });
    cache.set(id, tag);
  }
  return tag;
}
