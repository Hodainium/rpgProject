// Spec live-dashboard L12 (decided by the user, 2026-12-13): a Flags value worth a look is highlighted; the numbers are always shown.
import type { ReviewFlag } from '../api/schemas';

export const flagThresholds = {
  /** Half or more of the player's runs abandoned. */
  abandonedShare: 0.5,
  /** 0.15 or more rollbacks per run. */
  rollbacksPerRun: 0.15,
  /** 50 or more fast-gap actions. */
  fastGapActions: 50,
} as const;

export interface FlagHighlights {
  abandoned: boolean;
  rollbacks: boolean;
  fastGap: boolean;
}

export function highlights(row: ReviewFlag): FlagHighlights {
  return {
    abandoned: row.runs > 0 && row.abandoned / row.runs >= flagThresholds.abandonedShare,
    rollbacks: row.runs > 0 && row.rollbacks / row.runs >= flagThresholds.rollbacksPerRun,
    fastGap: row.fastGapActions >= flagThresholds.fastGapActions,
  };
}
