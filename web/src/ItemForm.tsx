import { useState } from "react";
import type { Item, ItemDetail } from "./api";
import { CurrencySelect } from "./CurrencySelect";
import { amountProblem, decimal, minorToInput, parseMoney, parsePercent, parseQuantity, today } from "./format";
import { createIn, saveIn, startHome } from "./home";
import { ErrorText, Field, ShareSelect, useAction, useDefaults } from "./ui";

type Change = "manual" | "linear" | "yearly" | "none";

/** An asset, new or changed: what it cost and how its value changes. Everything else is behind More. */
export function ItemForm({ item, items, onClose }: { item?: ItemDetail["item"]; items: Item[]; onClose?: () => void }) {
  const defaults = useDefaults();
  const months = item?.usefulLifeMonths ?? null;
  const empty = {
    name: item?.name ?? "", price: minorToInput(item?.purchaseMinor), on: item ? item.purchasedOn ?? "" : today(), change: (item?.valuation ?? "manual") as Change,
    life: months === null ? "" : String(months % 12 ? months : months / 12), unit: months !== null && months % 12 ? "months" : "years",
    end: item?.residualMinor ? minorToInput(item.residualMinor) : "", percent: item?.yearlyChange == null ? "" : decimal(item.yearlyChange),
    worth: minorToInput(item?.currentValueMinor), worthOn: item?.valueAsOf ?? today(), category: item?.category ?? "", parentId: item?.parentId ?? "", currency: item?.currency ?? defaults.defaultCurrency,
  };
  const [f, setF] = useState(empty);
  const set = (change: Partial<typeof empty>) => setF({ ...f, ...change });
  const [community, setCommunity] = useState(startHome(item, defaults.defaultCommunityId));
  const [wrong, setWrong] = useState("");
  const save = useAction((b: object) => (item ? saveIn("item", `/api/items/${item.id}`, item.id, b, community, item) : createIn("item", "/api/items", b, community)), [["items"], ["item"], ["networth"]]);
  /** An optional amount: undefined when it can't be read. */
  const optional = (text: string) => { if (!text.trim()) return null; const minor = parseMoney(text); return minor === null || minor < 0 ? undefined : minor; };

  return (
    <form aria-label={item ? "Change asset" : "New asset"} className="stack" onSubmit={(e) => {
      e.preventDefault();
      const [purchaseMinor, currentValueMinor, residualMinor] = [optional(f.price), optional(f.worth), f.change === "linear" ? optional(f.end) : null];
      if (purchaseMinor === undefined) return setWrong(amountProblem(f.price));
      if (currentValueMinor === undefined) return setWrong(`Worth: ${amountProblem(f.worth)}`);
      if (residualMinor === undefined) return setWrong(`Worth at the end: ${amountProblem(f.end)}`);
      const life = parseQuantity(f.life);
      const usefulLifeMonths = f.change === "linear" && life !== null ? Math.round(life * (f.unit === "years" ? 12 : 1)) : null;
      if (f.change === "linear" && !usefulLifeMonths) return setWrong("Enter how long you will use it, e.g. 8 years");
      if (f.change === "linear" && (purchaseMinor === null || !f.on)) return setWrong("To lose value evenly it needs a price and the day it was bought");
      const yearlyChange = f.change === "yearly" ? parsePercent(f.percent) : null;
      if (f.change === "yearly" && (yearlyChange === null || Math.abs(yearlyChange) > 100)) return setWrong("Enter the change in % a year, e.g. 3 or -15");
      if (f.change === "yearly" && currentValueMinor === null && (purchaseMinor === null || !f.on)) return setWrong("It needs a price and the day it was bought, or what it is worth today");
      setWrong("");
      save.mutate({
        name: f.name, category: f.category, parentId: f.parentId || null, purchasedOn: f.on || null, purchaseMinor, currency: f.currency, valuation: f.change,
        usefulLifeMonths, residualMinor, yearlyChange, currentValueMinor, valueAsOf: currentValueMinor === null ? null : f.worthOn || today(),
        // Kept as they are: this form doesn't show them.
        sharedAccountId: item?.sharedAccountId ?? null, locationId: item?.locationId ?? null, purchaseEntryId: item?.purchaseEntryId ?? null, warrantyUntil: item?.warrantyUntil ?? null,
        serial: item?.serial ?? null, loanAccountId: item?.loanAccountId ?? null, notes: item?.notes ?? null,
      }, { onSuccess: () => { if (!item) setF(empty); onClose?.(); } });
    }}>
      <div className="fields">
        <Field label="Name" wide><input value={f.name} onChange={(e) => set({ name: e.target.value })} required placeholder="Apartment, Fridge…" /></Field>
        <Field label="Price"><input inputMode="decimal" value={f.price} onChange={(e) => set({ price: e.target.value })} placeholder="0,00" /></Field>
        <Field label="Bought on"><input type="date" value={f.on} onChange={(e) => set({ on: e.target.value })} /></Field>
        <Field label="How does its value change?" wide>
          <select value={f.change} onChange={(e) => set({ change: e.target.value as Change })}>
            <option value="manual">Stays the same</option><option value="linear">Loses value evenly</option><option value="yearly">Changes by % a year</option>
            {item?.valuation === "none" && <option value="none">Don't show a value</option>}
          </select>
        </Field>
        {f.change === "linear" && <>
          <Field label="Used for"><input inputMode="decimal" value={f.life} onChange={(e) => set({ life: e.target.value })} placeholder="8" /></Field>
          <Field label="Counted in"><select value={f.unit} onChange={(e) => set({ unit: e.target.value })}><option value="years">Years</option><option value="months">Months</option></select></Field>
          <Field label="Worth at the end"><input inputMode="decimal" value={f.end} onChange={(e) => set({ end: e.target.value })} placeholder="0,00" /></Field>
        </>}
        {f.change === "yearly" && <Field label="% a year, with a minus for a loss"><input value={f.percent} onChange={(e) => set({ percent: e.target.value })} placeholder="3 or -15" /></Field>}
      </div>
      <details open={!!item?.currentValueMinor || undefined}>
        <summary className="muted">More</summary>
        <div className="fields" style={{ marginTop: 10 }}>
          <Field label="Worth, if you know better"><input inputMode="decimal" value={f.worth} onChange={(e) => set({ worth: e.target.value })} placeholder="An appraisal" /></Field>
          {f.worth.trim() && <Field label="On which day"><input type="date" max={today()} value={f.worthOn} onChange={(e) => set({ worthOn: e.target.value })} /></Field>}
          <Field label="Category"><input value={f.category} onChange={(e) => set({ category: e.target.value })} placeholder="property" /></Field>
          <Field label="Inside"><select value={f.parentId} onChange={(e) => set({ parentId: e.target.value })}><option value="">—</option>{items.filter((i) => i.id !== item?.id).map((i) => <option key={i.id} value={i.id}>{i.name}</option>)}</select></Field>
          <Field label="Currency"><CurrencySelect value={f.currency} onChange={(currency) => set({ currency })} /></Field>
          <ShareSelect value={community} onChange={setCommunity} record={item} />
        </div>
      </details>
      <div className="row"><button className="primary" disabled={save.isPending}>{item ? "Save" : "Add"}</button>{onClose && <button type="button" onClick={onClose}>Cancel</button>}</div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={save.error} />
    </form>
  );
}
