import { useQuery } from "@tanstack/react-query";
import { useRef, useState } from "react";
import { Link, useSearchParams } from "react-router";
import { api, type Product, type ShoppingItem, type ShoppingList } from "../api";
import { decimal, money, parseQuantity } from "../format";
import { createIn, saveIn, startHome } from "../home";
import { Icon } from "../icons";
import { useSortable } from "../sortable";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";
import { t, tx } from "../t";

const perBase: Record<string, string> = { g: "kg", kg: "kg", ml: "l", l: "l", pcs: t("piece") };
const keys = [["shopping"], ["projects"]];

/** Purchase lists: "General", which fills by itself with what runs low, and as many named ones as wanted. */
export function Shopping() {
  const items = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });
  const lists = useQuery({ queryKey: ["shopping", "lists"], queryFn: () => api.get<ShoppingList[]>("/api/shopping-lists") });
  const [params, setParams] = useSearchParams();
  const [form, setForm] = useState<"new" | "edit" | null>(null);
  const open = lists.data?.find((l) => l.id === params.get("list")) ?? null;
  const show = (id: string | null) => { setForm(null); setParams(id ? { list: id } : {}, { replace: true }); };
  const close = () => setForm(null);
  const left = (id: string | null) => items.data?.filter((i) => i.listId === id && !i.done).length ?? 0;

  const io = useImportExport()({ list: "shopping", ids: (items.data ?? []).filter((i) => i.listId === (open?.id ?? null)).map((i) => i.id) });

  if (items.isLoading || lists.isLoading) return <main className="page"><Loading /></main>;
  return (
    <main className="page">
      <PageHead title={t("Purchase lists")}>{io.button}<NewButton onClick={() => setForm("new")}>{t("New list")}</NewButton></PageHead>
      <Split {...io.split({ id: form === "edit" ? `${open?.id}` : "new", onClose: close, panel:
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
            <Lines key={open?.id ?? "general"} list={open} lists={lists.data ?? []} items={(items.data ?? []).filter((i) => i.listId === (open?.id ?? null))} onEdit={() => setForm("edit")} onDeleted={() => show(null)} />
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

function Lines({ list, lists, items, onEdit, onDeleted }: { list: ShoppingList | null; lists: ShoppingList[]; items: ShoppingItem[]; onEdit: () => void; onDeleted: () => void }) {
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const home = useHomeName();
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
  const isDone = (i: ShoppingItem) => ticks[i.id] ?? i.done;
  const tick = (i: ShoppingItem, done: boolean) => {
    setTicks((t) => ({ ...t, [i.id]: done }));
    // The error is shown through save.error.
    save.mutateAsync({ item: i, done }).catch(() => undefined).finally(() => setTicks(({ [i.id]: _, ...rest }) => rest));
  };
  const { shown, pages } = usePages(sort.rows);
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
                <b>{i.text}</b>{" "}
                {i.source === "low_stock" && <span className="chip red">{t("Low stock")}</span>}{i.source === "recurring" && <span className="chip green">{t("Due")}</span>}
                <span className="muted small">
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
            <input ref={what} value={text} onChange={(e) => setText(e.target.value)} required list="known-items" autoComplete="off" enterKeyHint="done" aria-label={t("Item")} placeholder={t("Add an item…")} />
            <datalist id="known-items">{products.data?.map((p) => <option key={p.id} value={p.name} />)}</datalist>
            <input className="qty" inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} aria-label={t("Quantity")} placeholder="1" />
            <button className="primary" aria-label={t("Add")} disabled={add.isPending}><Icon name="plus" size={20} /></button>
            {/* Whose it is matters only once there is something to add. A named list has decided it already. */}
            {!list && text.trim() !== "" && <ShareSelect value={community} onChange={setCommunity} />}
          </form>
        )}
      </div>
      <Pager pages={pages} of="lines" />
    </>
  );
}
