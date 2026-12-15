// Spec live-dashboard L12: one table per area, ranked as the API ranks them. Ids as stored (no content names yet, section 8).
import type { AreaRow, Area } from '../api/schemas';
import type { Column } from '../components/DataTable';
import { average, rate } from '../lib/format';

type Columns = { [A in Area]: Column<AreaRow<A>>[] };

export const areaNames: Record<Area, string> = {
  characters: 'Characters', parties: 'Parties', moves: 'Moves', items: 'Items', events: 'Events', runs: 'Runs',
  encounters: 'Encounters', packs: 'Packs', pulls: 'Pulls', cards: 'Cards', currency: 'Currency', balances: 'Balances',
  gifts: 'Gifts', challenges: 'Challenges',
};

export const areaCaptions: Record<Area, string> = {
  characters: 'runs each character was in; win rate and floor over its ended runs',
  parties: 'one row per set of characters, any slot order',
  moves: 'party moves by unit and ability',
  items: 'offered, taken and bought, by where they were on offer',
  events: 'choices made in event rooms',
  runs: 'how far runs get, by end status',
  encounters: 'battles by claimed outcome (verified rows: the proved outcome)',
  packs: 'packs bought, opened and refunded',
  pulls: 'what came out of each pack, by rarity',
  cards: 'each card: pulled, dusted, crafted',
  currency: 'gems and dust in and out, by reason',
  balances: 'a snapshot as of the last refresh: the window does not apply',
  gifts: 'operator gifts sent and claimed; unclaimed as of now',
  challenges: 'tiers completed, the players and the gems they were worth',
};

const num = { numeric: true } as const;

