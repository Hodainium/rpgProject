// Spec live-dashboard L15: every answer of Analytics is parsed with one of these schemas, so a renamed or retyped field in the C#
// records (src/Rpg.Contracts/Analytics/Analytics.cs) fails loudly here, and the goldens in ./goldens are parsed by the tests.
// Field names are RpgJson's camelCase of the C# records.
import { z } from 'zod';

// The page's CSP forbids eval (L3: script-src 'self'). zod 4 would probe `new Function` once to compile faster validators; the
// probe is blocked, zod falls back to its normal path, and the browser reports the blocked attempt. Never trying removes the
// report and changes nothing else: under this CSP zod can never use that path anyway.
z.config({ jitless: true });

const guid = z.string().regex(/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i, 'a uuid');
/** A DateTimeOffset as RpgJson writes it (ISO 8601 with its offset, any sub-second precision). */
const instant = z.string().refine((value) => /^\d{4}-\d{2}-\d{2}T/.test(value) && !Number.isNaN(Date.parse(value)), 'an ISO time');
const day = z.string().regex(/^\d{4}-\d{2}-\d{2}$/, 'a yyyy-MM-dd date');
const count = z.number().int();

// ---- /now, /feed, dashboard-config (spec 3.1) -------------------------------------------------------------------------

export const nowSchema = z.object({
  asOf: instant,
  activePlayers: count,
  runsInProgress: count,
  battlesLast5Min: count,
  rollbacksLastHour: count,
  terminalRollbacksLastHour: count,
  latestFactAt: instant.nullable(),
});
export type Now = z.infer<typeof nowSchema>;

export const feedKinds = ['RunStarted', 'RunEnded', 'Battle', 'Rollback', 'PackOpened', 'ChallengeTier'] as const;
export type FeedKind = (typeof feedKinds)[number];

export const feedItemSchema = z.object({
  id: guid,
  kind: z.enum(feedKinds),
  at: instant,
  playerId: guid,
  displayName: z.string().nullable(),
  runStructureId: z.string().nullable(),
  characterIds: z.array(z.string()).nullable(),
  status: z.string().nullable(),
  floor: count.nullable(),
  encounterId: z.string().nullable(),
  outcome: z.string().nullable(),
  verified: z.boolean().nullable(),
  reason: z.string().nullable(),
  terminal: z.boolean().nullable(),
  packId: z.string().nullable(),
  rarity: z.string().nullable(),
  challengeId: z.string().nullable(),
  tier: count.nullable(),
  daily: z.boolean().nullable(),
});
export type FeedItem = z.infer<typeof feedItemSchema>;

export const feedSchema = z.object({ asOf: instant, items: z.array(feedItemSchema) });
export type Feed = z.infer<typeof feedSchema>;

const httpUrl = z.string().refine((value) => {
  try {
    const url = new URL(value);
    return url.protocol === 'http:' || url.protocol === 'https:';
  } catch {
    return false;
  }
}, 'an absolute http(s) URL');

/** L18: read before sign-in. The Grafana link lands in an href, so only http(s) passes (Analytics checks it too). */
export const dashboardConfigSchema = z.object({
  authority: httpUrl,
  clientId: z.string().min(1),
  grafanaUrl: httpUrl.nullable(),
});
export type DashboardConfig = z.infer<typeof dashboardConfigSchema>;

// ---- Leaderboards, live tiles, flags (game-analytics 3.6) -------------------------------------------------------------

export const leaderboardBoards = ['fewest-moves', 'deepest-floor', 'clears', 'streak'] as const;
export type LeaderboardBoard = (typeof leaderboardBoards)[number];

export const leaderboardEntrySchema = z.object({
  rank: count,
  playerId: guid,
  runId: guid,
  value: count,
  achievedAt: instant,
  displayName: z.string().nullable(),
});
export type LeaderboardEntry = z.infer<typeof leaderboardEntrySchema>;

export const leaderboardSchema = z.object({
  board: z.string(),
  scope: z.string(),
  entries: z.array(leaderboardEntrySchema),
});
export type Leaderboard = z.infer<typeof leaderboardSchema>;

