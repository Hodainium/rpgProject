// Spec live-dashboard L9, F8: the feed has no cursor. Each poll returns the newest N; the browser merges by id (a newer poll's copy
// replaces the older one: a run ended Lost and later Rejected is the same item) and keeps the newest 200, newest first.
import type { FeedItem } from '../api/schemas';

export const feedKeep = 200;

export function mergeFeed(current: readonly FeedItem[], incoming: readonly FeedItem[], keep = feedKeep): FeedItem[] {
  const byId = new Map<string, FeedItem>();
  for (const item of current) byId.set(item.id, item);
  for (const item of incoming) byId.set(item.id, item);
  return [...byId.values()].sort(newestFirst).slice(0, keep);
}

function newestFirst(a: FeedItem, b: FeedItem): number {
  const byTime = Date.parse(b.at) - Date.parse(a.at);
  return byTime !== 0 ? byTime : a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
}
