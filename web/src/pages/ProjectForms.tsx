import { Choose } from "../Choose";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Account, type Project, type ProjectDetail, type ProjectLine, type ShoppingList } from "../api";
import { ContactInput } from "../ContactInput";
import { Attached } from "../documents";
import { amountProblem, date, decimal, minorToInput, money, parseMoney, parseQuantity as quantity, today } from "../format";
import { PanelForm } from "../panel";
import { ErrorText, Field, Loading, useAction, useDefaults } from "../ui";
import { t, tx } from "../t";

export const seenHint = t("All project members can view the date and amount of assigned payments. Shop, category and account are visible only to those who already have access to them.");

export const useAssign = (p: Project) => useAction(({ id, lineId, out }: { id: string; lineId?: string | null; out?: boolean }) =>
  api.put(`/api/entries/${id}/project`, { projectId: out ? null : p.id, lineId: lineId ?? null }), [["projects"], ["entry-project"]]);

/** The accounts of the project's currency that one may pay from. */
function usePayAccounts(p: Project) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  return { loading: accounts.isLoading, list: accounts.data?.filter((a) => a.role !== "viewer" && a.currency === p.currency && a.type !== "loan") ?? [] };
}

/** What is still to pay for a line. */
const openMinor = (l: ProjectLine) => Math.max(0, (l.totalMinor ?? 0) - l.spentMinor - l.aheadMinor);

// ---------- buying ----------
interface Candidate { id: string; occurredOn: string; kind: "expense" | "income"; amountMinor: number; contact: string | null; account: string }