export const liveSchema = z.object({
  asOf: instant,
  hours: z.array(z.object({ hour: instant, runsStarted: count, runsWon: count, battles: count, itemsTaken: count })),
});
export type Live = z.infer<typeof liveSchema>;

export const reviewFlagSchema = z.object({
  playerId: guid,
  runs: count,
  abandoned: count,
  rollbacks: count,
  fastGapActions: count,
  displayName: z.string().nullable(),
});
export type ReviewFlag = z.infer<typeof reviewFlagSchema>;

/** AnalyticsPage&lt;T&gt;: one page of an area, or the flags. */
export const pageSchema = <T extends z.ZodType>(row: T) =>
  z.object({ asOf: instant, verifiedOnly: z.boolean(), from: day, to: day, rows: z.array(row) });

export const flagsSchema = pageSchema(reviewFlagSchema);

// ---- The area rows (one record each) ------------------------------------------------------------------------------------

export const areaRowSchemas = {
  characters: z.object({ characterId: z.string(), runs: count, wins: count, endedRuns: count, floorsReachedSum: count }),
  parties: z.object({ characterIds: z.array(z.string()), runs: count, wins: count, floorsReachedSum: count }),
  moves: z.object({ unitId: z.string(), ability: z.string(), uses: count, extra: count, interrupts: count }),
  items: z.object({
    itemId: z.string(), kind: z.string(), source: z.string(), characterId: z.string().nullable(),
    offered: count, taken: count, bought: count, coinsSpent: count,
  }),
  events: z.object({ eventId: z.string(), page: count, choice: count, chosen: count }),
  runs: z.object({ runStructureId: z.string(), status: z.string(), floorReached: count, runs: count }),
  encounters: z.object({ encounterId: z.string(), outcome: z.string(), battles: count }),
  packs: z.object({ packId: z.string(), bought: count, gemsSpent: count, opened: count, refunded: count, gemsRefunded: count }),
  pulls: z.object({ packId: z.string(), rarity: z.string(), pulled: count, autoDusted: count, pity: count }),
  cards: z.object({
    cardId: z.string(), rarity: z.string(), pulled: count, autoDusted: count, dusted: count, crafted: count,
    dustGained: count, dustSpent: count,
  }),
  currency: z.object({ currency: z.string(), direction: z.string(), reason: z.string(), amount: count, changes: count }),
  challenges: z.object({ challengeId: z.string(), tier: count, completions: count, players: count, amount: count, granted: count }),
  balances: z.object({ currency: z.string(), accounts: count, held: count, p50: count, p90: count, max: count }),
  // Spec data-retention DR15: expired gifts (by the day of expiry) are out of the unclaimed totals.
  gifts: z.object({
    sent: count, gemsSent: count, claimed: count, gemsClaimed: count, expired: count, gemsExpired: count,
    unclaimedNow: count, gemsUnclaimedNow: count,
  }),
} as const;

export type Area = keyof typeof areaRowSchemas;
export type AreaRow<A extends Area> = z.infer<(typeof areaRowSchemas)[A]>;

/** Spec game-analytics 3.6 and analytics-economy AE7: the two groups of areas (the economy ones have no verified split). */
export const runAreas = ['characters', 'parties', 'moves', 'items', 'events', 'runs', 'encounters'] as const satisfies readonly Area[];
export const economyAreas = ['packs', 'pulls', 'cards', 'currency', 'balances', 'gifts', 'challenges'] as const satisfies readonly Area[];

const rows = areaRowSchemas;
export const areaPageSchemas = {
  characters: pageSchema(rows.characters), parties: pageSchema(rows.parties), moves: pageSchema(rows.moves),
  items: pageSchema(rows.items), events: pageSchema(rows.events), runs: pageSchema(rows.runs),
  encounters: pageSchema(rows.encounters), packs: pageSchema(rows.packs), pulls: pageSchema(rows.pulls),
  cards: pageSchema(rows.cards), currency: pageSchema(rows.currency), challenges: pageSchema(rows.challenges),
  balances: pageSchema(rows.balances), gifts: pageSchema(rows.gifts),
} as const satisfies { [A in Area]: unknown };
export type AreaPage<A extends Area> = z.infer<(typeof areaPageSchemas)[A]>;
