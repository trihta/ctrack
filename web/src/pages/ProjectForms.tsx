import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Account, type Project, type ProjectDetail, type ProjectLine, type ShoppingList } from "../api";
import { ContactInput } from "../ContactInput";
import { Attached } from "../documents";
import { amountProblem, date, decimal, minorToInput, money, parseMoney, parseQuantity as quantity, today } from "../format";
import { PanelForm } from "../panel";
import { ErrorText, Field, Loading, useAction, useDefaults } from "../ui";

export const seenHint = "Everyone who sees this project sees the date and amount of what is assigned to it. Shop, category and account stay visible only to those who may see them anyway.";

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
    <PanelForm title={line ? `Bought: ${line.text}` : "Other spending"} label={line ? `Bought ${line.text}` : undefined} onClose={onClose} wrong={wrong} error={save.error ?? mark.error}
      pending={waiting} disabled={there ? !entry : none} submit={there ? "Use this entry" : "Save"}
      onSubmit={() => {
        if (there) return save.mutate({ entryId: entry }, { onSuccess: onClose });
        const amountMinor = parseMoney(amount);
        if (!amountMinor || amountMinor <= 0) return setWrong(amountProblem(amount, "Enter an amount above zero"));
        setWrong("");
        save.mutate({ entryId: id, accountId: account, amountMinor, paidOn: on, payee: shop, visibility: defaults.defaultVisibility }, { onSuccess: onClose });
      }}
      after={
        <div className="stack">
          <div className="row">
            <button type="button" className="small" onClick={() => { setThere(!there); setWrong(""); }}>{there ? "Enter it new" : "It is already in the ledger"}</button>
            {line && line.state !== "bought" && <button type="button" className="small" disabled={waiting} onClick={() => mark.mutate(undefined, { onSuccess: onClose })}>Only mark as bought</button>}
          </div>
          {p.communityId && <p className="muted small">{seenHint}</p>}
        </div>
      }>
      {line && line.planned.length > 0 && (
        <p className="warn small">Planned for this: {line.planned.map((x) => `${money(x.minor, p.currency)} on ${date(x.nextDue)}`).join(", ")}. If this is that payment, <Link to="/planned">pay it under Planned</Link>, so that it isn't expected twice.</p>
      )}
      {there ? <PickEntry project={p} near={parseMoney(amount)} shop={shop} chosen={entry} onChoose={setEntry} />
        : none ? <p className="warn">You have no account in {p.currency} to pay from. Entries of a project are in its currency.</p> : (
        <>
          <div className="fields">
            <Field label="Amount"><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required placeholder="0,00" /></Field>
            <Field label="Account"><select value={account} onChange={(e) => setPicked(e.target.value)} required>{accounts.list.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
            <Field label="Day"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
            <Field label="Shop"><ContactInput value={shop} onChange={setShop} placeholder="Search or type a name" /></Field>
          </div>
          <p className="muted small">This adds an expense to your ledger.</p>
        </>
      )}
      {!line && lines.length > 0 && <Field label="For"><select value={lineId} onChange={(e) => setLineId(e.target.value)}><option value="">Not in the estimate</option>{lines.map((l) => <option key={l.id} value={l.id}>{l.text}</option>)}</select></Field>}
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
      <div className="fields"><Field label="Search your entries" wide><input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Shop, amount or account" /></Field></div>
      <fieldset className="plain choices">
        <legend className="muted small">{words.length ? "Found" : near ? "Likely ones first" : "Newest first"}</legend>
        {rows.map((c) => (
          <label key={c.id} className="check">
            <input type="radio" name="entry" checked={chosen === c.id} onChange={() => onChoose(c.id)} />
            <span className="what"><b>{c.contact ?? c.account}</b><span className="muted small">{date(c.occurredOn)}{c.contact && ` · ${c.account}`}</span></span>
            <b className="num">{money(signed(c), p.currency)}</b>
          </label>
        ))}
        {rows.length === 0 && <p className="muted">{all.length === 0 ? `You have no entries in ${p.currency} that aren't in a project yet.` : "Nothing found."}</p>}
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
    <PanelForm title="Edit line" onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error ?? remove.error} deleting={remove.isPending}
      onDelete={() => window.confirm(`Delete ${line.text}?`) && remove.mutate(undefined, { onSuccess: onClose })}
      after={<div className="stack"><NextSteps line={line} project={p} /><Attached kind="project-line" id={line.id} community={p.communityId} /></div>}
      onSubmit={() => {
        const unitPriceMinor = price.trim() ? parseMoney(price) : null;
        if (price.trim() && unitPriceMinor === null) return setWrong(amountProblem(price, "Enter the price as an amount, e.g. 12,50"));
        const count = quantity(qty);
        if (count === null) return setWrong("Enter a quantity above zero");
        setWrong("");
        save.mutate({ sectionId: section, text, qty: count, unit: unit || null, unitPriceMinor, contact: contact || null, link: link.trim() || null, note: note || null, state: line.state }, { onSuccess: onClose });
      }}>
      <div className="fields">
        <Field label="What is needed" wide><input value={text} onChange={(e) => setText(e.target.value)} maxLength={300} required /></Field>
        <Field label="Quantity"><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} required /></Field>
        <Field label="Unit"><input value={unit} onChange={(e) => setUnit(e.target.value)} maxLength={20} placeholder="pcs, m², h" /></Field>
        {line.offers.length === 0 && <Field label="Price each"><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder="Not known yet" /></Field>}
        {sections.length > 1 && <Field label="Section"><select value={section} onChange={(e) => setSection(e.target.value)}>{sections.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}</select></Field>}
        <Field label="Contact"><ContactInput value={contact} onChange={setContact} placeholder="Search or type a name" /></Field>
        <Field label="Link" wide><input type="url" value={link} onChange={(e) => setLink(e.target.value)} placeholder="https://" /></Field>
        <Field label="Note" wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} /></Field>
      </div>
      {line.offers.length > 0 && <p className="muted small">The price is that of the chosen offer. The arrow in front of the line shows the offers.</p>}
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
        <summary>Plan a payment</summary>
        <div className="stack">
          {line.planned.length > 0 && <p className="small">Already planned: {line.planned.map((x) => `${money(x.minor, p.currency)} on ${date(x.nextDue)}`).join(", ")}. <Link to="/planned">Planned costs</Link></p>}
          <div className="fields">
            <Field label="Amount to pay"><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} placeholder="0,00" /></Field>
            <Field label="Due on"><input type="date" value={due} onChange={(e) => setDue(e.target.value)} /></Field>
            <Field label="Pay from"><select value={account} onChange={(e) => setAccount(e.target.value)}>
              <option value="">Decide later</option>{accounts.list.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
            </select></Field>
            <button type="button" disabled={plan.isPending || !due} onClick={() => {
              const amountMinor = parseMoney(amount);
              if (!amountMinor || amountMinor <= 0) return setWrong(amountProblem(amount, "Enter an amount above zero"));
              setWrong("");
              plan.mutate({ dueOn: due, amountMinor, accountId: account || null }, { onSuccess: () => setAmount("") });
            }}>Add to planned costs</button>
          </div>
          <p className="muted small">When it is paid there, it counts as spending of this project.</p>
          {wrong && <p className="error">{wrong}</p>}
          <ErrorText error={plan.error} />
        </div>
      </details>
      {mine.length > 0 && !onList && line.state !== "bought" && (
        <details>
          <summary>Put on another purchase list</summary>
          <div className="fields">
            <Field label="Purchase list"><select value={list} onChange={(e) => setList(e.target.value)}>
              <option value="">General</option>{mine.map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select></Field>
            <button type="button" disabled={buy.isPending} onClick={() => buy.mutate({ listId: list || null })}>Add to the list</button>
          </div>
          <ErrorText error={buy.error} />
        </details>
      )}
    </>
  );
}
