// Times in the viewer's local zone (hh:mm[:ss], 24 h); counts with grouping; rates as percentages with one decimal.
const time = new Intl.DateTimeFormat(undefined, { hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false });
const minutes = new Intl.DateTimeFormat(undefined, { hour: '2-digit', minute: '2-digit', hour12: false });
const dateTime = new Intl.DateTimeFormat(undefined, {
  year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false,
});
const number = new Intl.NumberFormat(undefined);

/** The .NET DateTimeOffset.MinValue: the views were never refreshed (game-analytics G7). */
export const neverMs = Date.parse('0001-01-01T00:00:00+00:00');

export const clock = (iso: string): string => time.format(new Date(iso));
export const clockMinutes = (iso: string): string => minutes.format(new Date(iso));
export const when = (iso: string): string => dateTime.format(new Date(iso));
export const n = (value: number): string => number.format(value);
export const rate = (part: number, whole: number): string => (whole > 0 ? `${((part / whole) * 100).toFixed(1)} %` : '—');
export const average = (sum: number, count: number): string => (count > 0 ? (sum / count).toFixed(1) : '—');

/** Seconds since an instant, never negative (clocks differ a little). */
export const ageSeconds = (iso: string, now: number): number => Math.max(0, Math.round((now - Date.parse(iso)) / 1000));

/** The UTC day of an instant, yyyy-MM-dd. */
export const utcDay = (ms: number): string => new Date(ms).toISOString().slice(0, 10);

/** The last <days> UTC days up to today: the areas' window (from and to included). */
export function windowDays(days: number, now: number): { from: string; to: string } {
  return { from: utcDay(now - (days - 1) * 86_400_000), to: utcDay(now) };
}
