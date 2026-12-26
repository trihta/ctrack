import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Batch, type Location, type Product, type ShoppingItem } from "../api";
import { Choose, plain } from "../Choose";
import { createIn } from "../home";
import { ContactInput } from "../ContactInput";
import { amountProblem, date, decimal, money, parseMoney, parseQuantity } from "../format";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelCard, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, useAction } from "../ui";
import { t, tx } from "../t";
import { word } from "../words";

const stockKeys = [["stock"], ["products"], ["shopping"], ["calendar"]];
const soon = 3; // days

/** One item, whatever packages there are of it, and also when there is none left. */
interface Held { product: Product; batches: Batch[]; first: Batch | null; expiring: boolean; listed: boolean }

export function Consumables() {
  const [location, setLocation] = useState("");
  const [search, setSearch] = useState("");
  const [show, setShow] = useState("");
  const [open, setOpen] = useState<string | null>(null); // "new" or an item
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const stock = useQuery({ queryKey: ["stock"], queryFn: () => api.get<Batch[]>("/api/stock") });
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const lines = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });
  const waste = useQuery({ queryKey: ["waste"], queryFn: () => api.get<{ totalMinor: number; leftOut: string[] }>("/api/reports/waste") });
  const list = useToList();

  const place = locations.data?.find((l) => l.id === location)?.name;
  const held = (products.data ?? []).filter((p) => p.trackMode === "stock").map((product): Held => {
    const batches = (stock.data ?? []).filter((b) => b.productId === product.id);
    const dated = batches.filter((b) => b.daysLeft !== null).sort((x, y) => x.daysLeft! - y.daysLeft!);
    return { product, batches, first: dated[0] ?? null, expiring: dated.length > 0 && dated[0].daysLeft! <= soon, listed: !!lines.data?.some((l) => l.productId === product.id && !l.done) };
  });
  const shown = held.filter((h) => plain(h.product.name).includes(plain(search.trim())) && (!place || h.batches.some((b) => b.location === place))
    && (!show || (show === "soon" ? h.expiring : show === "have" ? h.batches.length > 0 : h.product.low || !h.batches.length)))
    .sort((a, b) => Number(b.expiring) - Number(a.expiring) || a.product.name.localeCompare(b.product.name));
  const page = usePages(shown, [location, search, show].join("|"));
  const chosen = held.find((h) => h.product.id === open);
  const close = () => setOpen(null);
  const io = useImportExport()({ list: "stock", ids: shown.flatMap((h) => h.batches.map((b) => b.id)) });

  return (
    <main className="page">
      <PageHead title={t("Consumables")}>{io.button}<NewButton onClick={() => setOpen("new")}>{t("Add stock")}</NewButton></PageHead>
      <Split {...io.split({ id: open ?? "", onClose: close, panel: open === "new" ? <AddStock locations={locations.data ?? []} onClose={close} />
        : chosen && <ItemStock key={chosen.product.id} held={chosen} onClose={close} /> })}>
        <p className="muted">{tx("Wasted this month: {0}{1}", <b className={waste.data?.totalMinor ? "neg" : undefined}>{money(waste.data?.totalMinor ?? 0)}</b>, !!waste.data?.leftOut.length && t(" and amounts in {0}, for which no exchange rate is available", waste.data.leftOut.join(", ")))}</p>
        <div className="fields">
          <Field label={t("Search")}><input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder={t("Item")} /></Field>
          <Field label={t("Show")}><select value={show} onChange={(e) => setShow(e.target.value)}>
            <option value="">{t("All")}</option><option value="have">{t("In stock")}</option><option value="low">{t("Low or none left")}</option><option value="soon">{t("Expiring soon")}</option>
          </select></Field>
          {!!locations.data?.length && <Field label={t("Location")}><Choose value={location} onChange={(e) => setLocation(e.target.value)}>
            <option value="">{t("All locations")}</option>{locations.data.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
          </Choose></Field>}
        </div>
        {stock.isLoading || products.isLoading ? <Loading /> : page.shown.length ? (
          <div className="section">
            <div className="scroll">
              <table>
                <thead><tr><th>{t("Item")}</th><th className="num">{t("In stock")}</th><th className="hide-sm">{t("Best before")}</th><th className="hide-sm">{t("Location")}</th><th aria-label={t("Actions")} /></tr></thead>
                <tbody>
                  {page.shown.map(({ product: p, batches, first, expiring, listed }) => (
                    <tr key={p.id} className={open === p.id ? "selected" : undefined}>
                      <td><button type="button" className="linklike" onClick={() => setOpen(p.id)}><b>{p.name}</b></button>
                        {!batches.length ? <span className="chip red">{t("None left")}</span> : p.low && <span className="chip red">{t("Low stock")}</span>}
                        {listed && <span className="chip green">{t("On purchase list")}</span>}
                        {first && <div className={`show-sm small ${expiring ? "neg" : "muted"}`}>{until(first)}</div>}</td>
                      <td className="num nowrap">{decimal(p.onHand) || 0} {word(p.unit)}</td>
                      <td className={`hide-sm nowrap ${expiring ? "neg" : "muted"}`}>{first ? until(first) : "—"}</td>
                      <td className="hide-sm muted">{[...new Set(batches.map((b) => b.location).filter(Boolean))].join(", ") || "—"}</td>
                      <td className="right actions inline">
                        {batches.length > 0 && <button type="button" className="small" aria-label={t("Use {0}", p.name)} onClick={() => setOpen(p.id)}>{t("Use")}</button>}
                        {!listed && <button type="button" className="small" aria-label={t("Add {0} to the purchase list", p.name)} disabled={list.isPending} onClick={() => list.mutate(p)}>{t("Add to list")}</button>}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <Pager pages={page.pages} of="stock" />
          </div>
        ) : <Empty>{held.length ? t("No item matches these filters.") : tx("No consumables are tracked yet. {0} with “Track stock”.", <Link to="/settings/lists?list=items">{t("Add an item")}</Link>)}</Empty>}
        <ErrorText error={stock.error ?? products.error ?? list.error} />
      </Split>
    </main>
  );
}

/** On the General purchase list, with what is missing up to the minimum quantity. */
function useToList() {
  return useAction((p: Product) => createIn("shopping", "/api/shopping", { text: p.name, productId: p.id, qty: p.minQty && p.minQty > p.onHand ? p.minQty - p.onHand : null }, p.communityId ?? ""), [["shopping"]]);
}

function until(b: Batch): string {
  if (!b.bestBefore) return t("No date");
  if (b.daysLeft !== null && b.daysLeft < 0) return b.daysLeft === -1 ? t("Expired 1 day ago") : t("Expired {0} days ago", -b.daysLeft);
  return b.daysLeft === 0 ? t("Today") : b.daysLeft === 1 ? t("Tomorrow") : date(b.bestBefore);
}

/** How much was used or thrown away, and the packages there are. */
function ItemStock({ held: { product: p, batches, listed }, onClose }: { held: Held; onClose: () => void }) {
  const [gone, setGone] = useState(false); // thrown away rather than used
  // One of something that is counted; of what is weighed or measured only the person knows how much.
  const usual = p.unit === "pcs" ? decimal(Math.min(1, p.onHand)) : "";
  const [qty, setQty] = useState(usual);
  const [ticked, setTicked] = useState<boolean | null>(null);
  const [wrong, setWrong] = useState("");
  const use = useAction((b: object) => api.post(`/api/products/${p.id}/use`, b), [...stockKeys, ["waste"]]);
  const open = useAction((id: string) => api.post(`/api/stock/${id}/open`, {}), stockKeys);
  const list = useToList();
  const typed = parseQuantity(qty);
  const left = typed === null ? null : p.onHand - typed;
  const toList = ticked ?? (left !== null && left <= 0);
  const step = (by: number) => setQty(decimal(Math.min(p.onHand, Math.max(1, (typed ?? 0) + by))));

  const packages = batches.length > 0 && (
    <div className="stack">
      <h3>{t("Packages")}</h3>
      <div className="list">
        {batches.map((b) => (
          <div key={b.id}><span><b>{decimal(b.qtyLeft)} {word(b.unit)}</b>{b.openedOn && <span className="chip">{t("opened")}</span>}<span className="muted under">{[until(b), b.location, b.store].filter(Boolean).join(" · ")}</span></span>
            {!b.openedOn && <button type="button" className="small" disabled={open.isPending} onClick={() => open.mutate(b.id)}>{t("Mark as opened")}</button>}</div>
        ))}
      </div>
      <ErrorText error={open.error} />
    </div>
  );
  const listing = listed ? <p className="small">{tx("This item is on a {0}.", <Link to="/shopping">{t("purchase list")}</Link>)}</p>
    : <div className="row"><button type="button" className="small" disabled={list.isPending} onClick={() => list.mutate(p)}>{t("Add to purchase list")}</button><ErrorText error={list.error} /></div>;
  if (!batches.length) return <PanelCard title={p.name} label={p.name} onClose={onClose}><p className="muted">{t("None left.")}</p>{listing}</PanelCard>;
  return (
    <PanelForm title={p.name} submit={gone ? t("Throw away") : t("Use")} onClose={onClose} pending={use.isPending} wrong={wrong} error={use.error} after={<>{packages}{listing}</>} onSubmit={() => {
      if (typed === null) return setWrong(t("Enter a quantity greater than zero"));
      if (typed > p.onHand) return setWrong(t("Only {0} in stock.", `${decimal(p.onHand)} ${word(p.unit)}`));
      setWrong("");
      use.mutate({ qty: typed, discard: gone, toList: !listed && toList }, { onSuccess: onClose });
    }}>
      <div className="seg" role="group" aria-label={t("Reason")}>
        <button type="button" aria-pressed={!gone} onClick={() => setGone(false)}>{t("Used")}</button>
        <button type="button" aria-pressed={gone} onClick={() => setGone(true)}>{t("Thrown away")}</button>
      </div>
      <Field label={t("Quantity, {0}", word(p.unit))}>
        <Amount value={qty} onChange={setQty} step={step} all={() => setQty(decimal(p.onHand))} allText={t("All ({0})", decimal(p.onHand))} />
      </Field>
      <p className="muted small">{t("Opened packages and those that expire first are used first.")}</p>
      {!listed && <label className="check"><input type="checkbox" checked={toList} onChange={(e) => setTicked(e.target.checked)} /> {t("Add to purchase list")}</label>}
    </PanelForm>
  );
}

function Amount({ id, value, onChange, step, all, allText }: { id?: string; value: string; onChange: (v: string) => void; step: (by: number) => void; all: () => void; allText: string }) {
  return (
    <div className="amount">
      <button type="button" aria-label={t("Less")} onClick={() => step(-1)}>−</button>
      <input id={id} inputMode="decimal" value={value} onChange={(e) => onChange(e.target.value)} required />
      <button type="button" aria-label={t("More")} onClick={() => step(1)}>+</button>
      <button type="button" className="small" onClick={all}>{allText}</button>
    </div>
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
          <Choose value={productId} onChange={(e) => setProductId(e.target.value)} required>
            <option value="">{t("Select…")}</option>
            {tracked.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
          </Choose>
        </Field>
        <Field label={t("Quantity")}><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} /></Field>
        <Field label={t("Paid")}><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder="0,00" /></Field>
        <Field label={t("Best before")}><input type="date" value={best} onChange={(e) => setBest(e.target.value)} /></Field>
        <Field label={t("Location")}>
          <Choose value={loc} onChange={(e) => setLoc(e.target.value)}>
            <option value="">{t("Default")}</option>
            {locations.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
          </Choose>
        </Field>
        <Field label={t("Merchant")} wide><ContactInput value={store} onChange={setStore} /></Field>
      </div>
    </PanelForm>
  );
}
