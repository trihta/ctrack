import { repeat } from "../planned";
import { Attached } from "../documents";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type AttachedCost, type Item, type ItemDetail } from "../api";
import { amountProblem, date, money, parseMoney, today } from "../format";
import { createIn, startHome } from "../home";
import { ItemForm } from "../ItemForm";
import { Pager, usePages, useServerPages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelCard, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, GiveTo, Loading, Money, useAction, useHomeName, useRemoval } from "../ui";
import { t, tx } from "../t";
import { word } from "../words";

type Open = { what: "new" } | { what: "show" | "edit" | "recurring" | "retire"; id: string };

export function Inventory() {
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  const [open, setOpen] = useState<Open | null>(null);
  const close = () => setOpen(null);

  // Parents first, children indented under them.
  const ordered: { item: Item; depth: number }[] = [];
  const add = (parent: string | null, depth: number) =>
    items.data?.filter((i) => i.parentId === parent).forEach((i) => { ordered.push({ item: i, depth }); add(i.id, depth + 1); });
  add(null, 0);
  const [show, setShow] = useState("active");
  const some = items.data?.some((i) => i.status !== "active");
  const listed = some && show !== "all" ? ordered.filter((o) => (o.item.status === "active") === (show === "active")) : ordered;
  const { shown, pages } = usePages(listed, show);
  const io = useImportExport()({ list: "assets", ids: ordered.map((o) => o.item.id) });
  const selected = open && "id" in open ? open.id : null;

  return (
    <main className="page">
      <PageHead title={t("Assets")}>{io.button}<NewButton onClick={() => setOpen({ what: "new" })}>{t("New asset")}</NewButton></PageHead>
      <Split {...io.split({ id: open ? `${open.what}:${selected}` : "", onClose: close, panel:
        !open ? null : open.what === "new" ? <ItemForm items={items.data ?? []} onClose={close} />
          : <ItemPanel id={open.id} what={open.what} items={items.data ?? []} onOpen={(what) => setOpen({ what, id: open.id })} onClose={close} />
      })}>
        {some && <div className="fields"><Field label={t("Show")}><select value={show} onChange={(e) => setShow(e.target.value)}><option value="active">{t("In use")}</option><option value="retired">{t("Retired#assets")}</option><option value="all">{t("All")}</option></select></Field></div>}
        {items.isLoading ? <Loading /> : shown.length ? (
          <div className="section">
            <div className="scroll">
              <table>
                <thead><tr><th>{t("Asset")}</th><th className="hide-sm">{t("Category")}</th><th className="hide-sm">{t("Bought")}</th><th className="num">{t("Value")}</th><th className="num">{t("Per month")}</th></tr></thead>
                <tbody>
                  {shown.map(({ item, depth }) => (
                    <tr key={item.id} className={`clickable${selected === item.id ? " selected" : ""}`} onClick={() => setOpen({ what: "show", id: item.id })}>
                      <td style={{ paddingLeft: 12 + depth * 18 }}>
                        {depth > 0 && "↳ "}<button type="button" className="linklike"><b>{item.name}</b></button>
                        {item.status !== "active" && <span className="chip">{word(item.status)}</span>}
                      </td>
                      <td className="hide-sm muted">{item.category || "—"}</td>
                      <td className="hide-sm muted nowrap">{date(item.purchasedOn)}</td>
                      <td className="num"><Money minor={item.valueMinor} currency={item.currency} /></td>
                      <td className="num">{item.monthlyCostMinor ? money(item.monthlyCostMinor, item.currency) : "—"}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <Pager pages={pages} of="assets" />
          </div>
        ) : <Empty>{t("No assets yet. Add assets such as an apartment, a car or appliances, then attach costs to them.")}</Empty>}
        <ErrorText error={items.error} />
      </Split>
    </main>
  );
}

const itemKeys = [["item"], ["items"], ["networth"], ["calendar"]];

/** Sold, or given away, lost or scrapped: it stops counting, and its costs stay for looking back. */
function Retire({ item, onClose }: { item: ItemDetail["item"]; onClose: () => void }) {
  const [how, setHow] = useState("sold");
  const [on, setOn] = useState(today());
  const [price, setPrice] = useState("");
  const [wrong, setWrong] = useState("");
  const save = useAction((b: object) => api.post(`/api/items/${item.id}/sell`, b), itemKeys);
  return (
    <PanelForm title={t("Retire {0}", item.name)} label={t("Retire")} submit={t("Retire")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error} onSubmit={() => {
      const minor = how === "sold" ? parseMoney(price) : 0;
      if (minor === null || minor < 0) return setWrong(amountProblem(price));
      setWrong("");
      save.mutate({ soldOn: on, soldMinor: minor, status: how }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("Reason")}><select value={how} onChange={(e) => setHow(e.target.value)}><option value="sold">{t("Sold")}</option><option value="disposed">{t("Given away, lost or scrapped")}</option></select></Field>
        <Field label={t("Date")}><input type="date" value={on} max={today()} onChange={(e) => setOn(e.target.value)} required /></Field>
        {how === "sold" && <Field label={t("Sale price, {0}", item.currency)}><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder="0,00" required /></Field>}
      </div>
      <p className="muted small">{t("A retired asset has no value in your net worth. Its costs and documents are kept.")}{how === "sold" && ` ${t("Record the money received in the ledger as income.")}`}</p>
    </PanelForm>
  );
}

function ItemPanel({ id, what, items, onOpen, onClose }: { id: string; what: "show" | "edit" | "recurring" | "retire"; items: Item[]; onOpen: (what: "show" | "edit" | "recurring" | "retire") => void; onClose: () => void }) {
  const detail = useQuery({ queryKey: ["item", id], queryFn: () => api.get<ItemDetail>(`/api/items/${id}`) });
  const purchase = useAction(({ item, entryId }: { item: string; entryId: string | null }) => api.put(`/api/items/${item}/purchase-entry`, { entryId }), [["item"], ["items"]]);
  const done = useAction((r: { id: string; nextDue: string }) => api.post(`/api/recurring/${r.id}/done`, { dueOn: r.nextDue }), [["item", id], ["planned"]]);
  const back = useAction(() => api.post(`/api/items/${id}/reactivate`, {}), itemKeys);
  const remove = useRemoval(() => api.del(`/api/items/${id}`), "items", [["networth"], ["planned"], ["calendar"]]);
  const home = useHomeName();

  const costRows = useServerPages<AttachedCost>(["item", id, "costs"], `/api/items/${id}/costs`);

  if (!detail.data) return <PanelCard title={t("Asset")} label={t("Asset")} onClose={onClose}>{detail.isLoading ? <Loading /> : <ErrorText error={detail.error} />}</PanelCard>;
  if (what === "edit") return <ItemForm item={detail.data.item} items={items} onClose={() => onOpen("show")} />;
  if (what === "retire") return <Retire item={detail.data.item} onClose={() => onOpen("show")} />;
  if (what === "recurring") return <RecurringForm item={detail.data.item} onClose={() => onOpen("show")} />;
  const { item, costs, recurring, children, loans, yoursMinor } = detail.data;
  const show = (minor: number) => money(minor, item.currency);
  return (
    <PanelCard title={item.name} label={item.name} onClose={onClose}>
      {item.canEdit && item.status === "active" && <div className="row"><button type="button" className="small" onClick={() => onOpen("edit")}>{t("Edit")}</button><button type="button" className="small" onClick={() => onOpen("recurring")}>{t("New recurring cost")}</button><button type="button" className="small" onClick={() => onOpen("retire")}>{t("Retire")}</button></div>}
      {item.status !== "active" && <div className="row between"><span className="muted">{item.status === "sold" ? tx("Sold on {0} for {1}", date(item.soldOn), show(item.soldMinor ?? 0)) : tx("Retired on {0}", date(item.soldOn))}</span>
        {item.canEdit && <button type="button" className="small" disabled={back.isPending} onClick={() => back.mutate(undefined)}>{t("Reactivate")}</button>}</div>}
      <div className="metrics two">
        <div><span className="muted small">{t("Value")}</span><div className="num"><Money minor={costs.valueMinor} currency={item.currency} /></div>
          {costs.gainedMinor > 0 && <span className="pos small">{tx("{0} gained since purchase", show(costs.gainedMinor))}</span>}</div>
        <div><span className="muted small">{t("Cost per month")}</span><div className="num">{show(costs.monthlyMinor)}</div>
          {costs.lostMonthlyMinor > 0 && <span className="muted small">{tx("of which loss in value: {0}", show(costs.lostMonthlyMinor))}</span>}</div>
        <div><span className="muted small">{t("Total cost of owning")}</span><div className="num">{show(costs.totalCostMinor)}</div></div>
        <div><span className="muted small">{t("Bought")}</span><div className="num">{date(item.purchasedOn)}</div></div>
      </div>
      {loans.length > 0 && (
        <div className="metrics">
          <div><span className="muted small">{t("Owed")}</span>{loans.map((l) => <div key={l.accountId} className="num">{money(l.owedMinor, l.currency)}<span className="muted small"> {l.name}</span></div>)}</div>
          {yoursMinor !== null && <div><span className="muted small">{t("Yours")}</span><div className={`num${yoursMinor < 0 ? " neg" : ""}`}>{show(yoursMinor)}</div><span className="muted small">{t("value less outstanding debt")}</span></div>}
          {loans.some((l) => l.interestPaidMinor > 0) && <div><span className="muted small">{t("Interest paid")}</span>{loans.filter((l) => l.interestPaidMinor > 0).map((l) => <div key={l.accountId} className="num">{money(l.interestPaidMinor, l.currency)}</div>)}<span className="muted small">{t("not in the costs")}</span></div>}
        </div>
      )}
      {costs.leftOut.length > 0 && <p className="warn">{tx("Excluding payments in {0}: no exchange rate is available.", costs.leftOut.join(", "))}</p>}
      {costs.oldRates.length > 0 && <p className="muted small">{tx("{0} is converted at an older rate because no newer rate has been published.", costs.oldRates.join(", "))}</p>}
      <p className="muted">{tx("Belongs to: {0}", home(item))}</p>
      <GiveTo kind="item" id={id} record={item} invalidate={[["item", id], ["items"]]} />
      {children.length > 0 && <p className="muted">{tx("Inside: {0}", children.map((c) => c.name).join(", "))}</p>}
      <Attached kind="item" id={id} community={item.communityId} />
      <h3>{t("Assigned costs")}</h3>
      {costRows.query.isLoading ? <Loading /> : costRows.rows.length ? (<>
        <div className="list">
          {costRows.rows.map((c) => (
            <div key={c.entryId + c.itemId}><span>{c.payee ?? "—"} <span className="muted">{date(c.occurredOn)} · {c.category ?? ""}{c.item !== item.name ? ` · ${c.item}` : ""}{c.isPurchase ? t(" · purchase, included in the price") : c.isSale ? t(" · the sale, counted once") : c.occurredOn > today() ? t(" · dated ahead, not yet included") : ""}</span></span>
              <span className="row">
                {c.canBePurchase && <button type="button" className="small" disabled={purchase.isPending} onClick={() => purchase.mutate({ item: c.itemId, entryId: c.isPurchase ? null : c.entryId })}>{c.isPurchase ? t("Not the purchase") : t("This is the purchase payment")}</button>}
                <span className={`num${c.isPurchase || c.isSale ? " muted" : ""}`}>{money(c.amountMinor, c.currency)}</span>
              </span></div>
          ))}
        </div>
        <Pager pages={costRows.pages} of="costs" /></>
      ) : <p className="muted">{t("No costs attached yet. Set this item as the default of a contact, e.g. your electricity supplier, to attach its bills automatically.")}</p>}
      <h3>{t("Recurring")}</h3>
      {recurring.length === 0 && <p className="muted">{t("No recurring costs for this asset yet.")}</p>}
      {recurring.map((r) => (
        <div className="row" key={r.id} style={{ justifyContent: "space-between" }}>
          <span>{r.name} <span className="muted">{t("{0} · next {1}", repeat(r.intervalCount, r.intervalUnit), date(r.nextDue))}</span></span>
          <span className="row">{r.expectedMinor ? money(r.expectedMinor, r.currency) : ""}<button className="small" disabled={done.isPending} onClick={() => done.mutate(r)}>{t("Done")}</button></span>
        </div>
      ))}
      {item.canDelete && <div className="row"><button type="button" className="small danger" disabled={remove.isPending} onClick={() => window.confirm(t("Delete {0} and its recurring costs? Payments are kept in the ledger. To keep the history of an asset you no longer have, retire it instead. This action cannot be undone.", item.name)) && remove.mutate(undefined, { onSuccess: onClose })}>{t("Delete asset")}</button></div>}
      <ErrorText error={costRows.query.error ?? done.error ?? purchase.error ?? back.error ?? remove.error} />
    </PanelCard>
  );
}

function RecurringForm({ item, onClose }: { item: ItemDetail["item"]; onClose: () => void }) {
  const [name, setName] = useState("");
  const [unit, setUnit] = useState("month");
  const [count, setCount] = useState("1");
  const [due, setDue] = useState(today());
  const [expected, setExpected] = useState("");
  const [wrong, setWrong] = useState("");
  const add = useAction((b: object) => createIn("planned", "/api/recurring", b, startHome(item, null)), [["item", item.id], ["planned"]]);
  return (
    <PanelForm title={t("New recurring cost, {0}", item.name)} label={t("New recurring cost")} onClose={onClose} pending={add.isPending} wrong={wrong} error={add.error} onSubmit={() => {
      const expectedMinor = expected.trim() ? parseMoney(expected) : null;
      if (expected.trim() && (expectedMinor === null || expectedMinor < 0)) return setWrong(amountProblem(expected));
      setWrong("");
      add.mutate({ name, intervalUnit: unit, intervalCount: parseInt(count, 10) || 1, nextDue: due, expectedMinor, itemId: item.id }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("What")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Insurance")} /></Field>
        <Field label={t("Every")}><input inputMode="numeric" value={count} onChange={(e) => setCount(e.target.value)} /></Field>
        <Field label={t("Unit")}><select value={unit} onChange={(e) => setUnit(e.target.value)}><option>{t("day")}</option><option>{t("week")}</option><option>{t("month")}</option><option>{t("year")}</option></select></Field>
        <Field label={t("Next due")}><input type="date" value={due} onChange={(e) => setDue(e.target.value)} /></Field>
        <Field label={t("Expected ({0})", item.currency)}><input inputMode="decimal" value={expected} onChange={(e) => setExpected(e.target.value)} placeholder="0,00" /></Field>
      </div>
      <p className="muted small">{t("It is displayed under Planned, where you can mark it as paid.")}</p>
    </PanelForm>
  );
}
