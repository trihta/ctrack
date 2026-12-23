import { Attached } from "../documents";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { api, type Account, type Offer, type Project, type ProjectDetail, type ProjectLine, type ProjectSpending, type ShoppingList } from "../api";
import { ContactInput } from "../ContactInput";
import { amountProblem, date, decimal, minorToInput, money, parseMoney, parseQuantity as quantity, today } from "../format";
import { Icon } from "../icons";
import { useSortable } from "../sortable";
import { ErrorText, Field, Loading, useAction } from "../ui";
import { ProjectForm, statusChips, statusNames } from "./Projects";

const states = { idea: "Idea", decided: "Decided", bought: "Bought" };
type Section = ProjectDetail["sections"][number];

const lineBody = (l: ProjectLine) => ({ sectionId: l.sectionId, text: l.text, qty: l.qty, unit: l.unit, unitPriceMinor: l.unitPriceMinor, contact: l.contact, link: l.link, note: l.note, state: l.state });

export function ProjectPage() {
  const { id } = useParams();
  const go = useNavigate();
  const detail = useQuery({ queryKey: ["projects", id], queryFn: () => api.get<ProjectDetail>(`/api/projects/${id}`) });
  const keys = [["projects"]];
  const [editing, setEditing] = useState(false);
  const [open, setOpen] = useState<string | null>(null);
  const [section, setSection] = useState("");
  const status = useAction((s: Project["status"]) => {
    const p = detail.data!.project;
    return api.put(`/api/projects/${p.id}`, { name: p.name, note: p.note, currency: p.currency, budgetMinor: p.budgetMinor, reservePercent: p.reservePercent, startsOn: p.startsOn, endsOn: p.endsOn, communityId: p.communityId, status: s });
  }, keys);
  const remove = useAction(() => api.del(`/api/projects/${id}`), []);
  const addSection = useAction((name: string) => api.post(`/api/projects/${id}/sections`, { name }), keys);
  const order = useAction((ids: string[]) => api.put(`/api/projects/${id}/sections/order`, { ids }), keys);

  if (detail.isLoading) return <main className="page"><Loading /></main>;
  if (!detail.data) return <main className="page"><h1>Project not found</h1><p><Link to="/projects">All projects</Link></p></main>;
  const { project: p, sections, lines, spending } = detail.data;
  const canEdit = p.canEdit && p.status !== "done";
  const left = p.budgetMinor === null ? null : p.budgetMinor - p.withReserveMinor;
  const edited = lines.find((l) => l.id === open);

  return (
    <main className="page">
      <p className="small"><Link to="/projects">Projects</Link></p>
      <div className="head">
        <h1>{p.name} <span className={statusChips[p.status]}>{statusNames[p.status]}</span></h1>
        <span className="row">
          {p.canEdit && p.status === "planning" && <button disabled={status.isPending} onClick={() => status.mutate("active")}>Start</button>}
          {p.canEdit && p.status === "active" && <button disabled={status.isPending} onClick={() => status.mutate("done")}>Finish</button>}
          {p.canEdit && p.status === "done" && <button disabled={status.isPending} onClick={() => status.mutate("active")}>Open again</button>}
          {canEdit && <button onClick={() => setEditing(!editing)}>Edit</button>}
          {p.canDelete && <button className="danger" disabled={remove.isPending} onClick={() => window.confirm(`Delete ${p.name} with its estimate? This can't be undone.`) && remove.mutate(undefined, { onSuccess: () => go("/projects") })}>Delete</button>}
        </span>
      </div>
      {(p.startsOn || p.endsOn || p.note) && <p className="muted">{[p.startsOn && `From ${date(p.startsOn)}`, p.endsOn && `by ${date(p.endsOn)}`].filter(Boolean).join(", ")}{(p.startsOn || p.endsOn) && p.note ? ". " : ""}{p.note}</p>}
      <ErrorText error={status.error ?? remove.error ?? addSection.error ?? order.error} />
      {editing && canEdit && <ProjectForm project={p} onClose={() => setEditing(false)} onSaved={() => setEditing(false)} />}
      <div className="stats">
        <div><span>Budget</span><b>{money(p.budgetMinor, p.currency)}</b></div>
        <div><span>Estimate, as chosen</span><b>{money(p.chosenMinor, p.currency)}</b></div>
        <div><span>Spent so far</span><b>{money(p.spentMinor, p.currency)}</b></div>
        <div><span>Forecast</span><b>{money(p.forecastMinor, p.currency)}</b></div>
        <div><span>Forecast with {decimal(p.reservePercent)} % reserve</span><b>{money(p.withReserveMinor, p.currency)}</b></div>
        <div><span>{left !== null && left < 0 ? "Over budget" : "Left of the budget"}</span><b className={left !== null && left < 0 ? "neg" : undefined}>{left === null ? "—" : money(Math.abs(left), p.currency)}</b></div>
      </div>
      <p className="totals">
        <span>Cheapest offers <b>{money(p.lowMinor, p.currency)}</b></span><span>Most expensive offers <b>{money(p.highMinor, p.currency)}</b></span><span>Decided or bought <b>{money(p.decidedMinor, p.currency)}</b></span>
      </p>
      <p className="muted small">The forecast takes what was really spent on a line once it is bought, and before that the larger of estimate and spending. The reserve covers only what is still open.</p>
      {p.unpriced > 0 && <p className="warn">{p.unpriced === 1 ? "One line has" : `${p.unpriced} lines have`} no price yet, so the real cost will be higher.</p>}
      <div className="split">
        <div className="main sections">
          {sections.map((s, i) => (
            <SectionCard key={s.id} project={p} section={s} lines={lines.filter((l) => l.sectionId === s.id)} canEdit={canEdit} open={open} onOpen={setOpen} only={sections.length === 1}
              up={i > 0 ? () => order.mutate(swap(sections, i, i - 1)) : undefined} down={i < sections.length - 1 ? () => order.mutate(swap(sections, i, i + 1)) : undefined} />
          ))}
          {canEdit && (
            <form className="fields" aria-label="New section" onSubmit={(e) => { e.preventDefault(); addSection.mutate(section, { onSuccess: () => setSection("") }); }}>
              <Field label="New section" wide><input value={section} onChange={(e) => setSection(e.target.value)} maxLength={100} required placeholder="Electrics" /></Field>
              <button disabled={addSection.isPending}>Add section</button>
            </form>
          )}
        </div>
        {edited && canEdit && <LineForm key={edited.id} line={edited} project={p} sections={sections} onClose={() => setOpen(null)} />}
      </div>
      <Attached kind="project" id={p.id} community={p.communityId} />
      <Spending project={p} lines={lines} spending={spending} canEdit={canEdit} />
    </main>
  );
}

