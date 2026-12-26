import { useQuery } from "@tanstack/react-query";
import { useRef, useState } from "react";
import { Link, useSearchParams } from "react-router";
import { api, type Product, type ShoppingItem, type ShoppingList } from "../api";
import { Choose } from "../Choose";
import { FreeInput } from "../FreeInput";
import { word } from "../words";
import { decimal, money, parseQuantity } from "../format";
import { createIn, saveIn, startHome } from "../home";
import { Icon } from "../icons";
import { useSortable } from "../sortable";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useCommunities, useDefaults, useHomeName } from "../ui";
import { t, tx } from "../t";

const perBase: Record<string, string> = { g: "kg", kg: "kg", ml: "l", l: "l", pcs: t("piece") };
const keys = [["shopping"], ["projects"]];

/** Purchase lists: "General", which fills by itself with what runs low, and as many named ones as wanted. */
export function Shopping() {
  const items = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });
  const lists = useQuery({ queryKey: ["shopping", "lists"], queryFn: () => api.get<ShoppingList[]>("/api/shopping-lists") });
  const [params, setParams] = useSearchParams();
  const [form, setForm] = useState<"new" | "edit" | { line: string } | null>(null);
  const open = lists.data?.find((l) => l.id === params.get("list")) ?? null;
  const show = (id: string | null) => { setForm(null); setParams(id ? { list: id } : {}, { replace: true }); };
  const close = () => setForm(null);
  const line = form && typeof form === "object" ? items.data?.find((i) => i.id === form.line) : undefined;
  const left = (id: string | null) => items.data?.filter((i) => i.listId === id && !i.done).length ?? 0;

  const io = useImportExport()({ list: "shopping", ids: (items.data ?? []).filter((i) => i.listId === (open?.id ?? null)).map((i) => i.id) });

  if (items.isLoading || lists.isLoading) return <main className="page"><Loading /></main>;
  return (
    <main className="page">
      <PageHead title={t("Purchase lists")}>{io.button}<NewButton onClick={() => setForm("new")}>{t("New list")}</NewButton></PageHead>
      <Split {...io.split({ id: line ? line.id : form === "edit" ? `${open?.id}` : "new", onClose: close, panel:
        line ? <LineForm key={line.id} line={line} lists={lists.data ?? []} onClose={close} /> :
        form === "new" ? <ListForm list={null} onClose={close} onSaved={show} /> : form === "edit" && open && <ListForm key={open.id} list={open} onClose={close} onSaved={close} />
      })}>
        <ErrorText error={items.error ?? lists.error} />
        <div className="lists">
          <nav className="listnav" aria-label={t("Purchase lists")}>
            {[{ id: null, name: t("General") }, ...(lists.data ?? [])].map((l) => (
              <button key={l.id ?? "general"} type="button" aria-current={(open?.id ?? null) === l.id ? "true" : undefined} onClick={() => show(l.id)}>
                <span>{l.name}</span><span className="chip">{left(l.id)}</span>
              </button>
            ))}
          </nav>
          <div className="open">
            <Lines key={open?.id ?? "general"} list={open} lists={lists.data ?? []} items={(items.data ?? []).filter((i) => i.listId === (open?.id ?? null))} onEdit={() => setForm("edit")} onLine={(id) => setForm({ line: id })} onDeleted={() => show(null)} />
          </div>
        </div>
      <p className="muted small">{tx("Consumables below their minimum quantity are added to General automatically. Ticked lines are removed after one week. After shopping, {0} to tick off known items and add them to your consumables.", <Link to="/receipts">{t("scan the receipt")}</Link>)}</p>
      </Split>
    </main>
  );
}

function ListForm({ list, onClose, onSaved }: { list: ShoppingList | null; onClose: () => void; onSaved: (id: string) => void }) {
  const [name, setName] = useState(list?.name ?? "");
  const [community, setCommunity] = useState(startHome(list, useDefaults().defaultCommunityId));
  const save = useAction((b: object) => (list ? saveIn("shopping-list", `/api/shopping-lists/${list.id}`, list.id, b, community, list) : createIn("shopping-list", "/api/shopping-lists", b, community)), keys);
  return (
    <PanelForm title={list ? t("Edit list") : t("New list")} onClose={onClose} pending={save.isPending} error={save.error} onSubmit={() => save.mutate({ name }, { onSuccess: (id) => onSaved(id) })}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus placeholder={t("Weekly shopping, hardware store…")} /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={list} />
      </div>
    </PanelForm>
  );
}

