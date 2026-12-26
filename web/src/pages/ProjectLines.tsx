import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { CurrencySelect } from "../CurrencySelect";
import { Link } from "react-router";
import { api, type Offer, type Project, type ProjectDetail, type ProjectLine, type ProjectSpending, type ShoppingList } from "../api";
import { Attached } from "../documents";
import { amountProblem, date, decimal, minorToInput, money, parseMoney, parseQuantity as quantity } from "../format";
import { Icon } from "../icons";
import { usePopup } from "../popup";
import { useSortable } from "../sortable";
import { ErrorText, Field, useAction } from "../ui";
import { t, tx } from "../t";

export type Section = ProjectDetail["sections"][number];
const states = { idea: t("Idea"), decided: t("Decided"), bought: t("Bought") };
const stateChips = { idea: "chip", decided: "chip amber", bought: "chip green" };
const keys = [["projects"]];
const listKeys = [["projects"], ["shopping"]];

/** What a line costs with its chosen offer, one of it. */
/** The price that counts, in the currency it was given in. */
export const unitPrice = (l: ProjectLine) => { const o = l.offers.find((x) => x.chosen); return { minor: o?.unitPriceMinor ?? l.unitPriceMinor, currency: o?.currency ?? l.currency }; };

export function SectionCard({ project: p, section, lines, spending, lastList, canEdit, open, onEdit, onBuy, only, up, down }: {
  project: Project; section: Section; lines: ProjectLine[]; spending: ProjectSpending[]; lastList: ProjectDetail["lastList"]; canEdit: boolean; /** The line in the panel. */ open: string | null;
  onEdit: (line: string) => void; onBuy: (line: string) => void; only: boolean; up?: () => void; down?: () => void;
}) {
  const [text, setText] = useState("");
  const [qty, setQty] = useState("");
  const [price, setPrice] = useState("");
  const [currency, setCurrency] = useState(p.currency); // stays for the next line: several in a row are often in the same one
  const [wrong, setWrong] = useState("");
  const [unfolded, setUnfolded] = useState<string[]>([]);
  const add = useAction((b: object) => api.post(`/api/projects/${p.id}/lines`, b), keys);
  const rename = useAction((name: string) => api.put(`/api/project-sections/${section.id}`, { name }), keys);
  const remove = useAction(() => api.del(`/api/project-sections/${section.id}`), keys);
  const order = useAction((ids: string[]) => api.put(`/api/projects/${p.id}/lines/order`, { ids }), keys);
  const sort = useSortable(lines, (ids) => order.mutate(ids));
  const total = lines.reduce((t, l) => t + (l.totalMinor ?? 0), 0);

  return (
    <section className="card" aria-label={section.name}>
      <div className="head">
        <h2>{section.name}</h2>
        <span className="row">
          <b className="num">{money(total, p.currency)}</b>
          {canEdit && (
            <>
              {up && <button type="button" className="icon" aria-label={t("Move {0} up", section.name)} onClick={up}><span className="turn-up"><Icon name="down" size={18} /></span></button>}
              {down && <button type="button" className="icon" aria-label={t("Move {0} down", section.name)} onClick={down}><Icon name="down" size={18} /></button>}
              <button type="button" className="small" onClick={() => { const name = window.prompt(t("Name of the section"), section.name)?.trim(); if (name && name !== section.name) rename.mutate(name); }}>{t("Rename")}</button>
              {!only && <button type="button" className="icon" aria-label={t("Delete {0}", section.name)} onClick={() => (lines.length === 0 || window.confirm((lines.length === 1 ? t("Delete {0} and its line?", section.name) : t("Delete {0} and its {1} lines?", section.name, lines.length)))) && remove.mutate(undefined)}><Icon name="close" size={18} /></button>}
            </>
          )}
        </span>
      </div>
      {lines.length > 0 && (
        <ul className="lines">
          {sort.rows.map((l) => {
            const shown = unfolded.includes(l.id);
            return (
              <li key={l.id} data-sort={l.id} className={`${open === l.id ? "open" : ""}${sort.dragged === l.id ? " dragged" : ""}`}>
                {canEdit && lines.length > 1 ? <button type="button" className="icon grip" aria-label={t("Move {0}", l.text)} title={t("Drag, or use the arrow keys")} {...sort.handle(l.id)}><Icon name="grip" size={18} /></button> : <span className="grip" />}
                {canEdit || l.offers.length > 0 ? (
                  <button type="button" className="icon fold" aria-expanded={shown} aria-label={t("Offers for {0}", l.text)} title={t("Offers")} onClick={() => setUnfolded(shown ? unfolded.filter((x) => x !== l.id) : [...unfolded, l.id])}>
                    <Icon name={shown ? "down" : "right"} size={16} />
                  </button>
                ) : <span className="fold" />}
                <LineText line={l} project={p} />
                <span className="num total">
                  <b>{l.totalMinor === null ? <span className="warn">{l.noRate ? t("No exchange rate") : t("No price")}</span> : money(l.totalMinor, p.currency)}</b>
                  {l.spentMinor !== 0 && <span className={`small ${l.totalMinor !== null && l.spentMinor > l.totalMinor ? "neg" : "muted"}`}>{tx("Paid {0}", money(l.spentMinor, p.currency))}</span>}
                  {l.aheadMinor !== 0 && <span className="small muted">{tx("{0} dated ahead", money(l.aheadMinor, p.currency))}</span>}
                  {l.unrated > 0 && <span className="small warn">{t("Payment without an exchange rate")}</span>}
                </span>
                <LineButtons line={l} spending={spending} lastList={lastList} canEdit={canEdit} onEdit={() => onEdit(l.id)} onBuy={() => onBuy(l.id)} />
                {shown && <Offers line={l} project={p} canEdit={canEdit} />}
              </li>
            );
          })}
        </ul>
      )}
      {canEdit && (
        <form className="fields" aria-label={t("Add to {0}", section.name)} onSubmit={(e) => {
          e.preventDefault();
          const unitPriceMinor = price.trim() ? parseMoney(price) : null;
          if (price.trim() && unitPriceMinor === null) return setWrong(amountProblem(price, t("Enter the price as an amount, e.g. 12,50")));
          if (qty.trim() && quantity(qty) === null) return setWrong(t("Enter a quantity greater than zero"));
          setWrong("");
          add.mutate({ sectionId: section.id, text, qty: quantity(qty) ?? 1, unitPriceMinor, currency }, { onSuccess: () => { setText(""); setQty(""); setPrice(""); } });
        }}>
          <Field label={t("Description")} wide><input value={text} onChange={(e) => setText(e.target.value)} maxLength={300} required placeholder={t("Windows")} /></Field>
          <Field label={t("Quantity")}><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} placeholder="1" /></Field>
          <Field label={t("Unit price")}><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder={t("Not known")} /></Field>
          <Field label={t("Currency")}><CurrencySelect value={currency} onChange={setCurrency} /></Field>
          <button disabled={add.isPending}>{t("Add")}</button>
        </form>
      )}
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={add.error ?? rename.error ?? remove.error ?? order.error} />
    </section>
  );
}