const swap = (sections: Section[], a: number, b: number) => {
  const ids = sections.map((s) => s.id);
  [ids[a], ids[b]] = [ids[b], ids[a]];
  return ids;
};

function SectionCard({ project: p, section, lines, canEdit, open, onOpen, only, up, down }: {
  project: Project; section: Section; lines: ProjectLine[]; canEdit: boolean; open: string | null; onOpen: (id: string | null) => void; only: boolean; up?: () => void; down?: () => void;
}) {
  const keys = [["projects"]];
  const [text, setText] = useState("");
  const [qty, setQty] = useState("");
  const [price, setPrice] = useState("");
  const [wrong, setWrong] = useState("");
  const add = useAction((b: object) => api.post(`/api/projects/${p.id}/lines`, b), keys);
  const rename = useAction((name: string) => api.put(`/api/project-sections/${section.id}`, { name }), keys);
  const remove = useAction(() => api.del(`/api/project-sections/${section.id}`), keys);
  const state = useAction(({ line, state }: { line: ProjectLine; state: string }) => api.put(`/api/project-lines/${line.id}`, { ...lineBody(line), state }), keys);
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
              {up && <button type="button" className="icon" aria-label={`Move ${section.name} up`} onClick={up}><span className="turn-up"><Icon name="down" size={18} /></span></button>}
              {down && <button type="button" className="icon" aria-label={`Move ${section.name} down`} onClick={down}><Icon name="down" size={18} /></button>}
              <button type="button" className="small" onClick={() => { const name = window.prompt("Name of the section", section.name)?.trim(); if (name && name !== section.name) rename.mutate(name); }}>Rename</button>
              {!only && <button type="button" className="icon" aria-label={`Delete ${section.name}`} onClick={() => (lines.length === 0 || window.confirm(`Delete ${section.name} and its ${lines.length} ${lines.length === 1 ? "line" : "lines"}?`)) && remove.mutate(undefined)}><Icon name="close" size={18} /></button>}
            </>
          )}
        </span>
      </div>
      {lines.length > 0 && (
        <ul className="lines">
          {sort.rows.map((l) => (
            <li key={l.id} data-sort={l.id} className={`${open === l.id ? "open" : ""}${sort.dragged === l.id ? " dragged" : ""}`}>
              {canEdit && lines.length > 1 ? <button type="button" className="icon grip" aria-label={`Move ${l.text}`} title="Drag, or press the arrow keys" {...sort.handle(l.id)}><Icon name="grip" size={18} /></button> : <span className="grip" />}
              <span className="what">
                {canEdit ? <button type="button" className="linklike" aria-label={`Edit ${l.text}`} onClick={() => onOpen(open === l.id ? null : l.id)}><b>{l.text}</b></button> : <b>{l.text}</b>}
                <span className="muted small">
                  {[`${decimal(l.qty)}${l.unit ? ` ${l.unit}` : ""} × ${money(l.offers.find((o) => o.chosen)?.unitPriceMinor ?? l.unitPriceMinor, p.currency)}`,
                    l.offers.length > 0 && `${l.offers.find((o) => o.chosen)?.name}, ${l.offers.length} ${l.offers.length === 1 ? "offer" : "offers"}`, l.contact].filter(Boolean).join(" · ")}
                  {l.planned.map((x) => ` · Planned ${date(x.nextDue)}: ${money(x.minor, p.currency)}`).join("")}
                  {l.toBuy.some((x) => !x.done) && ` · On the list ${l.toBuy.find((x) => !x.done)!.list}`}
                  {l.link && <> · <a href={l.link} target="_blank" rel="noopener noreferrer">Link</a></>}
                </span>
              </span>
              <select className={`state ${l.state}`} aria-label={`State of ${l.text}`} value={l.state} disabled={!canEdit || state.isPending} onChange={(e) => state.mutate({ line: l, state: e.target.value })}>
                {Object.entries(states).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
              </select>
              <span className="num total">
                <b>{l.totalMinor === null ? <span className="warn">No price</span> : money(l.totalMinor, p.currency)}</b>
                {l.spentMinor !== 0 && <span className={`small ${l.totalMinor !== null && l.spentMinor > l.totalMinor ? "neg" : "muted"}`}>Spent {money(l.spentMinor, p.currency)}</span>}
              </span>
            </li>
          ))}
        </ul>
      )}
      {canEdit && (
        <form className="fields" aria-label={`Add to ${section.name}`} onSubmit={(e) => {
          e.preventDefault();
          const unitPriceMinor = price.trim() ? parseMoney(price) : null;
          if (price.trim() && unitPriceMinor === null) return setWrong(amountProblem(price, "Enter the price as an amount, e.g. 12,50"));
          if (qty.trim() && quantity(qty) === null) return setWrong("Enter a quantity above zero");
          setWrong("");
          add.mutate({ sectionId: section.id, text, qty: quantity(qty) ?? 1, unitPriceMinor }, { onSuccess: () => { setText(""); setQty(""); setPrice(""); } });
        }}>
          <Field label="What is needed" wide><input value={text} onChange={(e) => setText(e.target.value)} maxLength={300} required placeholder="Windows" /></Field>
          <Field label="Quantity"><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} placeholder="1" /></Field>
          <Field label="Price each"><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder="Not known yet" /></Field>
          <button disabled={add.isPending}>Add</button>
        </form>
      )}
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={add.error ?? rename.error ?? remove.error ?? state.error ?? order.error} />
    </section>
  );
}

