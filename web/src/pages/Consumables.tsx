import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Batch, type Location, type Product } from "../api";
import { ContactInput } from "../ContactInput";
import { amountProblem, date, money, parseMoney, parseQuantity } from "../format";
import { Empty, ErrorText, Field, Loading, Section, useAction } from "../ui";

const stockKeys = [["stock"], ["expiring"], ["products"], ["shopping"]];

export function Consumables() {
  const [location, setLocation] = useState("");
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const expiring = useQuery({ queryKey: ["expiring"], queryFn: () => api.get<Batch[]>("/api/stock/expiring?days=3") });
  const stock = useQuery({
    queryKey: ["stock", location],
    queryFn: () => api.get<Batch[]>(`/api/stock${location ? `?locationId=${location}` : ""}`),
  });
  const waste = useQuery({ queryKey: ["waste"], queryFn: () => api.get<{ totalMinor: number; leftOut: string[] }>("/api/reports/waste") });

  return (
    <main className="page">
      <div className="row" style={{ justifyContent: "space-between" }}>
        <h1>Consumables</h1>
        <span className="muted">Thrown away this month: <b className={waste.data?.totalMinor ? "neg" : undefined}>{money(waste.data?.totalMinor ?? 0)}</b>{!!waste.data?.leftOut.length && ` and something in ${waste.data.leftOut.join(", ")}, which has no exchange rate`}</span>
      </div>
      <Section title="Use soon">
        {expiring.data?.length ? <BatchList batches={expiring.data} urgent /> : <p className="muted">Nothing expires in the next 3 days.</p>}
      </Section>
      <div className="grid">
        <Section
          title="In stock"
          actions={
            <select value={location} onChange={(e) => setLocation(e.target.value)} aria-label="Location" style={{ width: "auto" }}>
              <option value="">All locations</option>
              {locations.data?.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select>
          }
        >
          {stock.isLoading ? <Loading /> : stock.data?.length ? <BatchList batches={stock.data} /> : <Empty>Nothing in stock. Add stock below, or scan a receipt.</Empty>}
        </Section>
        <AddStock locations={locations.data ?? []} />
      </div>
    </main>
  );
}

function BatchList({ batches, urgent }: { batches: Batch[]; urgent?: boolean }) {
  const use = useAction((b: { id: string; qty?: number }) => api.post(`/api/stock/${b.id}/use`, { qty: b.qty ?? null }), stockKeys);
  const bin = useAction((id: string) => api.post(`/api/stock/${id}/discard`, { reason: "expired" }), [...stockKeys, ["waste"]]);
  const open = useAction((id: string) => api.post(`/api/stock/${id}/open`, {}), stockKeys);
  return (
    <div className="list">
      {batches.map((b) => (
        <div key={b.id}>
          <span>
            <b>{b.productName}</b> <span className="muted">{b.qtyLeft} {b.unit}</span><br />
            <span className={urgent || (b.daysLeft !== null && b.daysLeft <= 1) ? "neg small" : "muted small"}>
              {b.bestBefore ? (b.daysLeft !== null && b.daysLeft < 0 ? `Expired ${-b.daysLeft} ${b.daysLeft === -1 ? "day" : "days"} ago` : b.daysLeft === 0 ? "Today" : b.daysLeft === 1 ? "Tomorrow" : `Best before ${date(b.bestBefore)}`) : "No date"}
              {b.location ? ` · ${b.location}` : ""}{b.openedOn ? " · opened" : ""}
            </span>
          </span>
          <span className="row">
            {!b.openedOn && <button className="small" onClick={() => open.mutate(b.id)}>Open</button>}
            <button className="small primary" onClick={() => use.mutate({ id: b.id })}>Used</button>
            <button className="small danger" onClick={() => bin.mutate(b.id)}>Bin</button>
          </span>
        </div>
      ))}
      <ErrorText error={use.error ?? bin.error ?? open.error} />
    </div>
  );
}

function AddStock({ locations }: { locations: Location[] }) {
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const [productId, setProductId] = useState("");
  const [qty, setQty] = useState("1");
  const [price, setPrice] = useState("");
  const [best, setBest] = useState("");
  const [loc, setLoc] = useState("");
  const [store, setStore] = useState("");
  const [wrong, setWrong] = useState("");
  const add = useAction((b: object) => api.post("/api/stock", b), stockKeys);
  const tracked = products.data?.filter((p) => p.trackMode === "stock") ?? [];
  return (
    <Section title="Add stock" actions={<Link to="/settings/lists?list=items">Edit items</Link>}>
      {tracked.length === 0 ? <Empty>Nothing is counted at home yet. <Link to="/settings/lists?list=items">Add an item</Link> with “Count at home”.</Empty> : (
        <form
          className="fields"
          onSubmit={(e) => {
            e.preventDefault();
            const [amount, totalMinor] = [parseQuantity(qty), price.trim() ? parseMoney(price) : null];
            if (amount === null) return setWrong("Enter a quantity above zero");
            if (price.trim() && (totalMinor === null || totalMinor < 0)) return setWrong(amountProblem(price));
            setWrong("");
            add.mutate(
              { productId, qty: amount, totalMinor, bestBefore: best || null, locationId: loc || null, store: store || null },
              { onSuccess: () => { setPrice(""); setBest(""); } },
            );
          }}
        >
          <Field label="Item" wide>
            <select value={productId} onChange={(e) => setProductId(e.target.value)} required>
              <option value="">Choose…</option>
              {tracked.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
            </select>
          </Field>
          <Field label="Quantity"><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} /></Field>
          <Field label="Paid"><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} /></Field>
          <Field label="Best before"><input type="date" value={best} onChange={(e) => setBest(e.target.value)} /></Field>
          <Field label="Location">
            <select value={loc} onChange={(e) => setLoc(e.target.value)}>
              <option value="">Default</option>
              {locations.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select>
          </Field>
          <Field label="Merchant"><ContactInput value={store} onChange={setStore} /></Field>
          <button className="primary" disabled={add.isPending}>Add</button>
        </form>
      )}
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={add.error} />
    </Section>
  );
}