function LineText({ line: l, project: p }: { line: ProjectLine; project: Project }) {
  const chosen = l.offers.find((o) => o.chosen);
  return (
    <span className="what">
      <b>{l.text}</b>
      <span className="muted small">
        {[`${decimal(l.qty)}${l.unit ? ` ${l.unit}` : ""} × ${money(unitPrice(l).minor, unitPrice(l).currency)}`,
          chosen && `${chosen.name}, ${l.offers.length === 1 ? t("1 offer") : t("{0} offers", l.offers.length)}`, l.contact].filter(Boolean).join(" · ")}
        {l.planned.map((x) => t(" · Planned {0}: {1}", date(x.nextDue), money(x.minor, p.currency))).join("")}
        {l.link && <> · <a href={l.link} target="_blank" rel="noopener noreferrer">{t("Link")}</a></>}
      </span>
    </span>
  );
}

/** The state, and what can be done next. A change of state here never touches the ledger. */
function LineButtons({ line: l, spending, lastList, canEdit, onEdit, onBuy }: {
  line: ProjectLine; spending: ProjectSpending[]; lastList: ProjectDetail["lastList"]; canEdit: boolean; onEdit: () => void; onBuy: () => void;
}) {
  const state = useAction((state: string) => api.put(`/api/project-lines/${l.id}/state`, { state }), listKeys);
  const list = useAction((listId: string | null) => api.post(`/api/project-lines/${l.id}/purchase`, { listId }), listKeys);
  const onList = l.toBuy.find((x) => !x.done);
  const entered = spending.find((s) => s.lineId === l.id); // the newest
  const bought = l.state === "bought";
  return (
    <span className="acts">
      <StateChip line={l} disabled={!canEdit || state.isPending} onChange={(s) => state.mutate(s)} />
      {bought && entered && <a className="small" href="#spending">{tx("In ledger: {0}", date(entered.occurredOn))}</a>}
      {!bought && onList && <Link className="small" to="/shopping">{tx("On list: {0}", onList.list)}</Link>}
      {canEdit && !bought && !onList && <ToList line={l} last={lastList} pending={list.isPending} onPick={(id) => list.mutate(id)} />}
      {canEdit && !bought && <button type="button" className="small" aria-label={t("Bought {0}", l.text)} onClick={onBuy}>{t("Bought")}</button>}
      {canEdit && bought && !entered && (
        <>
          <button type="button" className="small" aria-label={t("Undo bought {0}", l.text)} disabled={state.isPending} onClick={() => state.mutate("decided")}>{t("Undo")}</button>
          <button type="button" className="small" aria-label={t("Record {0} in the ledger", l.text)} onClick={onBuy}>{t("To ledger")}</button>
        </>
      )}
      {canEdit && <button type="button" className="icon" aria-label={t("Edit {0}", l.text)} title={t("Edit")} onClick={onEdit}><Icon name="edit" size={18} /></button>}
      <ErrorText error={state.error ?? list.error} />
    </span>
  );
}

