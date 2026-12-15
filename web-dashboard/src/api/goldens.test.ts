// Spec live-dashboard L15, F12, 6.4: the JSON goldens are what RpgJson writes for the C# records (Rpg.Contracts.Tests compares
// them); each must parse with the dashboard's schema, and carry exactly the schema's fields, so a renamed, added or retyped
// field fails one side or the other.
import { describe, expect, it } from 'vitest';
import { z } from 'zod';
import config from './goldens/dashboard-config.json';
import feed from './goldens/feed.json';
import gifts from './goldens/gifts.json';
import leaderboard from './goldens/leaderboard.json';
import now from './goldens/now.json';
import {
  areaRowSchemas, dashboardConfigSchema, feedItemSchema, feedKinds, feedSchema, leaderboardEntrySchema, leaderboardSchema, nowSchema,
} from './schemas';

const keys = (schema: z.ZodObject) => Object.keys(schema.shape).sort();
const sameFields = (value: object, schema: z.ZodObject) => expect(Object.keys(value).sort()).toEqual(keys(schema));

describe('goldens', () => {
  it('now.json parses', () => {
    expect(nowSchema.parse(now).activePlayers).toBe(12);
    sameFields(now, nowSchema);
  });

  it('feed.json parses, one item of each kind', () => {
    const parsed = feedSchema.parse(feed);
    expect(parsed.items.map((i) => i.kind).sort()).toEqual([...feedKinds].sort());
    sameFields(feed, feedSchema);
    for (const item of feed.items) sameFields(item, feedItemSchema);
  });

  it('leaderboard.json parses, a name and a null name', () => {
    const parsed = leaderboardSchema.parse(leaderboard);
    expect(parsed.entries.map((e) => e.displayName)).toEqual(['vlad', null]);
    sameFields(leaderboard, leaderboardSchema);
    for (const entry of leaderboard.entries) sameFields(entry, leaderboardEntrySchema);
  });

  // Spec data-retention DR15: the gifts row gains expired and gemsExpired.
  it('gifts.json parses, with the expired gifts', () => {
    expect(areaRowSchemas.gifts.parse(gifts).expired).toBe(1);
    sameFields(gifts, areaRowSchemas.gifts);
  });

  it('dashboard-config.json parses', () => {
    expect(dashboardConfigSchema.parse(config).clientId).toBe('rpg-dashboard');
    sameFields(config, dashboardConfigSchema);
  });

  it('a retyped or missing field fails', () => {
    expect(nowSchema.safeParse({ ...now, activePlayers: '12' }).success).toBe(false);
    const { latestFactAt: _, ...missing } = now;
    expect(nowSchema.safeParse(missing).success).toBe(false);
    expect(feedSchema.safeParse({ ...feed, items: [{ ...feed.items[0], kind: 'Unknown' }] }).success).toBe(false);
  });

  it('a Grafana link that is not http(s) is refused', () => {
    expect(dashboardConfigSchema.safeParse({ ...config, grafanaUrl: 'javascript:alert(1)' }).success).toBe(false);
    expect(dashboardConfigSchema.safeParse({ ...config, grafanaUrl: null }).success).toBe(true);
  });
});

describe('zod under the CSP', () => {
  it('never tries eval (jitless), so the browser reports no blocked eval', () => {
    expect(z.config().jitless).toBe(true);
  });
});
