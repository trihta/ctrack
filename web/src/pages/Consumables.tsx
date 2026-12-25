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
import { t, tx } from "../t";
import { word } from "../words";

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
      <PageHead title={t("Consumables")}>{io.button}<NewButton onClick={() => setAdding(true)}>{t("Add stock")}</NewButton></PageHead>
      <Split {...io.split({ id: "new", onClose: close, panel: adding && <AddStock locations={locations.data ?? []} onClose={close} /> })}>
        <p className="muted">{tx("Wasted this month: {0}{1}", <b className={waste.data?.totalMinor ? "neg" : undefined}>{money(waste.data?.totalMinor ?? 0)}</b>, !!waste.data?.leftOut.length && t(" and amounts in {0}, for which no exchange rate is available", waste.data.leftOut.join(", ")))}</p>
        <Section title={t("Expiring soon")}>
          {expiring.data?.length ? <Batches batches={expiring.data} urgent of={t("items expiring soon")} /> : <p className="muted">{t("No items expire within the next 3 days.")}</p>}
        </Section>
        <Section
          title={t("In stock")}
          actions={
            <select value={location} onChange={(e) => setLocation(e.target.value)} aria-label={t("Location")} style={{ width: "auto" }}>
              <option value="">{t("All locations")}</option>
              {locations.data?.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select>
          }
        >
          {stock.isLoading ? <Loading /> : stock.data?.length ? <Batches batches={stock.data} reset={location} of="stock" /> : <Empty>{location ? t("No stock at this location.") : t("No stock recorded. Add stock or scan a receipt.")}</Empty>}
          <ErrorText error={stock.error} />
        </Section>
      </Split>
    </main>
  );
}

function until(b: Batch): string {
  if (!b.bestBefore) return t("No date");
  if (b.daysLeft !== null && b.daysLeft < 0) return b.daysLeft === -1 ? t("Expired 1 day ago") : t("Expired {0} days ago", -b.daysLeft);
  return b.daysLeft === 0 ? t("Today") : b.daysLeft === 1 ? t("Tomorrow") : date(b.bestBefore);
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
          <thead><tr><th>{t("Item")}</th><th className="num hide-sm">{t("Quantity")}</th><th className="hide-sm">{t("Best before")}</th><th className="hide-sm">{t("Location")}</th><th aria-label={t("Actions")} /></tr></thead>
          <tbody>
            {shown.map((b) => {
              const tone = urgent || (b.daysLeft !== null && b.daysLeft <= 1) ? "neg" : "muted";
              return (
                <tr key={b.id}>
                  <td><b>{b.productName}</b>{b.openedOn && <span className="chip">{t("opened")}</span>}
                    <div className="show-sm small muted">{b.qtyLeft} {word(b.unit)}{b.location && ` · ${b.location}`}<br /><span className={tone}>{until(b)}</span></div></td>
                  <td className="num hide-sm">{b.qtyLeft} {word(b.unit)}</td>
                  <td className={`hide-sm nowrap ${tone}`}>{until(b)}</td>
                  <td className="hide-sm muted">{b.location ?? "—"}</td>
                  <td className="right actions inline">
                    <button type="button" className="small primary" onClick={() => use.mutate({ id: b.id })}>{t("Used")}</button>
                    {!b.openedOn && <button type="button" className="small" onClick={() => open.mutate(b.id)}>{t("Open")}</button>}
                    <button type="button" className="small danger" onClick={() => bin.mutate(b.id)}>{t("Bin#throw away")}</button>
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
  const editItems = <p className="small"><Link to="/settings/lists?list=items">{t("Edit items")}</Link></p>;
  if (products.isSuccess && tracked.length === 0) return (
    <PanelCard title={t("Add stock")} label={t("Add stock")} onClose={onClose}>
      <Empty>{tx("No consumables are tracked yet. {0} with “Track stock”.", <Link to="/settings/lists?list=items">{t("Add an item")}</Link>)}</Empty>
    </PanelCard>
  );
  return (
    <PanelForm title={t("Add stock")} submit={t("Add")} onClose={onClose} pending={add.isPending} wrong={wrong} error={add.error} after={editItems} onSubmit={() => {
      const [amount, totalMinor] = [parseQuantity(qty), price.trim() ? parseMoney(price) : null];
      if (amount === null) return setWrong(t("Enter a quantity greater than zero"));
      if (price.trim() && (totalMinor === null || totalMinor < 0)) return setWrong(amountProblem(price));
      setWrong("");
      add.mutate({ productId, qty: amount, totalMinor, bestBefore: best || null, locationId: loc || null, store: store || null }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("Item")} wide>
          <select value={productId} onChange={(e) => setProductId(e.target.value)} required>
            <option value="">{t("Select…")}</option>
            {tracked.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
          </select>
        </Field>
        <Field label={t("Quantity")}><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} /></Field>
        <Field label={t("Paid")}><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder="0,00" /></Field>
        <Field label={t("Best before")}><input type="date" value={best} onChange={(e) => setBest(e.target.value)} /></Field>
        <Field label={t("Location")}>
          <select value={loc} onChange={(e) => setLoc(e.target.value)}>
            <option value="">{t("Default")}</option>
            {locations.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
          </select>
        </Field>
        <Field label={t("Merchant")} wide><ContactInput value={store} onChange={setStore} /></Field>
      </div>
    </PanelForm>
  );
}
