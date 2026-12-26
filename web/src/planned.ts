import type { Planned } from "./api";
import { addDays, addMonths, money, today } from "./format";
import { t } from "./t";

export interface Due { plan: Planned; on: string; minor: number | null }

/** The last day of the next 30 days, today included: a monthly cost due today counts once. */
export const in30Days = () => addDays(today(), 29);
/** The day before the same day next year. */
export const inAYear = () => addDays(addMonths(today(), 12), -1);

/** The n-th due date. Always counted from the first one and on its own day, so the 31st doesn't creep to the 28th. */
function dueDate(p: Planned, n: number): string {
  const step = n * p.intervalCount;
  return n === 0 ? p.nextDue
    : p.intervalUnit === "day" ? addDays(p.nextDue, step) : p.intervalUnit === "week" ? addDays(p.nextDue, 7 * step)
    : p.intervalUnit === "month" ? addMonths(p.nextDue, step, p.dueDay) : addMonths(p.nextDue, 12 * step, p.dueDay);
}

/** Every due date from one day to another, both included, repeats too, earliest first. Without a first day also everything that is overdue. */
export function dueBetween(plans: Planned[], from: string | null, until: string): Due[] {
  const all: Due[] = [];
  for (const plan of plans) {
    // A loan says what each of its instalments is.
    if (plan.series) {
      all.push(...plan.series.filter((x) => x.on <= until && (!from || x.on >= from)).map((x) => ({ plan, ...x })));
      continue;
    }
    // No limit to their number: however long something has been overdue, what is still to come must not be missing.
    for (let n = 0, on = dueDate(plan, 0); on <= until; on = dueDate(plan, ++n)) {
      if (!from || on >= from) all.push({ plan, on, minor: plan.expectedMinor });
      if (!plan.intervalUnit) break;
    }
  }
  return all.sort((a, b) => a.on.localeCompare(b.on));
}
export const dueUntil = (plans: Planned[], until: string) => dueBetween(plans, null, until);
/** Everything that should have been paid before today, each missed date by itself. */
export const overdue = (plans: Planned[]) => dueUntil(plans, addDays(today(), -1));

/** The total, per currency when there are several. */
export function sumDue(due: Due[]): string {
  const by = due.reduce<Record<string, number>>((t, d) => ({ ...t, [d.plan.currency]: (t[d.plan.currency] ?? 0) + (d.minor ?? 0) }), {});
  return Object.entries(by).map(([currency, minor]) => money(minor, currency)).join(" + ") || money(0);
}

/** Everything in the person's own currency at the newest rate, and what can't be in it: payments without an amount, currencies without a rate. old: the newest rate isn't new. */
export function sumOwn(due: Due[], own: string): { minor: number; converted: string[]; old: string[]; leftOut: string[]; unpriced: number } {
  const priced = due.filter((d) => d.minor !== null);
  const names = (list: Due[]) => [...new Set(list.map((d) => d.plan.currency))];
  return {
    minor: Math.round(priced.reduce((t, d) => t + d.minor! * (d.plan.rate ?? 0), 0)),
    converted: names(priced.filter((d) => d.plan.rate !== null && d.plan.currency !== own)), old: names(priced.filter((d) => d.plan.rate !== null && d.plan.oldRate)),
    leftOut: names(priced.filter((d) => d.plan.rate === null)), unpriced: due.length - priced.length,
  };
}

const words: Record<string, string> = { day: t("Every day"), week: t("Every week"), month: t("Monthly"), year: t("Yearly") };
/** Every so many days, weeks, months or years. */
const every = (n: number, unit: string) =>
  unit === "day" ? t("Every {0} days", n) : unit === "week" ? t("Every {0} weeks", n) : unit === "month" ? t("Every {0} months", n) : t("Every {0} years", n);
export const repeat = (n: number, unit: string) => (n === 1 ? words[unit] : every(n, unit));

export function repeats(p: Planned): string {
  if (!p.intervalUnit) return t("Once");
  return repeat(p.intervalCount ?? 1, p.intervalUnit);
}
