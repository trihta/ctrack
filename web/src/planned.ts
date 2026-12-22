import type { Planned } from "./api";
import { addDays, addMonths, money } from "./format";

export interface Due { plan: Planned; on: string }

/** Every due date up to a day, repeats included, earliest first. Overdue ones count too. */
export function dueUntil(plans: Planned[], until: string): Due[] {
  const all: Due[] = [];
  for (const plan of plans) {
    // Always counted from the first date, so the 31st doesn't creep to the 28th.
    for (let n = 0; n < 400; n++) {
      const step = n * plan.intervalCount;
      const on = n === 0 ? plan.nextDue
        : plan.intervalUnit === "day" ? addDays(plan.nextDue, step) : plan.intervalUnit === "week" ? addDays(plan.nextDue, 7 * step)
        : plan.intervalUnit === "month" ? addMonths(plan.nextDue, step) : addMonths(plan.nextDue, 12 * step);
      if (on > until) break;
      all.push({ plan, on });
      if (!plan.intervalUnit) break;
    }
  }
  return all.sort((a, b) => a.on.localeCompare(b.on));
}

/** The total, per currency when there are several. */
export function sumDue(due: Due[]): string {
  const by = due.reduce<Record<string, number>>((t, d) => ({ ...t, [d.plan.currency]: (t[d.plan.currency] ?? 0) + (d.plan.expectedMinor ?? 0) }), {});
  return Object.entries(by).map(([currency, minor]) => money(minor, currency)).join(" + ") || money(0);
}

const words: Record<string, string> = { day: "Every day", week: "Every week", month: "Monthly", year: "Yearly" };
export function repeats(p: Planned): string {
  if (!p.intervalUnit) return "Once";
  return p.intervalCount === 1 ? words[p.intervalUnit] : `Every ${p.intervalCount} ${p.intervalUnit}s`;
}
