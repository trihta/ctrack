import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Batch, type Location, type Product } from "../api";
import { ContactInput } from "../ContactInput";
import { amountProblem, date, money, parseMoney, parseQuantity } from "../format";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelCard, PanelForm, Split } from "../panel";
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

  const [adding, setAdding] = useState(false);
  const close = () => setAdding(false);
  const io = useImportExport()({ list: "stock", ids: (stock.data ?? []).map((b) => b.id) });
  return (
    <main className="page">
      <PageHead title="Consumables">{io.button}<NewButton onClick={() => setAdding(true)}>Add stock</NewButton></PageHead>
      <Split {...io.split({ id: "new", onClose: close, panel: adding && <AddStock locations={locations.data ?? []} onClose={close} /> })}>
        <p className="muted">Thrown away this month: <b className={waste.data?.totalMinor ? "neg" : undefined}>{money(waste.data?.totalMinor ?? 0)}</b>{!!waste.data?.leftOut.length && ` and something in ${waste.data.leftOut.join(", ")}, which has no exchange rate`}</p>
        <Section title="Use soon">
          {expiring.data?.length ? <Batches batches={expiring.data} urgent of="what to use soon" /> : <p className="muted">Nothing expires in the next 3 days.</p>}
        </Section>
        <Section
          title="In stock"
          actions={
            <select value={location} onChange={(e) => setLocation(e.target.value)} aria-label="Location" style={{ width: "auto" }}>
              <option value="">All locations</option>
              {locations.data?.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select>
          }
        >
          {stock.isLoading ? <Loading /> : stock.data?.length ? <Batches batches={stock.data} reset={location} of="stock" /> : <Empty>{location ? "Nothing in stock there." : "Nothing in stock yet. Add stock, or scan a receipt."}</Empty>}
          <ErrorText error={stock.error} />
        </Section>
      </Split>
    </main>
  );
}

function until(b: Batch): string {
  if (!b.bestBefore) return "No date";
  if (b.daysLeft !== null && b.daysLeft < 0) return `Expired ${-b.daysLeft} ${b.daysLeft === -1 ? "day" : "days"} ago`;
  return b.daysLeft === 0 ? "Today" : b.daysLeft === 1 ? "Tomorrow" : date(b.bestBefore);
}

function Batches({ batches, urgent, reset, of }: { batches: Batch[]; urgent?: boolean; reset?: string; of: string }) {
  const use = useAction((b: { id: string; qty?: number }) => api.post(`/api/stock/${b.id}/use`, { qty: b.qty ?? null }), stockKeys);
  const bin = useAction((id: string) => api.post(`/api/stock/${id}/discard`, { reason: "expired" }), [...stockKeys, ["waste"]]);
  const open = useAction((id: string) => api.post(`/api/stock/${id}/open`, {}), stockKeys);
  const { shown, pages } = usePages(batches, reset);
  return (
    <>
      <div className="scroll">
        <table>
          <thead><tr><th>Item</th><th className="num hide-sm">Quantity</th><th className="hide-sm">Best before</th><th className="hide-sm">Location</th><th aria-label="Actions" /></tr></thead>
          <tbody>
            {shown.map((b) => {
              const tone = urgent || (b.daysLeft !== null && b.daysLeft <= 1) ? "neg" : "muted";
              return (
                <tr key={b.id}>
                  <td><b>{b.productName}</b>{b.openedOn && <span className="chip">opened</span>}
                    <div className="show-sm small muted">{b.qtyLeft} {b.unit}{b.location && ` · ${b.location}`}<br /><span className={tone}>{until(b)}</span></div></td>
                  <td className="num hide-sm">{b.qtyLeft} {b.unit}</td>
                  <td className={`hide-sm nowrap ${tone}`}>{until(b)}</td>
                  <td className="hide-sm muted">{b.location ?? "—"}</td>
                  <td className="right actions inline">
                    <button type="button" className="small primary" onClick={() => use.mutate({ id: b.id })}>Used</button>
                    {!b.openedOn && <button type="button" className="small" onClick={() => open.mutate(b.id)}>Open</button>}
                    <button type="button" className="small danger" onClick={() => bin.mutate(b.id)}>Bin</button>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
      <Pager pages={pages} of={of} />
      <ErrorText error={use.error ?? bin.error ?? open.error} />
    </>
  );
}

function AddStock({ locations, onClose }: { locations: Location[]; onClose: () => void }) {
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
  const editItems = <p className="small"><Link to="/settings/lists?list=items">Edit items</Link></p>;
  if (products.isSuccess && tracked.length === 0) return (
    <PanelCard title="Add stock" label="Add stock" onClose={onClose}>
      <Empty>Nothing is counted at home yet. <Link to="/settings/lists?list=items">Add an item</Link> with “Count at home”.</Empty>
    </PanelCard>
  );
  return (
    <PanelForm title="Add stock" submit="Add" onClose={onClose} pending={add.isPending} wrong={wrong} error={add.error} after={editItems} onSubmit={() => {
      const [amount, totalMinor] = [parseQuantity(qty), price.trim() ? parseMoney(price) : null];
      if (amount === null) return setWrong("Enter a quantity above zero");
      if (price.trim() && (totalMinor === null || totalMinor < 0)) return setWrong(amountProblem(price));
      setWrong("");
      add.mutate({ productId, qty: amount, totalMinor, bestBefore: best || null, locationId: loc || null, store: store || null }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label="Item" wide>
          <select value={productId} onChange={(e) => setProductId(e.target.value)} required>
            <option value="">Choose…</option>
            {tracked.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
          </select>
        </Field>
        <Field label="Quantity"><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} /></Field>
        <Field label="Paid"><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder="0,00" /></Field>
        <Field label="Best before"><input type="date" value={best} onChange={(e) => setBest(e.target.value)} /></Field>
        <Field label="Location">
          <select value={loc} onChange={(e) => setLoc(e.target.value)}>
            <option value="">Default</option>
            {locations.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
          </select>
        </Field>
        <Field label="Merchant" wide><ContactInput value={store} onChange={setStore} /></Field>
      </div>
    </PanelForm>
  );
}