/** What was bought: a new entry in the ledger, one that is there already, or only a mark. Without a line: spending that isn't in the estimate. */
export function BuyForm({ project: p, line, lines, onClose }: { project: Project; line?: ProjectLine; lines: ProjectLine[]; onClose: () => void }) {
  const defaults = useDefaults();
  const accounts = usePayAccounts(p);
  const [id] = useState(() => crypto.randomUUID()); // of the new entry: sent twice, saved once
  const [there, setThere] = useState(false);
  const [entry, setEntry] = useState("");
  const [amount, setAmount] = useState(line && openMinor(line) > 0 ? minorToInput(openMinor(line)) : "");
  const [picked, setPicked] = useState<string | null>(null);
  const [on, setOn] = useState(today());
  const [shop, setShop] = useState(line ? line.offers.find((o) => o.chosen)?.name ?? line.contact ?? "" : "");
  const [lineId, setLineId] = useState("");
  const [wrong, setWrong] = useState("");
  const account = picked ?? (accounts.list.find((a) => a.id === defaults.defaultAccountId) ?? accounts.list[0])?.id ?? "";
  const save = useAction((b: object) => api.post(`/api/projects/${p.id}/purchases`, { lineId: line?.id ?? (lineId || null), bought: !!line, ...b }), [[]]); // a new entry changes nearly every page
  const mark = useAction(() => api.put(`/api/project-lines/${line!.id}/state`, { state: "bought" }), [["projects"], ["shopping"]]);
  const none = !accounts.loading && accounts.list.length === 0;
  const waiting = save.isPending || mark.isPending;

  return (
    <PanelForm title={line ? t("Bought: {0}", line.text) : t("Other spending")} label={line ? t("Bought {0}", line.text) : undefined} onClose={onClose} wrong={wrong} error={save.error ?? mark.error}
      pending={waiting} disabled={there ? !entry : none} submit={there ? t("Use this entry") : t("Save")}
      onSubmit={() => {
        if (there) return save.mutate({ entryId: entry }, { onSuccess: onClose });
        const amountMinor = parseMoney(amount);
        if (!amountMinor || amountMinor <= 0) return setWrong(amountProblem(amount, t("Enter an amount greater than zero")));
        setWrong("");
        save.mutate({ entryId: id, accountId: account, amountMinor, paidOn: on, payee: shop, visibility: defaults.defaultVisibility }, { onSuccess: onClose });
      }}
      after={
        <div className="stack">
          <div className="row">
            <button type="button" className="small" onClick={() => { setThere(!there); setWrong(""); }}>{there ? t("Record as new") : t("Select an existing entry")}</button>
            {line && line.state !== "bought" && <button type="button" className="small" disabled={waiting} onClick={() => mark.mutate(undefined, { onSuccess: onClose })}>{t("Mark as purchased only")}</button>}
          </div>
          {p.communityId && <p className="muted small">{seenHint}</p>}
        </div>
      }>
      {line && line.planned.length > 0 && (
        <p className="warn small">{tx("Planned for this line: {0}. If this is the same payment, {1} so that it is not counted twice.", line.planned.map((x) => t("{0} on {1}", money(x.minor, p.currency), date(x.nextDue))).join(", "), <Link to="/planned">{t("record it as paid under Planned")}</Link>)}</p>
      )}
      {there ? <PickEntry project={p} near={parseMoney(amount)} shop={shop} chosen={entry} onChoose={setEntry} />
        : none ? <p className="warn">{tx("You have no account in {0}. Project payments must be made in the currency of the project.", p.currency)}</p> : (
        <>
          <div className="fields">
            <Field label={t("Amount")}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required placeholder="0,00" /></Field>
            <Field label={t("Shop")}><ContactInput value={shop} onChange={setShop} placeholder={t("Search or type a name")} /></Field>
            <Field label={t("Account")}><select value={account} onChange={(e) => setPicked(e.target.value)} required>{accounts.list.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
            <Field label={t("Date")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
          </div>
          <p className="muted small">{t("This records an expense in your ledger.")}</p>
        </>
      )}
      {!line && lines.length > 0 && <Field label={t("For")}><Choose value={lineId} onChange={(e) => setLineId(e.target.value)}><option value="">{t("Not in the estimate")}</option>{lines.map((l) => <option key={l.id} value={l.id}>{l.text}</option>)}</Choose></Field>}
    </PanelForm>
  );
}

/** One's own entries that aren't in a project yet, the likely ones first: the same amount, close to it, the same shop, then the newest. */
function PickEntry({ project: p, near, shop, chosen, onChoose }: { project: Project; near: number | null; shop: string; chosen: string; onChoose: (id: string) => void }) {
  const found = useQuery({ queryKey: ["projects", p.id, "candidates"], queryFn: () => api.get<Candidate[]>(`/api/projects/${p.id}/candidates`) });
  const [search, setSearch] = useState("");
  if (found.isLoading) return <Loading />;
  const signed = (c: Candidate) => (c.kind === "income" ? c.amountMinor : -c.amountMinor);
  const words = search.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const rank = (c: Candidate) => {
    const off = near && c.kind === "expense" ? Math.abs(c.amountMinor - near) / near : 1;
    const same = shop.trim() !== "" && c.contact?.trim().toLowerCase() === shop.trim().toLowerCase();
    return (off === 0 ? 0 : off <= 0.1 ? 2 : 4) - (same ? 1 : 0);
  };
  const all = found.data ?? []; // newest first, which sorting keeps
  const text = (c: Candidate) => [c.contact, c.account, date(c.occurredOn), minorToInput(c.amountMinor), money(c.amountMinor, p.currency)].join(" ").toLowerCase();
  const rows = words.length ? all.filter((c) => words.every((w) => text(c).includes(w))).slice(0, 20) : [...all].sort((a, b) => rank(a) - rank(b)).slice(0, 5);
  const kept = all.find((c) => c.id === chosen);
  if (kept && !rows.includes(kept)) rows.unshift(kept);
  return (
    <div className="stack">
      <div className="fields"><Field label={t("Search your entries")} wide><input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder={t("Shop, amount or account")} /></Field></div>
      <fieldset className="plain choices">
        <legend className="muted small">{words.length ? t("Results") : near ? t("Best matches first") : t("Newest first")}</legend>
        {rows.map((c) => (
          <label key={c.id} className="check">
            <input type="radio" name="entry" checked={chosen === c.id} onChange={() => onChoose(c.id)} />
            <span className="what"><b>{c.contact ?? c.account}</b><span className="muted small">{date(c.occurredOn)}{c.contact && ` · ${c.account}`}</span></span>
            <b className="num">{money(signed(c), p.currency)}</b>
          </label>
        ))}
        {rows.length === 0 && <p className="muted">{all.length === 0 ? t("You have no entries in {0} that are not already assigned to a project.", p.currency) : t("No results.")}</p>}
      </fieldset>
      <ErrorText error={found.error} />
    </div>
  );
}

// ---------- a line ----------
export function LineForm({ line, project: p, sections, onClose }: { line: ProjectLine; project: Project; sections: ProjectDetail["sections"]; onClose: () => void }) {
  const keys = [["projects"]];
  const [text, setText] = useState(line.text);
  const [section, setSection] = useState(line.sectionId);
  const [qty, setQty] = useState(decimal(line.qty));
  const [unit, setUnit] = useState(line.unit ?? "");
  const [price, setPrice] = useState(minorToInput(line.unitPriceMinor));
  const [contact, setContact] = useState(line.contact ?? "");
  const [link, setLink] = useState(line.link ?? "");
  const [note, setNote] = useState(line.note ?? "");
  const [wrong, setWrong] = useState("");
  const save = useAction((body: object) => api.put(`/api/project-lines/${line.id}`, body), keys);
  const remove = useAction(() => api.del(`/api/project-lines/${line.id}`), keys);

  return (
    <PanelForm title={t("Edit line")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error ?? remove.error} deleting={remove.isPending}
      onDelete={() => window.confirm(t("Delete {0}?", line.text)) && remove.mutate(undefined, { onSuccess: onClose })}
      after={<div className="stack"><NextSteps line={line} project={p} /><Attached kind="project-line" id={line.id} community={p.communityId} /></div>}
      onSubmit={() => {
        const unitPriceMinor = price.trim() ? parseMoney(price) : null;
        if (price.trim() && unitPriceMinor === null) return setWrong(amountProblem(price, t("Enter the price as an amount, e.g. 12,50")));
        const count = quantity(qty);
        if (count === null) return setWrong(t("Enter a quantity greater than zero"));
        setWrong("");
        save.mutate({ sectionId: section, text, qty: count, unit: unit || null, unitPriceMinor, contact: contact || null, link: link.trim() || null, note: note || null, state: line.state }, { onSuccess: onClose });
      }}>
      <div className="fields">
        <Field label={t("Description")} wide><input value={text} onChange={(e) => setText(e.target.value)} maxLength={300} required /></Field>
        <Field label={t("Quantity")}><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} required /></Field>
        <Field label={t("Unit")}><input value={unit} onChange={(e) => setUnit(e.target.value)} maxLength={20} placeholder={t("pcs, m², h")} /></Field>
        {line.offers.length === 0 && <Field label={t("Unit price")}><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder={t("Not known")} /></Field>}
        {sections.length > 1 && <Field label={t("Section")}><select value={section} onChange={(e) => setSection(e.target.value)}>{sections.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}</select></Field>}
        <Field label={t("Contact")}><ContactInput value={contact} onChange={setContact} placeholder={t("Search or type a name")} /></Field>
        <Field label={t("Link")} wide><input type="url" value={link} onChange={(e) => setLink(e.target.value)} placeholder={t("https://")} /></Field>
        <Field label={t("Note")} wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} /></Field>
      </div>
      {line.offers.length > 0 && <p className="muted small">{t("The price is taken from the selected offer. Select the arrow at the start of the line to view the offers.")}</p>}
    </PanelForm>
  );
}

