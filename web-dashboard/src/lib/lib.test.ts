import { describe, expect, it } from 'vitest';
import feed from '../api/goldens/feed.json';
import { feedSchema, type FeedItem, type ReviewFlag } from '../api/schemas';
import { hourBuckets } from '../pages/LivePage';
import { mergeFeed } from './feedMerge';
import { flagThresholds, highlights } from './flags';
import { playerTag } from './playerTag';

describe('playerTag (L10)', () => {
  it('matches the golden vectors (SHA-256 of the lower-case id, first 6 hex digits, upper case)', async () => {
    expect(await playerTag('019a2b3c-4d5e-7f60-8a7b-8c9d0e1f2a01')).toBe('#86B49B');
    expect(await playerTag('80f5a2b3-821b-58cf-a8f3-92020f399e9f')).toBe('#56689C');
    expect(await playerTag('00000000-0000-0000-0000-000000000000')).toBe('#12B937');
    expect(await playerTag('80F5A2B3-821B-58CF-A8F3-92020F399E9F')).toBe('#56689C');
  });
});

describe('mergeFeed (L9, F8)', () => {
  const items = feedSchema.parse(feed).items;
  const at = (item: FeedItem, iso: string, extra: Partial<FeedItem> = {}): FeedItem => ({ ...item, at: iso, ...extra });

  it('dedups by id, the newer poll\'s copy wins, newest first', () => {
    const first = mergeFeed([], items.slice(0, 4));
    const ended = items.find((i) => i.kind === 'RunEnded')!;
    const second = mergeFeed(first, [{ ...ended, status: 'Rejected' }, ...items.slice(2).filter((i) => i.id !== ended.id)]);
    expect(second).toHaveLength(items.length);
    expect(second.find((i) => i.id === ended.id)?.status).toBe('Rejected');
    const times = second.map((i) => Date.parse(i.at));
    expect(times).toEqual([...times].sort((a, b) => b - a));
  });

  it('a late fact with an older time lands at its own place', () => {
    const merged = mergeFeed(items.slice(0, 2), [at(items[5]!, '2026-12-13T14:00:03.500+00:00', { id: 'aaaaaaaa-0000-5000-8000-000000000001' })]);
    expect(merged.map((i) => i.kind)).toEqual(['ChallengeTier', 'RunStarted', 'PackOpened']);
  });

  it('keeps the newest 200', () => {
    const many = Array.from({ length: 250 }, (_, i) =>
      at(items[0]!, new Date(Date.UTC(2026, 11, 13, 14, 0, 0) + i * 1000).toISOString(),
        { id: `00000000-0000-5000-8000-${String(i).padStart(12, '0')}` }));
    const kept = mergeFeed([], many);
    expect(kept).toHaveLength(200);
    expect(kept[0]!.id).toBe('00000000-0000-5000-8000-000000000249');
    expect(kept.at(-1)!.id).toBe('00000000-0000-5000-8000-000000000050');
  });
});

describe('Flags highlights (L12)', () => {
  const row = (runs: number, abandoned: number, rollbacks: number, fastGapActions: number): ReviewFlag =>
    ({ playerId: '00000000-0000-0000-0000-000000000001', runs, abandoned, rollbacks, fastGapActions, displayName: null });

  it('at each threshold: highlighted', () => {
    expect(highlights(row(10, 5, 0, 0)).abandoned).toBe(true);
    expect(highlights(row(20, 0, 3, 0)).rollbacks).toBe(true);
    expect(highlights(row(1, 0, 0, flagThresholds.fastGapActions)).fastGap).toBe(true);
  });

  it('just below each threshold: not', () => {
    expect(highlights(row(10, 4, 0, 0)).abandoned).toBe(false);
    expect(highlights(row(100, 0, 14, 0)).rollbacks).toBe(false);
    expect(highlights(row(1, 0, 0, flagThresholds.fastGapActions - 1)).fastGap).toBe(false);
  });

  it('no runs: no ratio', () => {
    expect(highlights(row(0, 0, 3, 0))).toEqual({ abandoned: false, rollbacks: false, fastGap: false });
  });
});

describe('the 24-hour chart', () => {
  it('fills the hours the API left out with zeros, oldest first', () => {
    const now = Date.parse('2026-12-13T14:20:00Z');
    const buckets = hourBuckets({ asOf: '2026-12-13T14:19:00+00:00', hours: [
      { hour: '2026-12-13T14:00:00+00:00', runsStarted: 3, runsWon: 1, battles: 9, itemsTaken: 4 },
      { hour: '2026-12-12T15:00:00+00:00', runsStarted: 2, runsWon: 0, battles: 5, itemsTaken: 1 },
      { hour: '2026-12-12T14:00:00+00:00', runsStarted: 7, runsWon: 7, battles: 7, itemsTaken: 7 },   // 25 h ago: out
    ] }, now);
    expect(buckets).toHaveLength(24);
    expect(buckets[0]).toMatchObject({ hour: '15:00', runsStarted: 2 });
    expect(buckets[23]).toMatchObject({ hour: '14:00', battles: 9 });
    expect(buckets.reduce((s, b) => s + b.runsStarted, 0)).toBe(5);
  });
});
