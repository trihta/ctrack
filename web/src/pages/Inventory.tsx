import { Attached } from "../documents";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Item, type ItemDetail } from "../api";
import { amountProblem, date, money, parseMoney, today } from "../format";
import { createIn, startHome } from "../home";
import { CurrencySelect } from "../CurrencySelect";
import { Empty, ErrorText, Field, GiveTo, Loading, Money, Section, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";

export function Inventory() {
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  const [selected, setSelected] = useState<string | null>(null);

  // Parents first, children indented under them.
  const ordered: { item: Item; depth: number }[] = [];
  const add = (parent: string | null, depth: number) =>
    items.data?.filter((i) => i.parentId === parent).forEach((i) => { ordered.push({ item: i, depth }); add(i.id, depth + 1); });
  add(null, 0);

  return (
    <main className="page">
      <h1>Assets</h1>
      <div className="grid">
        <Section title="Your assets">
          {items.isLoading ? <Loading /> : ordered.length ? (
            <div className="scroll">
              <table>
                <thead><tr><th>Item</th><th className="num">Value</th><th className="num">Per month</th></tr></thead>
                <tbody>
                  {ordered.map(({ item, depth }) => (
                    <tr key={item.id} className={`clickable${selected === item.id ? " selected" : ""}`} onClick={() => setSelected(item.id)}>
                      <td style={{ paddingLeft: 8 + depth * 18 }}>
                        {depth > 0 && "↳ "}<b>{item.name}</b> <span className="muted">{item.category}</span>
                        {item.status !== "active" && <span className="chip" style={{ marginLeft: 6 }}>{item.status}</span>}
                      </td>
                      <td className="num"><Money minor={item.valueMinor} currency={item.currency} /></td>
                      <td className="num">{item.monthlyCostMinor ? money(item.monthlyCostMinor, item.currency) : "—"}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          ) : <Empty>No assets yet. Add your apartment, car or appliances, then attach costs to them.</Empty>}
          <NewItem items={items.data ?? []} />
        </Section>
        {selected ? <ItemPanel id={selected} /> : <Section title="Details"><p className="muted">Choose an item to see its costs.</p></Section>}
      </div>
    </main>
  );
}

function NewItem({ items }: { items: Item[] }) {
  const [name, setName] = useState("");
  const [category, setCategory] = useState("");
  const [parentId, setParentId] = useState("");
  const [purchasedOn, setPurchasedOn] = useState(today());
  const [price, setPrice] = useState("");
  const [life, setLife] = useState("");
  const [wrong, setWrong] = useState("");
  const defaults = useDefaults();
  const [currency, setCurrency] = useState(defaults.defaultCurrency);
  const [community, setCommunity] = useState(defaults.defaultCommunityId ?? "");
  const create = useAction((b: object) => createIn("item", "/api/items", b, community), [["items"], ["networth"]]);
  return (
    <details className="card">
      <summary><b>Add an item</b></summary>
      <form
        className="fields"
        onSubmit={(e) => {
          e.preventDefault();
          const months = parseInt(life, 10);
          const purchaseMinor = price.trim() ? parseMoney(price) : null;
          if (price.trim() && (purchaseMinor === null || purchaseMinor < 0)) return setWrong(amountProblem(price));
          if (months > 0 && purchaseMinor === null) return setWrong("A value that drops evenly needs the price");
          setWrong("");
          create.mutate(
            {
              name, category, parentId: parentId || null, purchasedOn, purchaseMinor, currency,
              valuation: months > 0 ? "linear" : "manual", usefulLifeMonths: months > 0 ? months : null,
            },
            { onSuccess: () => { setName(""); setPrice(""); setLife(""); } },
          );
        }}
      >
        <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Apartment, Fridge…" /></Field>
        <Field label="Category"><input value={category} onChange={(e) => setCategory(e.target.value)} placeholder="property" /></Field>
        <Field label="Inside">
          <select value={parentId} onChange={(e) => setParentId(e.target.value)}>
            <option value="">—</option>
            {items.map((i) => <option key={i.id} value={i.id}>{i.name}</option>)}
          </select>
        </Field>
        <Field label="Bought on"><input type="date" value={purchasedOn} onChange={(e) => setPurchasedOn(e.target.value)} /></Field>
        <Field label="Price"><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} /></Field>
        <Field label="Currency"><CurrencySelect value={currency} onChange={setCurrency} /></Field>
        <Field label="Lifetime (months)"><input inputMode="numeric" value={life} onChange={(e) => setLife(e.target.value)} placeholder="value drops evenly" /></Field>
        <ShareSelect value={community} onChange={setCommunity} />
        <button className="primary" disabled={create.isPending}>Add</button>
      </form>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={create.error} />
    </details>
  );
}

function ItemPanel({ id }: { id: string }) {
  const detail = useQuery({ queryKey: ["item", id], queryFn: () => api.get<ItemDetail>(`/api/items/${id}`) });
  const [name, setName] = useState("");
  const [unit, setUnit] = useState("month");
  const [count, setCount] = useState("1");
  const [due, setDue] = useState(today());
  const [expected, setExpected] = useState("");
  const [wrong, setWrong] = useState("");
  const purchase = useAction(({ item, entryId }: { item: string; entryId: string | null }) => api.put(`/api/items/${item}/purchase-entry`, { entryId }), [["item"], ["items"]]);
  const addRecurring = useAction((b: object) => createIn("planned", "/api/recurring", b, startHome(detail.data?.item, null)), [["item", id], ["planned"]]);
  const done = useAction((r: { id: string; nextDue: string }) => api.post(`/api/recurring/${r.id}/done`, { dueOn: r.nextDue }), [["item", id], ["planned"]]);
  const home = useHomeName();

  if (detail.isLoading || !detail.data) return <Section title="Details"><Loading /></Section>;
  const { item, costs, attachedCosts, recurring, children } = detail.data;
  const show = (minor: number) => money(minor, item.currency);
  return (
    <Section title={item.name}>
      <div className="metrics">
        <div><span className="muted small">Value</span><div className="num"><Money minor={costs.valueMinor} currency={item.currency} /></div></div>
        <div><span className="muted small">Per month (12 m)</span><div className="num">{show(costs.monthlyMinor)}</div></div>
        <div><span className="muted small">Total cost of owning</span><div className="num">{show(costs.totalCostMinor)}</div></div>
        <div><span className="muted small">Bought</span><div className="num">{date(item.purchasedOn)}</div></div>
      </div>
      {costs.leftOut.length > 0 && <p className="warn">Without what was paid in {costs.leftOut.join(", ")}: there is no exchange rate for it.</p>}
      {costs.oldRates.length > 0 && <p className="muted small">{costs.oldRates.join(", ")} is converted at an old rate, because no newer one is published.</p>}
      <p className="muted">Belongs to: {home(item)}</p>
      <GiveTo kind="item" id={id} record={item} invalidate={[["item", id], ["items"]]} />
      {children.length > 0 && <p className="muted">Inside: {children.map((c) => c.name).join(", ")}</p>}
      <Attached kind="item" id={id} community={item.communityId} />
      <h3>Attached costs</h3>
      {attachedCosts.length ? (
        <div className="list">
          {attachedCosts.map((c) => (
            <div key={c.entryId + c.itemId}><span>{c.payee ?? "—"} <span className="muted">{date(c.occurredOn)} · {c.category ?? ""}{c.item !== item.name ? ` · ${c.item}` : ""}{c.isPurchase ? " · the purchase, counted with the price" : c.isSale ? " · the sale, counted once" : c.occurredOn > today() ? " · dated ahead, not counted yet" : ""}</span></span>
              <span className="row">
                {c.canBePurchase && <button type="button" className="small" disabled={purchase.isPending} onClick={() => purchase.mutate({ item: c.itemId, entryId: c.isPurchase ? null : c.entryId })}>{c.isPurchase ? "Not the purchase" : "This is the purchase"}</button>}
                <span className={`num${c.isPurchase || c.isSale ? " muted" : ""}`}>{money(c.amountMinor, c.currency)}</span>
              </span></div>
          ))}
        </div>
      ) : <p className="muted">No costs attached yet. Give a contact this item as its default (e.g. your electricity company) and its bills attach themselves.</p>}
      <h3>Recurring</h3>
      {recurring.map((r) => (
        <div className="row" key={r.id} style={{ justifyContent: "space-between" }}>
          <span>{r.name} <span className="muted">every {r.intervalCount > 1 ? `${r.intervalCount} ` : ""}{r.intervalUnit}{r.intervalCount > 1 ? "s" : ""} · next {date(r.nextDue)}</span></span>
          <span className="row">{r.expectedMinor ? money(r.expectedMinor, r.currency) : ""}<button className="small" disabled={done.isPending} onClick={() => done.mutate(r)}>Done</button></span>
        </div>
      ))}
      <form
        className="fields"
        onSubmit={(e) => {
          e.preventDefault();
          const expectedMinor = expected.trim() ? parseMoney(expected) : null;
          if (expected.trim() && (expectedMinor === null || expectedMinor < 0)) return setWrong(amountProblem(expected));
          setWrong("");
          addRecurring.mutate(
            { name, intervalUnit: unit, intervalCount: parseInt(count, 10) || 1, nextDue: due, expectedMinor, itemId: id },
            { onSuccess: () => { setName(""); setExpected(""); } },
          );
        }}
      >
        <Field label="Recurring cost" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Insurance" /></Field>
        <Field label="Every"><input inputMode="numeric" value={count} onChange={(e) => setCount(e.target.value)} /></Field>
        <Field label="Unit"><select value={unit} onChange={(e) => setUnit(e.target.value)}><option>day</option><option>week</option><option>month</option><option>year</option></select></Field>
        <Field label="Next due"><input type="date" value={due} onChange={(e) => setDue(e.target.value)} /></Field>
        <Field label={`Expected (${item.currency})`}><input inputMode="decimal" value={expected} onChange={(e) => setExpected(e.target.value)} /></Field>
        <button disabled={addRecurring.isPending}>Add</button>
      </form>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={addRecurring.error ?? done.error ?? purchase.error} />
    </Section>
  );
}