interface OfferRow { name: string; price: string; link: string; chosen: boolean }

function LineForm({ line, project, sections, onClose }: { line: ProjectLine; project: Project; sections: Section[]; onClose: () => void }) {
  const keys = [["projects"]];
  const [text, setText] = useState(line.text);
  const [section, setSection] = useState(line.sectionId);
  const [qty, setQty] = useState(decimal(line.qty));
  const [unit, setUnit] = useState(line.unit ?? "");
  const [price, setPrice] = useState(minorToInput(line.unitPriceMinor));
  const [contact, setContact] = useState(line.contact ?? "");
  const [link, setLink] = useState(line.link ?? "");
  const [note, setNote] = useState(line.note ?? "");
  const [offers, setOffers] = useState<OfferRow[]>(line.offers.map((o) => ({ name: o.name, price: minorToInput(o.unitPriceMinor), link: o.link ?? "", chosen: o.chosen })));
  const [wrong, setWrong] = useState("");
  const save = useAction(async ({ body, list }: { body: object; list: Offer[] }) => {
    await api.put(`/api/project-lines/${line.id}`, body);
    if (list.length || line.offers.length) await api.put(`/api/project-lines/${line.id}/offers`, { offers: list });
  }, keys);
  const remove = useAction(() => api.del(`/api/project-lines/${line.id}`), keys);
  const set = (i: number, change: Partial<OfferRow>) => setOffers(offers.map((o, j) => (j === i ? { ...o, ...change } : change.chosen ? { ...o, chosen: false } : o)));

  return (
    <form className="card panel" aria-label="Edit line" onSubmit={(e) => {
      e.preventDefault();
      const unitPriceMinor = price.trim() ? parseMoney(price) : null;
      if (price.trim() && unitPriceMinor === null) return setWrong(amountProblem(price, "Enter the price as an amount, e.g. 12,50"));
      const count = quantity(qty);
      if (count === null) return setWrong("Enter a quantity above zero");
      const list = offers.map((o) => ({ name: o.name.trim(), unitPriceMinor: parseMoney(o.price), link: o.link.trim() || null, chosen: o.chosen }));
      if (list.some((o) => !o.name || o.unitPriceMinor === null)) return setWrong(amountProblem(offers.find((o) => o.price.trim() && parseMoney(o.price) === null)?.price ?? "", "Every offer needs a name and a price"));
      setWrong("");
      save.mutate({ body: { sectionId: section, text, qty: count, unit: unit || null, unitPriceMinor, contact: contact || null, link: link.trim() || null, note: note || null, state: line.state }, list: list as Offer[] }, { onSuccess: onClose });
    }}>
      <div className="head"><h3>Edit line</h3><button type="button" className="icon" aria-label="Close" onClick={onClose}><Icon name="close" size={18} /></button></div>
      <div className="fields">
        <Field label="What is needed" wide><input value={text} onChange={(e) => setText(e.target.value)} maxLength={300} required /></Field>
        <Field label="Quantity"><input inputMode="decimal" value={qty} onChange={(e) => setQty(e.target.value)} required /></Field>
        <Field label="Unit"><input value={unit} onChange={(e) => setUnit(e.target.value)} maxLength={20} placeholder="pcs, m², h" /></Field>
        {offers.length === 0 && <Field label="Price each"><input inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} placeholder="Not known yet" /></Field>}
        {sections.length > 1 && <Field label="Section"><select value={section} onChange={(e) => setSection(e.target.value)}>{sections.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}</select></Field>}
        <Field label="Contact"><ContactInput value={contact} onChange={setContact} placeholder="Search or type a name" /></Field>
        <Field label="Link" wide><input type="url" value={link} onChange={(e) => setLink(e.target.value)} placeholder="https://" /></Field>
        <Field label="Note" wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} /></Field>
      </div>
      <fieldset className="offers">
        <legend>Offers to compare</legend>
        {offers.length === 0 && <p className="muted small">Add two or more to compare them. The chosen one counts in the estimate.</p>}
        {offers.map((o, i) => (
          <div key={i}>
            <input type="radio" name="chosen" checked={o.chosen} onChange={() => set(i, { chosen: true })} aria-label={`Choose offer ${i + 1}`} />
            <input value={o.name} onChange={(e) => set(i, { name: e.target.value })} aria-label={`Name of offer ${i + 1}`} placeholder="Who or what" maxLength={200} />
            <input className="qty" inputMode="decimal" value={o.price} onChange={(e) => set(i, { price: e.target.value })} aria-label={`Price of offer ${i + 1}`} placeholder={`Each, ${project.currency}`} />
            <button type="button" className="icon" aria-label={`Remove offer ${i + 1}`} onClick={() => { const rest = offers.filter((_, j) => j !== i); setOffers(o.chosen && rest.length ? rest.map((x, j) => ({ ...x, chosen: j === 0 })) : rest); }}><Icon name="close" size={16} /></button>
            <input type="url" className="link" value={o.link} onChange={(e) => set(i, { link: e.target.value })} aria-label={`Link of offer ${i + 1}`} placeholder="https:// (optional)" />
          </div>
        ))}
        <button type="button" className="small" onClick={() => setOffers([...offers, { name: "", price: offers.length === 0 ? price : "", link: "", chosen: offers.length === 0 }])}>Add offer</button>
      </fieldset>
      <div className="row">
        <button className="primary" disabled={save.isPending}>Save</button>
        <button type="button" onClick={onClose}>Cancel</button>
        <button type="button" className="danger" disabled={remove.isPending} onClick={() => window.confirm(`Delete ${line.text}?`) && remove.mutate(undefined, { onSuccess: onClose })}>Delete</button>
      </div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={save.error ?? remove.error} />
      <NextSteps line={line} project={project} />
    </form>
  );
}

