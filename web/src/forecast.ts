import type { ForecastDetail, ForecastKind } from "./api";
import { monthName, monthYear, shiftMonth } from "./format";
import { t } from "./t";

export const sum = (n: number[]) => n.reduce((t, x) => t + x, 0);

/** "Jan" for a part of one month, "Jan to Mar" for a longer one. */
export function partNames(start: string, months: number, parts: number): string[] {
  const size = months / parts;
  const long = months > 12; // then the year has to be said
  const name = long ? monthYear : monthName;
  return Array.from({ length: parts }, (_, i) => {
    const [a, b] = [shiftMonth(start, i * size), shiftMonth(start, i * size + size - 1)];
    return size === 1 ? name(a) : t("{0} to {1}", monthName(a), name(b));
  });
}

/** Amounts per month put together to parts. */
export const byPart = (perMonth: number[], parts: number): number[] =>
  Array.from({ length: parts }, (_, i) => sum(perMonth.slice((i * perMonth.length) / parts, ((i + 1) * perMonth.length) / parts)));

/** What an account's balance changed by in each month that has begun; 0 for the others. */
export const changes = (balances: number[], months: number): number[] =>
  Array.from({ length: months }, (_, i) => (i + 1 < balances.length ? balances[i + 1] - balances[i] : 0));

/** How much of each part is over on a day: 1 for past ones, 0 for coming ones, a share of the days for the running one. */
export function passed(start: string, months: number, parts: number, day: string): number[] {
  const size = months / parts;
  const first = (ym: string) => Date.UTC(Number(ym.slice(0, 4)), Number(ym.slice(5, 7)) - 1, 1);
  const tomorrow = Date.UTC(Number(day.slice(0, 4)), Number(day.slice(5, 7)) - 1, Number(day.slice(8, 10)) + 1);
  return Array.from({ length: parts }, (_, i) => {
    const [a, b] = [first(shiftMonth(start, i * size)), first(shiftMonth(start, (i + 1) * size))];
    return Math.min(1, Math.max(0, (tomorrow - a) / (b - a)));
  });
}

/**
 * Everything of one kind: planned per part, real per month. What has no row and what is private counts too.
 * comparable: the plan without savings on accounts the viewer can't see, because nothing is known of their real side.
 */
export function totals(d: ForecastDetail, kind: ForecastKind): { planned: number[]; comparable: number[]; actual: number[] } {
  const { months, parts } = d.forecast;
  const planned = Array<number>(parts).fill(0);
  const comparable = Array<number>(parts).fill(0);
  const actual = Array<number>(months).fill(0);
  const add = (to: number[], from: number[]) => from.forEach((x, i) => { to[i] += x; });
  for (const r of d.rows.filter((x) => x.kind === kind)) {
    add(planned, r.amounts);
    if (r.actual || r.balances) add(comparable, r.amounts);
    if (r.actual) add(actual, r.actual);
    if (r.balances) add(actual, changes(r.balances, months));
  }
  if (kind !== "saving") for (const x of [...d.other, ...d.hidden].filter((y) => y.kind === kind)) add(actual, x.actual);
  return { planned, comparable, actual };
}

/** What was planned up to a day, to the nearest cent. */
export const dueBy = (planned: number[], share: number[]): number => Math.round(planned.reduce((t, x, i) => t + x * share[i], 0));