export const areaColumns: Columns = {
  characters: [
    { header: 'Character', cell: (r) => r.characterId, rowHeader: true },
    { header: 'Runs', cell: (r) => r.runs, bar: (r) => r.runs },
    { header: 'Wins', cell: (r) => r.wins, ...num },
    { header: 'Win rate', cell: (r) => rate(r.wins, r.endedRuns), ...num },
    { header: 'Avg floor reached', cell: (r) => average(r.floorsReachedSum, r.endedRuns), ...num },
  ],
  parties: [
    { header: 'Party', cell: (r) => r.characterIds.join(', '), rowHeader: true },
    { header: 'Runs', cell: (r) => r.runs, bar: (r) => r.runs },
    { header: 'Wins', cell: (r) => r.wins, ...num },
    { header: 'Win rate', cell: (r) => rate(r.wins, r.runs), ...num },
  ],
  moves: [
    { header: 'Unit', cell: (r) => r.unitId, rowHeader: true },
    { header: 'Ability', cell: (r) => r.ability },
    { header: 'Uses', cell: (r) => r.uses, bar: (r) => r.uses },
    { header: 'One More', cell: (r) => r.extra, ...num },
    { header: 'Interrupts', cell: (r) => r.interrupts, ...num },
  ],
  items: [
    { header: 'Item', cell: (r) => r.itemId, rowHeader: true },
    { header: 'Kind', cell: (r) => r.kind },
    { header: 'Source', cell: (r) => r.source },
    { header: 'Character', cell: (r) => r.characterId ?? '—' },
    { header: 'Offered', cell: (r) => r.offered, ...num },
    { header: 'Taken', cell: (r) => r.taken, bar: (r) => r.taken },
    { header: 'Bought', cell: (r) => r.bought, ...num },
    { header: 'Coins spent', cell: (r) => r.coinsSpent, ...num },
  ],
  events: [
    { header: 'Event', cell: (r) => r.eventId, rowHeader: true },
    { header: 'Page', cell: (r) => r.page, ...num },
    { header: 'Choice', cell: (r) => r.choice, ...num },
    { header: 'Chosen', cell: (r) => r.chosen, bar: (r) => r.chosen },
  ],
  runs: [
    { header: 'Run', cell: (r) => r.runStructureId, rowHeader: true },
    { header: 'Status', cell: (r) => r.status },
    { header: 'Floor reached', cell: (r) => r.floorReached, ...num },
    { header: 'Runs', cell: (r) => r.runs, bar: (r) => r.runs },
  ],
  encounters: [
    { header: 'Encounter', cell: (r) => r.encounterId, rowHeader: true },
    { header: 'Outcome', cell: (r) => r.outcome },
    { header: 'Battles', cell: (r) => r.battles, bar: (r) => r.battles },
  ],
  packs: [
    { header: 'Pack', cell: (r) => r.packId, rowHeader: true },
    { header: 'Bought', cell: (r) => r.bought, bar: (r) => r.bought },
    { header: 'Gems spent', cell: (r) => r.gemsSpent, ...num },
    { header: 'Opened', cell: (r) => r.opened, ...num },
    { header: 'Refunded', cell: (r) => r.refunded, ...num },
    { header: 'Gems refunded', cell: (r) => r.gemsRefunded, ...num },
  ],
  pulls: [
    { header: 'Pack', cell: (r) => r.packId, rowHeader: true },
    { header: 'Rarity', cell: (r) => r.rarity },
    { header: 'Pulled', cell: (r) => r.pulled, bar: (r) => r.pulled },
    { header: 'Auto-dusted', cell: (r) => r.autoDusted, ...num },
    { header: 'Pity', cell: (r) => r.pity, ...num },
  ],
  cards: [
    { header: 'Card', cell: (r) => r.cardId, rowHeader: true },
    { header: 'Rarity', cell: (r) => r.rarity },
    { header: 'Pulled', cell: (r) => r.pulled, bar: (r) => r.pulled },
    { header: 'Auto-dusted', cell: (r) => r.autoDusted, ...num },
    { header: 'Dusted', cell: (r) => r.dusted, ...num },
    { header: 'Crafted', cell: (r) => r.crafted, ...num },
    { header: 'Dust gained', cell: (r) => r.dustGained, ...num },
    { header: 'Dust spent', cell: (r) => r.dustSpent, ...num },
  ],
  currency: [
    { header: 'Currency', cell: (r) => r.currency, rowHeader: true },
    { header: 'Direction', cell: (r) => r.direction },
    { header: 'Reason', cell: (r) => r.reason },
    { header: 'Amount', cell: (r) => r.amount, bar: (r) => r.amount },
    { header: 'Changes', cell: (r) => r.changes, ...num },
  ],
  balances: [
    { header: 'Currency', cell: (r) => r.currency, rowHeader: true },
    { header: 'Accounts', cell: (r) => r.accounts, ...num },
    { header: 'Held', cell: (r) => r.held, bar: (r) => r.held },
    { header: 'Median', cell: (r) => r.p50, ...num },
    { header: '90th percentile', cell: (r) => r.p90, ...num },
    { header: 'Max', cell: (r) => r.max, ...num },
  ],
  gifts: [
    { header: 'Sent', cell: (r) => r.sent, ...num },
    { header: 'Gems sent', cell: (r) => r.gemsSent, ...num },
    { header: 'Claimed', cell: (r) => r.claimed, ...num },
    { header: 'Gems claimed', cell: (r) => r.gemsClaimed, ...num },
    { header: 'Expired', cell: (r) => r.expired, ...num },
    { header: 'Gems expired', cell: (r) => r.gemsExpired, ...num },
    { header: 'Unclaimed now', cell: (r) => r.unclaimedNow, ...num },
    { header: 'Gems unclaimed now', cell: (r) => r.gemsUnclaimedNow, ...num },
  ],
  challenges: [
    { header: 'Challenge', cell: (r) => r.challengeId, rowHeader: true },
    { header: 'Tier', cell: (r) => r.tier, ...num },
    { header: 'Completions', cell: (r) => r.completions, bar: (r) => r.completions },
    { header: 'Players', cell: (r) => r.players, ...num },
    { header: 'Gems worth', cell: (r) => r.amount, ...num },
    { header: 'Gems granted', cell: (r) => r.granted, ...num },
  ],
};