/** From the estimate to real life: a payment among the planned costs, or a line on a purchase list. Saved at once, apart from the form above. */
function NextSteps({ line, project: p }: { line: ProjectLine; project: Project }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const lists = useQuery({ queryKey: ["shopping", "lists"], queryFn: () => api.get<ShoppingList[]>("/api/shopping-lists") });
  const planned = line.planned.reduce((t, x) => t + (x.minor ?? 0), 0);
  const open = Math.max(0, (line.totalMinor ?? 0) - line.spentMinor - planned);
  const [due, setDue] = useState(p.startsOn && p.startsOn > today() ? p.startsOn : today());
  const [amount, setAmount] = useState(open ? minorToInput(open) : "");
  const [account, setAccount] = useState("");
  const [list, setList] = useState("");
  const [wrong, setWrong] = useState("");
  const plan = useAction((b: object) => api.post(`/api/project-lines/${line.id}/plan`, b), [["projects"], ["planned"]]);
  const buy = useAction((b: object) => api.post(`/api/project-lines/${line.id}/purchase`, b), [["projects"], ["shopping"]]);
  const onList = line.toBuy.find((x) => !x.done);
  return (
    <>
      <fieldset className="offers">
        <legend>Plan a payment</legend>
        {line.planned.length > 0 && <p className="small">Already planned: {line.planned.map((x) => `${money(x.minor, p.currency)} on ${date(x.nextDue)}`).join(", ")}. <Link to="/planned">Planned costs</Link></p>}
        <div className="fields">
          <Field label="Amount to pay"><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} placeholder="0,00" /></Field>
          <Field label="Due on"><input type="date" value={due} onChange={(e) => setDue(e.target.value)} /></Field>
          <Field label="Pay from"><select value={account} onChange={(e) => setAccount(e.target.value)}>
            <option value="">Decide later</option>
            {accounts.data?.filter((a) => a.role !== "viewer" && a.currency === p.currency).map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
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
      </fieldset>
      <fieldset className="offers">
        <legend>Buy it</legend>
        {onList ? <p className="small">On the purchase list {onList.list}. Ticking it there marks it as bought here. <Link to="/shopping">Purchase lists</Link></p> : (
          <div className="fields">
            <Field label="Purchase list"><select value={list} onChange={(e) => setList(e.target.value)}>
              <option value="">General</option>{lists.data?.filter((l) => l.canEdit).map((l) => <option key={l.id} value={l.id}>{l.name}</option>)}
            </select></Field>
            <button type="button" disabled={buy.isPending} onClick={() => buy.mutate({ listId: list || null })}>Add to the list</button>
          </div>
        )}
        <ErrorText error={buy.error} />
      </fieldset>
    </>
  );
}