/** What was bought can go straight into stock. A scanned receipt does the same, so it is asked and never done unasked. */
function IntoStock({ line, onClose }: { line: ShoppingItem; onClose: () => void }) {
  const [qty, setQty] = useState(decimal(line.qty) || "1");
  const add = useAction((b: object) => api.post("/api/stock", b), [["stock"], ["products"], ["calendar"]]);
  const typed = parseQuantity(qty);
  return (
    <span className="intostock" role="group" aria-label={t("Add {0} to stock", line.text)}>
      <span className="small">{t("Add to stock? Not needed if you scan the receipt.")}</span>
      <input className="qty" inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} aria-label={t("Quantity for stock")} />{word(line.unit ?? "pcs")}
      <button type="button" className="small primary" disabled={add.isPending || typed === null} onClick={() => add.mutate({ productId: line.productId, qty: typed }, { onSuccess: onClose })}>{t("Add to stock")}</button>
      <button type="button" className="small" onClick={onClose}>{t("No")}</button>
      <ErrorText error={add.error} />
    </span>
  );
}

function LineForm({ line, lists, onClose }: { line: ShoppingItem; lists: ShoppingList[]; onClose: () => void }) {
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const [f, setF] = useState({ text: line.text, qty: decimal(line.qty), note: line.note ?? "", listId: line.listId ?? "", productId: line.productId ?? "" });
  const [track, setTrack] = useState(false);
  const [wrong, setWrong] = useState("");
  const set = (change: Partial<typeof f>) => setF({ ...f, ...change });
  const save = useAction(async (qty: number | null) => {
    const productId = f.productId || (track ? await createIn("product", "/api/products", { name: f.text.trim(), unit: "pcs", trackMode: "stock", isFood: false }, line.communityId ?? "") : null);
    await api.put(`/api/shopping/${line.id}`, { text: f.text, qty, note: f.note || null, listId: f.listId || null, productId });
  }, [...keys, ["products"]]);
  return (
    <PanelForm title={t("Edit line")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error} onSubmit={() => {
      const qty = f.qty.trim() ? parseQuantity(f.qty) : null;
      if (f.qty.trim() && qty === null) return setWrong(t("Enter a quantity greater than zero, e.g. 1,5"));
      setWrong("");
      save.mutate(qty, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={f.text} onChange={(e) => set({ text: e.target.value })} maxLength={200} required /></Field>
        <Field label={t("Quantity")}><input inputMode="decimal" value={f.qty} onChange={(e) => set({ qty: e.target.value })} placeholder="1" /></Field>
        {lists.some((l) => l.canEdit) && <Field label={t("Purchase list")}><select value={f.listId} onChange={(e) => set({ listId: e.target.value })}>
          <option value="">{t("General")}</option>{lists.filter((l) => l.canEdit || l.id === line.listId).map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
        </select></Field>}
        <Field label={t("Note")} wide><input value={f.note} onChange={(e) => set({ note: e.target.value })} maxLength={500} placeholder={t("Brand, size, for whom…")} /></Field>
        <Field label={t("Linked item")} wide><Choose value={f.productId} onChange={(e) => { set({ productId: e.target.value }); setTrack(false); }}>
          <option value="">{t("None")}</option>{products.data?.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
        </Choose></Field>
        {!f.productId && <label className="check"><input type="checkbox" checked={track} onChange={(e) => setTrack(e.target.checked)} /> {t("Track this item in consumables")}</label>}
      </div>
      <p className="muted small">{t("A linked item shows its stock and prices, and can be added to stock when you buy it.")}</p>
    </PanelForm>
  );
}

function Lines({ list, lists, items, onEdit, onLine, onDeleted }: { list: ShoppingList | null; lists: ShoppingList[]; items: ShoppingItem[]; onEdit: () => void; onLine: (id: string) => void; onDeleted: () => void }) {
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const home = useHomeName();
  const shared = !!useCommunities().data?.length;
  const what = useRef<HTMLInputElement>(null);
  const [text, setText] = useState("");
  const [qty, setQty] = useState("");
  const [wrong, setWrong] = useState("");
  const [community, setCommunity] = useState(useDefaults().defaultCommunityId ?? "");
  const add = useAction((b: object) => createIn("shopping", "/api/shopping", { ...b, listId: list?.id ?? null }, list ? "" : community), keys);
  // Only what changes is sent: someone else may have ticked or changed the line meanwhile.
  const save = useAction(({ item, ...change }: { item: ShoppingItem } & Partial<Pick<ShoppingItem, "qty" | "done" | "listId">>) => api.put(`/api/shopping/${item.id}`, change), keys);
  const remove = useAction((ids: string[]) => Promise.all(ids.map((id) => api.del(`/api/shopping/${id}`))), keys);
  const order = useAction((ids: string[]) => api.put("/api/shopping/order", { ids }), keys);
  const drop = useAction((id: string) => api.del(`/api/shopping-lists/${id}`), keys);
  const sort = useSortable(items, (ids) => order.mutate(ids));
  // A tick shows at once; the server's answer replaces it, and an error takes it back.
  const [ticks, setTicks] = useState<Record<string, boolean>>({});
  const [bought, setBought] = useState<string | null>(null); // the line whose purchase can go into stock
  const isDone = (i: ShoppingItem) => ticks[i.id] ?? i.done;
  const tick = (i: ShoppingItem, done: boolean) => {
    setTicks((t) => ({ ...t, [i.id]: done }));
    // The error is shown through save.error.
    const stocked = products.data?.some((p) => p.id === i.productId && p.trackMode === "stock");
    setBought(done && stocked ? i.id : null);
    save.mutateAsync({ item: i, done }).catch(() => undefined).finally(() => setTicks(({ [i.id]: _, ...rest }) => rest));
  };
  const { shown, pages } = usePages(sort.rows);
  const stockOf = (i: ShoppingItem) => {
    const p = products.data?.find((x) => x.id === i.productId && x.trackMode === "stock");
    return p && !isDone(i) ? `${t("In stock: {0}", `${decimal(p.onHand) || 0} ${word(p.unit)}`)}${i.cheapestStore || (!i.mine && i.addedBy) ? " · " : ""}` : "";
  };
  const ticked = items.filter((i) => isDone(i) && i.canEdit);

  return (
    <>
      <div className="head">
        <div><h2>{list?.name ?? t("General")}</h2>{list && <p className="muted small">{tx("Belongs to: {0}", home(list))}</p>}</div>
        <span className="row">
          {ticked.length > 0 && <button className="small" disabled={remove.isPending} onClick={() => remove.mutate(ticked.map((i) => i.id))}>{t("Delete ticked")}</button>}
          {list?.canEdit && <button type="button" className="small" onClick={onEdit}>{t("Edit list")}</button>}
          {list?.canDelete && <button className="small danger" disabled={drop.isPending} onClick={() => {
            if (window.confirm(items.length ? (items.length === 1 ? t("Delete {0} and its line?", list.name) : t("Delete {0} and its {1} lines?", list.name, items.length)) : t("Delete {0}?", list.name))) drop.mutate(list.id, { onSuccess: onDeleted });
          }}>{t("Delete list")}</button>}
        </span>
      </div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={add.error ?? save.error ?? remove.error ?? order.error ?? drop.error} />
      <div className="listbox">
        {items.length === 0 && <Empty>{t("This list is empty.")}</Empty>}
        <ul className="lines">
          {shown.map((i) => (
            <li key={i.id} data-sort={i.id} className={`${isDone(i) ? "done" : ""}${sort.dragged === i.id ? " dragged" : ""}`}>
              {i.canEdit && items.length > 1
                ? <button type="button" className="icon grip" aria-label={t("Move {0}", i.text)} title={t("Drag, or use the arrow keys")} {...sort.handle(i.id)}><Icon name="grip" size={18} /></button>
                : <span className="grip" />}
              <input type="checkbox" checked={isDone(i)} disabled={!i.canEdit} aria-label={t("Bought {0}", i.text)} onChange={(e) => tick(i, e.target.checked)} />
              <span className="what">
                {i.canEdit ? <button type="button" className="linklike" aria-label={t("Edit {0}", i.text)} onClick={() => onLine(i.id)}><b>{i.text}</b></button> : <b>{i.text}</b>}{" "}
                {i.source === "low_stock" && <span className="chip red">{t("Low stock")}</span>}{i.source === "recurring" && <span className="chip green">{t("Due")}</span>}
                {i.note && <span className="small note">{i.note}</span>}
                <span className="muted small">
                  {stockOf(i)}
                  {i.cheapestStore && i.cheapestPricePerBaseMinor !== null
                    ? t("Lowest recent price: {0} {1}/{2}", i.cheapestStore, money(i.cheapestPricePerBaseMinor), perBase[i.unit ?? "pcs"] ?? t("unit"))
                    : !i.mine && i.addedBy ? t("Added by {0}", i.addedBy.split(" ")[0]) : ""}
                </span>
              </span>
              {lists.some((l) => l.canEdit) && i.canEdit && !isDone(i) && (
                <select className="hide-sm" aria-label={t("List of {0}", i.text)} value={i.listId ?? ""} onChange={(e) => save.mutate({ item: i, listId: e.target.value || null })}>
                  <option value="">{t("General")}</option>{lists.filter((l) => l.canEdit).map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
                </select>
              )}
              <input key={String(i.qty)} className="qty" inputMode="decimal" defaultValue={decimal(i.qty)} placeholder="1" aria-label={t("Quantity of {0}", i.text)} disabled={!i.canEdit || isDone(i)}
                onBlur={(e) => {
                  const q = parseQuantity(e.target.value);
                  if (e.target.value.trim() && q === null) { e.target.value = decimal(i.qty); return setWrong(t("{0}: enter a quantity greater than zero, e.g. 1,5", i.text)); }
                  setWrong("");
                  if (q !== i.qty) save.mutate({ item: i, qty: q });
                }}
                onKeyDown={(e) => { if (e.key === "Enter") e.currentTarget.blur(); }} />
              {bought === i.id && isDone(i) && <IntoStock line={i} onClose={() => setBought(null)} />}
              {i.canEdit && <button type="button" className="icon" aria-label={t("Delete {0}", i.text)} onClick={() => remove.mutate([i.id])}><Icon name="close" size={18} /></button>}
            </li>
          ))}
        </ul>
        {(!list || list.canEdit) && (
          <form className="addline" aria-label={t("Add a line")} onSubmit={(e) => {
            e.preventDefault();
            if (qty.trim() && parseQuantity(qty) === null) return setWrong(t("Enter a quantity greater than zero, e.g. 1,5"));
            setWrong("");
            const productId = products.data?.find((p) => p.name.toLowerCase() === text.trim().toLowerCase())?.id ?? null;
            add.mutate({ text, qty: parseQuantity(qty), productId }, { onSuccess: () => { setText(""); setQty(""); what.current?.focus(); } });
          }}>
            <FreeInput inputRef={what} options={products.data ?? []} value={text} onChange={setText} required maxLength={200} enterKeyHint="done" aria-label={t("Item")} placeholder={t("Add an item…")} label={t("Known items")}
              hint={(p) => p.trackMode === "stock" && <span className="muted small"> {t("In stock: {0}", `${decimal(p.onHand) || 0} ${word(p.unit)}`)}</span>} />
            {/* A named list has decided whose its lines are. On a phone it is asked only once there is something to add. */}
            {!list && shared && <span className={text.trim() ? "whose" : "whose idle"}><ShareSelect value={community} onChange={setCommunity} /></span>}
            <input className="qty" inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} aria-label={t("Quantity")} placeholder="1" />
            <button className="primary" aria-label={t("Add")} disabled={add.isPending}><Icon name="plus" size={20} /></button>
          </form>
        )}
      </div>
      <Pager pages={pages} of="lines" />
    </>
  );
}
