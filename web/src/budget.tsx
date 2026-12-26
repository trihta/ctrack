import type { Project } from "./api";
import { money } from "./format";
import { t, tx } from "./t";

/** How the budget stands with what is expected in the end, reserve included. Null without a budget. */
function standing(p: Project) {
  if (p.budgetMinor === null) return null;
  const over = p.withReserveMinor - p.budgetMinor;
  if (over > 0) return { tone: "red", words: t("Over budget by {0}", money(over, p.currency)) };
  return p.withReserveMinor > p.budgetMinor * 0.9 ? { tone: "amber", words: t("Budget nearly reached") } : { tone: "green", words: p.unrated > 0 ? t("Within budget, as far as known") : t("Within budget") };
}

/** Committed (solid) and expected (lighter) as parts of the budget. When more is expected, the mark shows where the budget ends. */
export function BudgetBar({ project: p }: { project: Project }) {
  const now = standing(p);
  if (!now || p.budgetMinor === null) return null;
  const budget = p.budgetMinor;
  const whole = Math.max(budget, p.withReserveMinor, 1);
  const wide = (minor: number) => `${(Math.min(Math.max(minor, 0), whole) / whole) * 100}%`;
  const percent = (minor: number) => `${Math.round((minor / budget) * 100).toLocaleString()} %`;
  return (
    <span className={`budget ${now.tone}`}>
      <span className="bar" aria-hidden="true">
        <span className="expected" style={{ width: wide(p.withReserveMinor) }} />
        <span className="committed" style={{ width: wide(p.committedMinor) }} />
        {whole > budget && budget > 0 && <span className="mark" style={{ left: wide(budget) }} />}
      </span>
      <span className="small"><b>{now.words}</b>{budget > 0 && <span className="muted">{" "}{tx("{0} of the budget committed, {1} expected", percent(p.committedMinor), percent(p.withReserveMinor))}</span>}</span>
    </span>
  );
}