interface Candidate { id: string; occurredOn: string; kind: "expense" | "income"; amountMinor: number; contact: string | null; account: string }

/** What was really spent, and entries that can be assigned. */
function Spending({ project: p, lines, spending, canEdit }: { project: Project; lines: ProjectLine[]; spending: ProjectSpending[]; canEdit: boolean }) {
  const candidates = useQuery({ queryKey: ["projects", p.id, "candidates"], queryFn: () => api.get<Candidate[]>(`/api/projects/${p.id}/candidates`), enabled: canEdit });
  const [entry, setEntry] = useState("");
  const [line, setLine] = useState("");
  const keys = [["projects"], ["entry-project"]];
  const put = useAction(({ id, lineId, out }: { id: string; lineId?: string | null; out?: boolean }) => api.put(`/api/entries/${id}/project`, { projectId: out ? null : p.id, lineId: lineId ?? null }), keys);
  const name = (id: string | null) => lines.find((l) => l.id === id)?.text;
  return (
    <section className="section" aria-label="Spending">
      <header><h2>Spending</h2><b className="num">{money(p.spentMinor, p.currency)}</b></header>
      {spending.length ? (
        <div className="scroll">
          <table>
            <thead><tr><th>Date</th><th>Contact</th><th>For</th><th className="hide-sm">Account</th><th className="num">Amount</th><th /></tr></thead>
            <tbody>
              {spending.map((s) => (
                <tr key={s.entryId}>
                  <td className="nowrap">{date(s.occurredOn)}</td>
                  <td>{s.detailsHidden ? <i className="muted">Private entry by {s.recordedBy}</i> : <b>{s.contact ?? s.category ?? "—"}</b>}</td>
                  <td>{canEdit && s.mine ? (
                    <select aria-label={`What ${s.contact ?? "the entry"} of ${date(s.occurredOn)} was for`} value={s.lineId ?? ""} onChange={(e) => put.mutate({ id: s.entryId, lineId: e.target.value || null })}>
                      <option value="">Not in the estimate</option>{lines.map((l) => <option key={l.id} value={l.id}>{l.text}</option>)}
                    </select>
                  ) : name(s.lineId) ?? <span className="muted">Not in the estimate</span>}</td>
                  <td className="hide-sm">{s.account ?? "—"}</td>
                  <td className="num">{money(s.minor, p.currency)}</td>
                  <td>{(canEdit || s.mine) && <button type="button" className="icon" aria-label={`Take ${s.contact ?? "the entry"} of ${date(s.occurredOn)} out of the project`} onClick={() => put.mutate({ id: s.entryId, out: true })}><Icon name="close" size={16} /></button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : <p className="muted">Nothing yet. Choose the project when you add an entry or a receipt, pay a planned cost that comes from it, or assign an entry here.</p>}
      {canEdit && candidates.data && candidates.data.length > 0 && (
        <form className="fields" aria-label="Assign an entry" onSubmit={(e) => { e.preventDefault(); put.mutate({ id: entry, lineId: line || null }, { onSuccess: () => { setEntry(""); setLine(""); } }); }}>
          <Field label="Assign one of your entries" wide><select value={entry} onChange={(e) => setEntry(e.target.value)} required>
            <option value="">Choose…</option>
            {candidates.data.map((c) => <option key={c.id} value={c.id}>{date(c.occurredOn)} · {c.contact ?? c.account} · {money(c.kind === "income" ? c.amountMinor : -c.amountMinor, p.currency)}</option>)}
          </select></Field>
          <Field label="For which line"><select value={line} onChange={(e) => setLine(e.target.value)}><option value="">Not in the estimate</option>{lines.map((l) => <option key={l.id} value={l.id}>{l.text}</option>)}</select></Field>
          <button disabled={put.isPending}>Assign</button>
        </form>
      )}
      {p.communityId && canEdit && <p className="muted small">Everyone who sees this project sees the date and amount of what is assigned to it. Shop, category and account stay visible only to those who may see them anyway.</p>}
      <ErrorText error={put.error} />
    </section>
  );
}
