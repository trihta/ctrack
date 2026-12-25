import { Choose } from "./Choose";
import { useQuery } from "@tanstack/react-query";
import { api, type CostCentre } from "./api";
import { amountProblem, minorToInput, money, parseMoney } from "./format";
import { Icon } from "./icons";
import { Field } from "./ui";
import { t, tx } from "./t";

/** As the server keeps it. amountMinor null: all of the payment. */
export interface CostPart { centreId: string; amountMinor: number | null }
/** As it is being typed: one cost centre for all of it, or several with an amount each. */
export type Costs = { centre: string } | { parts: { centreId: string; text: string }[] };
export const noCosts: Costs = { centre: "" };

export const useCostCentres = () => useQuery({ queryKey: ["cost-centres"], queryFn: () => api.get<CostCentre[]>("/api/cost-centres") });

export const costsOf = (parts: CostPart[]): Costs =>
  !parts.length ? noCosts : parts.length === 1 && parts[0].amountMinor === null ? { centre: parts[0].centreId }
    : { parts: parts.map((p) => ({ centreId: p.centreId, text: minorToInput(p.amountMinor) })) };

/** What to save, or what is wrong with it. Rows left empty don't count. */
export function readCosts(costs: Costs, totalMinor: number | null): CostPart[] | string {
  if ("centre" in costs) return costs.centre ? [{ centreId: costs.centre, amountMinor: null }] : [];
  const parts: CostPart[] = [];
  for (const { centreId, text } of costs.parts) {
    if (!centreId && !text.trim()) continue;
    if (!centreId) return t("Select a cost centre for each part");
    const minor = parseMoney(text);
    if (!minor || minor <= 0) return amountProblem(text, t("Enter an amount for each part, e.g. 12,50"));
    if (parts.some((p) => p.centreId === centreId)) return t("Each cost centre requires one amount greater than zero");
    parts.push({ centreId, amountMinor: minor });
  }
  if (totalMinor !== null && parts.reduce((s, p) => s + p.amountMinor!, 0) > totalMinor) return t("The parts exceed the amount of the payment");
  return parts;
}

export const saveCosts = (entryId: string, parts: CostPart[]) => api.put(`/api/entries/${entryId}/cost-centres`, { parts });

/** What the money was for. The payment stays in its account; this only counts it. Hidden for people without cost centres. */
export function CostSelect({ value, onChange, currency, totalMinor }: { value: Costs; onChange: (v: Costs) => void; currency: string; totalMinor: number | null }) {
  const centres = useCostCentres();
  const split = "parts" in value;
  const used = split ? value.parts.map((p) => p.centreId) : [value.centre];
  const open = (centres.data ?? []).filter((c) => used.includes(c.id) || (c.canEdit && !c.archived && c.currency === currency));
  if (!open.length) return null;
  const others = open.filter((c) => c.communityId && used.includes(c.id)).map((c) => c.name);
  const options = open.map((c) => <option key={c.id} value={c.id}>{c.name}</option>);
  const hint = others.length > 0 && <p className="muted small wide">{t("All members of {0} can view the date and amount of this entry.", others.join(", "))}</p>;
  if (!split) return (
    <>
      <Field label={t("Cost centre")}>
        <Choose value={value.centre} onChange={(e) => onChange(e.target.value === "split" ? { parts: [{ centreId: value.centre, text: "" }] } : { centre: e.target.value })}>
          <option value="">{t("None")}</option>{options}<option value="split">{t("Split amount…")}</option>
        </Choose>
      </Field>
      {hint}
    </>
  );
  const set = (i: number, p: Partial<{ centreId: string; text: string }>) => onChange({ parts: value.parts.map((x, j) => (j === i ? { ...x, ...p } : x)) });
  const left = totalMinor === null ? null : totalMinor - value.parts.reduce((s, p) => s + (parseMoney(p.text) ?? 0), 0);
  return (
    <fieldset className="wide costparts">
      <legend>{t("Cost centres")}</legend>
      {value.parts.map((p, i) => (
        <div key={i} className="costpart">
          <Choose aria-label={t("Cost centre {0}", i + 1)} value={p.centreId} onChange={(e) => set(i, { centreId: e.target.value })}><option value="">{t("Select…")}</option>{options}</Choose>
          <input aria-label={t("Amount {0}", i + 1)} inputMode="decimal" placeholder="0,00" value={p.text} onChange={(e) => set(i, { text: e.target.value })} />
          <button type="button" className="icon" aria-label={t("Remove part {0}", i + 1)} onClick={() => onChange(value.parts.length > 1 ? { parts: value.parts.filter((_, j) => j !== i) } : noCosts)}><Icon name="close" size={16} /></button>
        </div>
      ))}
      <div className="row between">
        {open.length > value.parts.length ? <button type="button" className="small" onClick={() => onChange({ parts: [...value.parts, { centreId: "", text: left && left > 0 ? minorToInput(left) : "" }] })}>{t("Add part")}</button> : <span />}
        {left !== null && <span className={`small ${left < 0 ? "neg" : "muted"}`}>{left < 0 ? tx("{0} over the amount", money(-left, currency)) : tx("{0} not assigned", money(left, currency))}</span>}
      </div>
      {hint}
    </fieldset>
  );
}
