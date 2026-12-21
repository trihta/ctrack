import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Batch, type Location, type Product } from "../api";
import { date, money, parseMoney } from "../format";
import { Empty, ErrorText, Field, Loading, Section, ShareSelect, useAction } from "../ui";

const stockKeys = [["stock"], ["expiring"], ["products"], ["shopping"]];

export function Pantry() {
  const [location, setLocation] = useState("");
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const expiring = useQuery({ queryKey: ["expiring"], queryFn: () => api.get<Batch[]>("/api/stock/expiring?days=3") });
  const stock = useQuery({
    queryKey: ["stock", location],
    queryFn: () => api.get<Batch[]>(`/api/stock${location ? `?locationId=${location}` : ""}`),
  });
  const waste = useQuery({ queryKey: ["waste"], queryFn: () => api.get<{ totalMinor: number }>("/api/reports/waste") });

  return (
    <main className="page">
      <div className="row" style={{ justifyContent: "space-between" }}>
        <h1>Pantry</h1>
        <span className="muted">Thrown away this month: <b className="neg">{money(waste.data?.totalMinor ?? 0)}</b></span>
      </div>
      <Section title="Use soon">
        {expiring.data?.length ? <BatchList batches={expiring.data} urgent /> : <p className="muted">Nothing expires in the next 3 days.</p>}
      </Section>
      <div className="grid">
        <Section
          title="In stock"
          actions={
            <select value={location} onChange={(e) => setLocation(e.target.value)} aria-label="Location" style={{ width: "auto" }}>
              <option value="">All places</option>
              {locations.data?.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select>
          }
        >
          {stock.isLoading ? <Loading /> : stock.data?.length ? <BatchList batches={stock.data} /> : <Empty>Nothing in stock. Add stock below, or scan a receipt.</Empty>}
        </Section>
        <div className="stack" style={{ gap: 28 }}>
          <AddStock locations={locations.data ?? []} />
          <Products locations={locations.data ?? []} />
        </div>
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
              {b.bestBefore ? (b.daysLeft !== null && b.daysLeft <= 0 ? "Today" : b.daysLeft === 1 ? "Tomorrow" : `Best before ${date(b.bestBefore)}`) : "No date"}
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
  const add = useAction((b: object) => api.post("/api/stock", b), stockKeys);
  const tracked = products.data?.filter((p) => p.trackMode === "stock") ?? [];
  return (
    <Section title="Add stock">
      {tracked.length === 0 ? <p className="muted">Add a product with “count at home” first.</p> : (
        <form
          className="fields"
          onSubmit={(e) => {
            e.preventDefault();
            add.mutate(
              { productId, qty: parseFloat(qty.replace(",", ".")), totalMinor: parseMoney(price), bestBefore: best || null, locationId: loc || null, store: store || null },
              { onSuccess: () => { setPrice(""); setBest(""); } },
            );
          }}
        >
          <Field label="Product" wide>
            <select value={productId} onChange={(e) => setProductId(e.target.value)} required>
              <option value="">Choose…</option>
              {tracked.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
            </select>
          </Field>
          <Field label="Quantity"><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} /></Field>
          <Field label="Paid"><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} /></Field>
          <Field label="Best before"><input type="date" value={best} onChange={(e) => setBest(e.target.value)} /></Field>
          <Field label="Where">
            <select value={loc} onChange={(e) => setLoc(e.target.value)}>
              <option value="">Default</option>
              {locations.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select>
          </Field>
          <Field label="Store"><input value={store} onChange={(e) => setStore(e.target.value)} /></Field>
          <button className="primary" disabled={add.isPending}>Add</button>
        </form>
      )}
      <ErrorText error={add.error} />
    </Section>
  );
}

function Products({ locations }: { locations: Location[] }) {
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const [name, setName] = useState("");
  const [unit, setUnit] = useState("pcs");
  const [mode, setMode] = useState("stock");
  const [min, setMin] = useState("");
  const [keeps, setKeeps] = useState("");
  const [food, setFood] = useState(true);
  const [loc, setLoc] = useState("");
  const [community, setCommunity] = useState("");
  const [placeName, setPlaceName] = useState("");
  const [placeKind, setPlaceKind] = useState("fridge");
  const create = useAction((b: object) => api.post("/api/products", b), [["products"]]);
  const addPlace = useAction((b: object) => api.post("/api/locations", b), [["locations"]]);
  return (
    <Section title="Products">
      <form
        className="fields"
        onSubmit={(e) => {
          e.preventDefault();
          create.mutate(
            {
              name, unit, trackMode: mode, isFood: food, minQty: min ? parseFloat(min.replace(",", ".")) : null,
              keepsOpenedDays: keeps ? parseInt(keeps, 10) : null, defaultLocationId: loc || null, communityId: community || null,
            },
            { onSuccess: () => { setName(""); setMin(""); setKeeps(""); } },
          );
        }}
      >
        <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Milk 3.5%, 1 l" /></Field>
        <Field label="Unit"><select value={unit} onChange={(e) => setUnit(e.target.value)}>{["pcs", "g", "kg", "ml", "l"].map((u) => <option key={u}>{u}</option>)}</select></Field>
        <Field label="Track">
          <select value={mode} onChange={(e) => setMode(e.target.value)}>
            <option value="stock">Count at home</option><option value="spending">Prices only</option>
          </select>
        </Field>
        <Field label="Minimum"><input inputMode="decimal" value={min} onChange={(e) => setMin(e.target.value)} placeholder="adds to list" /></Field>
        <Field label="Keeps once opened (days)"><input inputMode="numeric" value={keeps} onChange={(e) => setKeeps(e.target.value)} /></Field>
        <Field label="Usually in">
          <select value={loc} onChange={(e) => setLoc(e.target.value)}>
            <option value="">—</option>
            {locations.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
          </select>
        </Field>
        <ShareSelect value={community} onChange={setCommunity} />
        <label className="check"><input type="checkbox" checked={food} onChange={(e) => setFood(e.target.checked)} /> Food</label>
        <button className="primary" disabled={create.isPending}>Add product</button>
      </form>
      <ErrorText error={create.error} />
      {products.data?.length ? (
        <div className="list">
          {products.data.map((p) => (
            <div key={p.id}>
              <span>{p.name} <span className="muted">{p.trackMode === "stock" ? `${p.onHand} ${p.unit} at home` : "prices only"}</span></span>
              {p.low && <span className="chip red">Low</span>}
            </div>
          ))}
        </div>
      ) : null}
      <form className="fields" onSubmit={(e) => { e.preventDefault(); addPlace.mutate({ name: placeName, kind: placeKind, communityId: community || null }, { onSuccess: () => setPlaceName("") }); }}>
        <Field label="New place" wide><input value={placeName} onChange={(e) => setPlaceName(e.target.value)} required placeholder="Kitchen fridge" /></Field>
        <Field label="Kind">
          <select value={placeKind} onChange={(e) => setPlaceKind(e.target.value)}>{["fridge", "freezer", "pantry", "bathroom", "garage", "other"].map((k) => <option key={k}>{k}</option>)}</select>
        </Field>
        <button disabled={addPlace.isPending}>Add place</button>
      </form>
      <ErrorText error={addPlace.error} />
    </Section>
  );
}