function StateChip({ line: l, disabled, onChange }: { line: ProjectLine; disabled: boolean; onChange: (state: string) => void }) {
  const { box, open, setOpen } = usePopup();
  if (disabled) return <span className={stateChips[l.state]}>{states[l.state]}</span>;
  return (
    <span className="picker state" ref={box}>
      <button type="button" className="plain" aria-expanded={open} aria-label={t("{0}: {1}. Change", l.text, states[l.state])} onClick={() => setOpen(!open)}><span className={stateChips[l.state]}>{states[l.state]}<Icon name="down" size={12} /></span></button>
      {open && (
        <span className="menu" role="group" aria-label={t("State of {0}", l.text)}>
          {(Object.keys(states) as (keyof typeof states)[]).map((s) => <button type="button" key={s} aria-pressed={l.state === s} onClick={() => { setOpen(false); if (s !== l.state) onChange(s); }}>{states[s]}</button>)}
        </span>
      )}
    </span>
  );
}

/** One click: to the list this project used last. Asks only when there are several and none was used yet. */
function ToList({ line, last, pending, onPick }: { line: ProjectLine; last: ProjectDetail["lastList"]; pending: boolean; onPick: (list: string | null) => void }) {
  const lists = useQuery({ queryKey: ["shopping", "lists"], queryFn: () => api.get<ShoppingList[]>("/api/shopping-lists") });
  const { box, open, setOpen } = usePopup();
  const mine = lists.data?.filter((x) => x.canEdit) ?? [];
  const ask = !last && mine.length > 0;
  return (
    <span className="picker" ref={box}>
      <button type="button" className="small" aria-label={t("Add {0} to a purchase list", line.text)} title={last ? t("To the list {0}", last.name) : undefined} aria-expanded={ask ? open : undefined} disabled={pending || (!last && lists.isLoading)}
        onClick={() => (ask ? setOpen(!open) : onPick(last?.id ?? null))}>{t("To list")}</button>
      {open && ask && (
        <span className="menu" role="group" aria-label={t("Purchase list")}>
          <button type="button" onClick={() => { setOpen(false); onPick(null); }}>{t("General")}</button>
          {mine.map((x) => <button type="button" key={x.id} onClick={() => { setOpen(false); onPick(x.id); }}>{x.name}</button>)}
        </span>
      )}
    </span>
  );
}