/** Less common: a payment among the planned costs, and another purchase list than the usual one. Saved at once, apart from the form above. */
function NextSteps({ line, project: p }: { line: ProjectLine; project: Project }) {
  const accounts = usePayAccounts(p);
  const lists = useQuery({ queryKey: ["shopping", "lists"], queryFn: () => api.get<ShoppingList[]>("/api/shopping-lists") });
  const open = Math.max(0, openMinor(line) - line.planned.reduce((t, x) => t + (x.minor ?? 0), 0));
  const [due, setDue] = useState(p.startsOn && p.startsOn > today() ? p.startsOn : today());
  const [amount, setAmount] = useState(open ? minorToInput(open) : "");
  const [account, setAccount] = useState("");
  const [list, setList] = useState("");
  const [wrong, setWrong] = useState("");
  const plan = useAction((b: object) => api.post(`/api/project-lines/${line.id}/plan`, b), [["projects"], ["planned"]]);
  const buy = useAction((b: object) => api.post(`/api/project-lines/${line.id}/purchase`, b), [["projects"], ["shopping"]]);
  const onList = line.toBuy.find((x) => !x.done);
  const mine = lists.data?.filter((l) => l.canEdit) ?? [];
  return (
    <>
      <details>
        <summary>{t("Plan a payment")}</summary>
        <div className="stack">
          {line.planned.length > 0 && <p className="small">{tx("Already planned: {0}. {1}", line.planned.map((x) => t("{0} on {1}", money(x.minor, p.currency), date(x.nextDue))).join(", "), <Link to="/planned">{t("Planned costs")}</Link>)}</p>}
          <div className="fields">
            <Field label={t("Amount to pay")}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} placeholder="0,00" /></Field>
            <Field label={t("Due on")}><input type="date" value={due} onChange={(e) => setDue(e.target.value)} /></Field>
            <Field label={t("Pay from")}><select value={account} onChange={(e) => setAccount(e.target.value)}>
              <option value="">{t("Decide later")}</option>{accounts.list.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
            </select></Field>
            <button type="button" disabled={plan.isPending || !due} onClick={() => {
              const amountMinor = parseMoney(amount);
              if (!amountMinor || amountMinor <= 0) return setWrong(amountProblem(amount, t("Enter an amount greater than zero")));
              setWrong("");
              plan.mutate({ dueOn: due, amountMinor, accountId: account || null }, { onSuccess: () => setAmount("") });
            }}>{t("Add to planned costs")}</button>
          </div>
          <p className="muted small">{t("Once paid there, the amount is included in the spending of this project.")}</p>
          {wrong && <p className="error">{wrong}</p>}
          <ErrorText error={plan.error} />
        </div>
      </details>
      {mine.length > 0 && !onList && line.state !== "bought" && (
        <details>
          <summary>{t("Add to another purchase list")}</summary>
          <div className="fields">
            <Field label={t("Purchase list")}><select value={list} onChange={(e) => setList(e.target.value)}>
              <option value="">{t("General")}</option>{mine.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select></Field>
            <button type="button" disabled={buy.isPending} onClick={() => buy.mutate({ listId: list || null })}>{t("Add to the list")}</button>
          </div>
          <ErrorText error={buy.error} />
        </details>
      )}
    </>
  );
}
