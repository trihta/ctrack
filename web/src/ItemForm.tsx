import { Choose } from "./Choose";
import { useState } from "react";
import type { Item, ItemDetail } from "./api";
import { CurrencySelect } from "./CurrencySelect";
import { amountProblem, decimal, minorToInput, parseMoney, parsePercent, parseQuantity, today } from "./format";
import { createIn, saveIn, startHome } from "./home";
import { PanelForm } from "./panel";
import { Field, ShareSelect, useAction, useDefaults } from "./ui";
import { t } from "./t";

type Change = "manual" | "linear" | "yearly" | "none";

/** An asset, new or changed: what it cost and how its value changes. Everything else is behind More. */
export function ItemForm({ item, items, onClose }: { item?: ItemDetail["item"]; items: Item[]; onClose: () => void }) {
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
    <PanelForm title={item ? t("Edit asset") : t("New asset")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error} onSubmit={() => {
      const [purchaseMinor, currentValueMinor, residualMinor] = [optional(f.price), optional(f.worth), f.change === "linear" ? optional(f.end) : null];
      if (purchaseMinor === undefined) return setWrong(amountProblem(f.price));
      if (currentValueMinor === undefined) return setWrong(t("Value: {0}", amountProblem(f.worth)));
      if (residualMinor === undefined) return setWrong(t("Residual value: {0}", amountProblem(f.end)));
      const life = parseQuantity(f.life);
      const usefulLifeMonths = f.change === "linear" && life !== null ? Math.round(life * (f.unit === "years" ? 12 : 1)) : null;
      if (f.change === "linear" && !usefulLifeMonths) return setWrong(t("Enter the expected useful life, e.g. 8 years"));
      if (f.change === "linear" && (purchaseMinor === null || !f.on)) return setWrong(t("Straight-line depreciation requires a purchase price and date"));
      const yearlyChange = f.change === "yearly" ? parsePercent(f.percent) : null;
      if (f.change === "yearly" && (yearlyChange === null || Math.abs(yearlyChange) > 100)) return setWrong(t("Enter the annual change in %, e.g. 3 or -15"));
      if (f.change === "yearly" && currentValueMinor === null && (purchaseMinor === null || !f.on)) return setWrong(t("Enter the purchase price and date, or the current value"));
      setWrong("");
      save.mutate({
        name: f.name, category: f.category, parentId: f.parentId || null, purchasedOn: f.on || null, purchaseMinor, currency: f.currency, valuation: f.change,
        usefulLifeMonths, residualMinor, yearlyChange, currentValueMinor, valueAsOf: currentValueMinor === null ? null : f.worthOn || today(),
        // Kept as they are: this form doesn't show them.
        sharedAccountId: item?.sharedAccountId ?? null, locationId: item?.locationId ?? null, purchaseEntryId: item?.purchaseEntryId ?? null, warrantyUntil: item?.warrantyUntil ?? null,
        serial: item?.serial ?? null, loanAccountId: item?.loanAccountId ?? null, notes: item?.notes ?? null,
      }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={f.name} onChange={(e) => set({ name: e.target.value })} required placeholder={t("Apartment, Fridge…")} /></Field>
        <Field label={t("Price")}><input inputMode="decimal" value={f.price} onChange={(e) => set({ price: e.target.value })} placeholder="0,00" /></Field>
        <Field label={t("Purchase date")}><input type="date" value={f.on} onChange={(e) => set({ on: e.target.value })} /></Field>
        <Field label={t("Change in value")} wide>
          <select value={f.change} onChange={(e) => set({ change: e.target.value as Change })}>
            <option value="manual">{t("No change")}</option><option value="linear">{t("Straight-line depreciation")}</option><option value="yearly">{t("Annual change in %")}</option>
            {item?.valuation === "none" && <option value="none">{t("Do not display a value")}</option>}
          </select>
        </Field>
        {f.change === "linear" && <>
          <Field label={t("Used for")}><input inputMode="decimal" value={f.life} onChange={(e) => set({ life: e.target.value })} placeholder="8" /></Field>
          <Field label={t("Counted in")}><select value={f.unit} onChange={(e) => set({ unit: e.target.value })}><option value="years">{t("Years")}</option><option value="months">{t("Months")}</option></select></Field>
          <Field label={t("Residual value")}><input inputMode="decimal" value={f.end} onChange={(e) => set({ end: e.target.value })} placeholder="0,00" /></Field>
        </>}
        {f.change === "yearly" && <Field label={t("% per year; use a minus sign for a decrease")}><input value={f.percent} onChange={(e) => set({ percent: e.target.value })} placeholder={t("3 or -15")} /></Field>}
      </div>
      <details open={!!item?.currentValueMinor || undefined}>
        <summary className="muted">{t("More")}</summary>
        <div className="fields" style={{ marginTop: 10 }}>
          <Field label={t("Value, if known")}><input inputMode="decimal" value={f.worth} onChange={(e) => set({ worth: e.target.value })} placeholder={t("Appraisal")} /></Field>
          {f.worth.trim() && <Field label={t("Valuation date")}><input type="date" max={today()} value={f.worthOn} onChange={(e) => set({ worthOn: e.target.value })} /></Field>}
          <Field label={t("Category")}><input value={f.category} onChange={(e) => set({ category: e.target.value })} placeholder={t("property")} /></Field>
          <Field label={t("Inside")}><Choose value={f.parentId} onChange={(e) => set({ parentId: e.target.value })}><option value="">—</option>{items.filter((i) => i.id !== item?.id).map((i) => <option key={i.id} value={i.id}>{i.name}</option>)}</Choose></Field>
          <Field label={t("Currency")}><CurrencySelect value={f.currency} onChange={(currency) => set({ currency })} /></Field>
          <ShareSelect value={community} onChange={setCommunity} record={item} />
        </div>
      </details>
    </PanelForm>
  );
}