/** The offers of a line, compared in place. The chosen one gives the line its price. */
function Offers({ line: l, project: p, canEdit }: { line: ProjectLine; project: Project; canEdit: boolean }) {
  const [editing, setEditing] = useState<string | null>(null); // an offer's id, or "new"
  const [picked, setPicked] = useState<string | null>(null); // answers the click at once; the server follows
  const choose = useAction((id: string) => api.put(`/api/project-offers/${id}/chosen`, {}), keys);
  const total = (o: Offer) => (o.inProjectMinor === null ? null : Math.round(l.qty * o.inProjectMinor));
  const cheapest = Math.min(...l.offers.map(total).filter((x) => x !== null));
  const more = (o: Offer) => { const x = total(o); return x === null ? "" : x === cheapest ? t("Lowest price") : `+${money(x - cheapest, p.currency)}`; };
  return (
    <div className="unfolded" role="group" aria-label={t("Offers for {0}", l.text)}>
      {l.offers.length > 0 && (
        <table>
          <thead><tr><th aria-label={t("Selected")} /><th>{t("Offer")}</th><th className="num hide-sm">{t("Unit price")}</th><th className="num">{t("Total")}</th>{l.offers.length > 1 && <th className="num hide-sm">{t("Difference")}</th>}{canEdit && <th />}</tr></thead>
          <tbody>
            {l.offers.map((o) => (
              <tr key={o.id}>
                <td><input type="radio" name={`offer-${l.id}`} checked={picked ? picked === o.id : o.chosen} disabled={!canEdit || choose.isPending} onChange={() => { setPicked(o.id); choose.mutate(o.id, { onSettled: () => setPicked(null) }); }} aria-label={t("Select {0}", o.name)} /></td>
                <td>
                  <b>{o.name}</b>{o.link && <> <a className="small" href={o.link} target="_blank" rel="noopener noreferrer">{t("Link")}</a></>}
                  {o.note && <div className="muted small note">{o.note}</div>}
                  <Attached brief kind="offer" id={o.id} community={p.communityId} />
                </td>
                <td className="num hide-sm">{money(o.unitPriceMinor, o.currency)}</td>
                <td className="num">{total(o) === null ? <span className="warn">{t("No exchange rate")}</span> : money(total(o), p.currency)}{l.offers.length > 1 && <div className="muted small show-sm">{more(o)}</div>}</td>
                {l.offers.length > 1 && <td className="num hide-sm muted">{more(o)}</td>}
                {canEdit && <td className="end"><button type="button" className="icon" aria-label={t("Edit offer {0}", o.name)} title={t("Edit")} onClick={() => setEditing(editing === o.id ? null : o.id)}><Icon name="edit" size={16} /></button></td>}
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {l.offers.length === 0 && editing === null && <p className="muted small">{t("No offers yet. Add two or more to compare them. The selected offer is included in the estimate.")}</p>}
      {canEdit && (editing
        ? <OfferForm key={editing} line={l} offer={l.offers.find((o) => o.id === editing) ?? null} onClose={() => setEditing(null)} />
        : <button type="button" className="small start" aria-label={t("Add offer for {0}", l.text)} onClick={() => setEditing("new")}><Icon name="plus" size={16} />{t("Add offer")}</button>)}
      <ErrorText error={choose.error} />
    </div>
  );
}

function OfferForm({ line, offer, onClose }: { line: ProjectLine; offer: Offer | null; onClose: () => void }) {
  const [name, setName] = useState(offer?.name ?? "");
  const [currency, setCurrency] = useState(offer?.currency ?? line.offers.at(-1)?.currency ?? line.currency);
  const [price, setPrice] = useState(minorToInput(offer ? offer.unitPriceMinor : line.offers.length === 0 ? line.unitPriceMinor : null));
  const [link, setLink] = useState(offer?.link ?? "");
  const [note, setNote] = useState(offer?.note ?? "");
  const [wrong, setWrong] = useState("");
  const save = useAction((b: object) => (offer ? api.put(`/api/project-offers/${offer.id}`, b) : api.post(`/api/project-lines/${line.id}/offers`, b)), keys);
  const remove = useAction(() => api.del(`/api/project-offers/${offer!.id}`), [...keys, ["documents"]]);
  return (
    <form className="fields" aria-label={offer ? t("Edit offer {0}", offer.name) : t("New offer for {0}", line.text)} onSubmit={(e) => {
      e.preventDefault();
      const unitPriceMinor = parseMoney(price);
      if (unitPriceMinor === null || unitPriceMinor < 0) return setWrong(amountProblem(price, t("Enter the unit price, e.g. 12,50")));
      setWrong("");
      save.mutate({ name, unitPriceMinor, currency, link: link.trim() || null, note: note || null }, { onSuccess: onClose });
    }}>
      <Field label={t("Supplier or product")}><input value={name} onChange={(e) => setName(e.target.value)} maxLength={200} required autoFocus /></Field>
      <Field label={t("Unit price")}><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} required placeholder="0,00" /></Field>
      <Field label={t("Currency")}><CurrencySelect value={currency} onChange={setCurrency} /></Field>
      <Field label={t("Link")}><input type="url" value={link} onChange={(e) => setLink(e.target.value)} placeholder={t("https://")} /></Field>
      <Field label={t("Note")} wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} placeholder={t("Delivery, warranty, what is included")} /></Field>
      <span className="row">
        <button className="primary" disabled={save.isPending}>{t("Save")}</button>
        <button type="button" onClick={onClose}>{t("Cancel")}</button>
        {offer && <button type="button" className="danger" disabled={remove.isPending} onClick={() => window.confirm(t("Delete the offer {0}? Its files are kept under Documents.", offer.name)) && remove.mutate(undefined, { onSuccess: onClose })}>{t("Delete")}</button>}
      </span>
      {wrong && <p className="error" role="alert">{wrong}</p>}
      <ErrorText error={save.error ?? remove.error} />
    </form>
  );
}
