import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { api, type Project, type ProjectDetail, type ProjectLine, type ProjectSpending } from "../api";
import { BudgetBar } from "../budget";
import { Attached } from "../documents";
import { date, decimal, money, today } from "../format";
import { Icon } from "../icons";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { PageHead, Split } from "../panel";
import { ErrorText, Field, Loading, useAction } from "../ui";
import { BuyForm, LineForm, seenHint, useAssign } from "./ProjectForms";
import { SectionCard, type Section } from "./ProjectLines";
import { ProjectForm, statusChips, statusNames } from "./Projects";

/** What is in the side panel: the project itself, a line, or a purchase (of a line, or of none). */
type Open = { form: "project" | "spending" } | { form: "line" | "buy"; line: string };

export function ProjectPage() {
  const { id } = useParams();
  const go = useNavigate();
  const detail = useQuery({ queryKey: ["projects", id], queryFn: () => api.get<ProjectDetail>(`/api/projects/${id}`) });
  const keys = [["projects"]];
  const [open, setOpen] = useState<Open | null>(null);
  const close = () => setOpen(null);
  const status = useAction((state: Project["status"]) => api.put(`/api/projects/${id}/status`, { state }), keys);
  const remove = useAction(() => api.del(`/api/projects/${id}`), []);
  const order = useAction((ids: string[]) => api.put(`/api/projects/${id}/sections/order`, { ids }), keys);
  const importExport = useImportExport();

  if (detail.isLoading) return <main className="page"><Loading /></main>;
  if (!detail.data) return <main className="page"><h1>Project not found</h1><p><Link to="/projects">All projects</Link></p></main>;
  const { project: p, sections, lines, spending, lastList } = detail.data;
  const canEdit = p.canEdit && p.status !== "done";
  const chosen = open && "line" in open ? lines.find((l) => l.id === open.line) : undefined;
  const io = importExport({ list: "project-lines", ids: lines.map((l) => l.id), into: p.id, canImport: canEdit });
  const panel = () => {
    if (!open || !canEdit) return null;
    if (open.form === "project") return <ProjectForm project={p} onClose={close} onSaved={close} />;
    if (open.form === "spending") return <BuyForm project={p} lines={lines} onClose={close} />;
    if (!chosen) return null; // deleted meanwhile
    return open.form === "line" ? <LineForm line={chosen} project={p} sections={sections} onClose={close} /> : <BuyForm project={p} line={chosen} lines={lines} onClose={close} />;
  };

  return (
    <main className="page">
      <p className="small"><Link to="/projects">Projects</Link></p>
      <PageHead title={<>{p.name} <span className={statusChips[p.status]}>{statusNames[p.status]}</span></>}>
        {p.canDelete && <button type="button" className="danger" disabled={remove.isPending} onClick={() => window.confirm(`Delete ${p.name} with its estimate? This can't be undone.`) && remove.mutate(undefined, { onSuccess: () => go("/projects") })}>Delete</button>}
        {io.button}
        {canEdit && <button type="button" onClick={() => setOpen({ form: "project" })}>Edit</button>}
        {p.canEdit && p.status === "planning" && <button type="button" disabled={status.isPending} onClick={() => status.mutate("active")}>Start</button>}
        {p.canEdit && p.status === "active" && <button type="button" disabled={status.isPending} onClick={() => status.mutate("done")}>Finish</button>}
        {p.canEdit && p.status === "done" && <button type="button" disabled={status.isPending} onClick={() => status.mutate("active")}>Open again</button>}
      </PageHead>
      <Split {...io.split({ id: open ? `${open.form} ${chosen?.id ?? ""}` : "", onClose: close, panel: panel() })}>
        {(p.startsOn || p.endsOn || p.note) && <p className="muted">{[p.startsOn && `From ${date(p.startsOn)}`, p.endsOn && `by ${date(p.endsOn)}`].filter(Boolean).join(", ")}{(p.startsOn || p.endsOn) && p.note ? ". " : ""}{p.note}</p>}
        <ErrorText error={status.error ?? remove.error ?? order.error} />
        <Figures project={p} onBudget={canEdit ? () => setOpen({ form: "project" }) : undefined} />
        <div className="sections">
          {sections.map((s, i) => (
            <SectionCard key={s.id} project={p} section={s} lines={lines.filter((l) => l.sectionId === s.id)} spending={spending} lastList={lastList} canEdit={canEdit} open={chosen?.id ?? null}
              onEdit={(line) => setOpen({ form: "line", line })} onBuy={(line) => setOpen({ form: "buy", line })} only={sections.length === 1}
              up={i > 0 ? () => order.mutate(swap(sections, i, i - 1)) : undefined} down={i < sections.length - 1 ? () => order.mutate(swap(sections, i, i + 1)) : undefined} />
          ))}
          {canEdit && <NewSection project={p.id} />}
        </div>
        <Spending project={p} lines={lines} spending={spending} canEdit={canEdit} onAdd={() => setOpen({ form: "spending" })} />
        <Attached kind="project" id={p.id} community={p.communityId} />
      </Split>
    </main>
  );
}

/** Few figures at first sight, how the budget stands, and the rest for who wants to know. */
function Figures({ project: p, onBudget }: { project: Project; onBudget?: () => void }) {
  const left = p.budgetMinor === null ? null : p.budgetMinor - p.withReserveMinor;
  const m = (minor: number) => money(minor, p.currency);
  return (
    <div className="stack">
      <div className="stats figures">
        <div><span>Budget</span>{p.budgetMinor === null && onBudget ? <button type="button" className="linklike" onClick={onBudget}>Set a budget</button> : <b>{money(p.budgetMinor, p.currency)}</b>}</div>
        <div><span>Estimate</span><b>{m(p.chosenMinor)}</b></div>
        <div><span>Committed</span><b>{m(p.committedMinor)}</b><span>{m(p.spentMinor)} paid so far{p.aheadMinor !== 0 && `, ${m(p.aheadMinor)} dated ahead`}</span></div>
        <div><span>Expected in the end</span><b>{m(p.withReserveMinor)}</b>{p.withReserveMinor !== p.forecastMinor && <span>with {decimal(p.reservePercent)} % reserve</span>}</div>
        {left !== null && <div><span>{left < 0 ? "Over budget" : "Left"}</span><b className={left < 0 ? "neg" : undefined}>{m(Math.abs(left))}</b></div>}
      </div>
      <BudgetBar project={p} />
      {p.unpriced > 0 && <p className="warn">{p.unpriced === 1 ? "One line has" : `${p.unpriced} lines have`} no price yet, so the real cost will be higher.</p>}
      <details>
        <summary className="muted">More figures</summary>
        <p className="totals">
          <span>Cheapest offers <b>{m(p.lowMinor)}</b></span><span>Most expensive offers <b>{m(p.highMinor)}</b></span><span>Expected without reserve <b>{m(p.forecastMinor)}</b></span>
        </p>
        <p className="muted small">Committed is what is decided or bought: what was really paid once a line is bought, and its price until then. Expected adds what is still open, and a reserve on that part for surprises.</p>
      </details>
    </div>
  );
}

const swap = (sections: Section[], a: number, b: number) => {
  const ids = sections.map((s) => s.id);
  [ids[a], ids[b]] = [ids[b], ids[a]];
  return ids;
};

function NewSection({ project }: { project: string }) {
  const [name, setName] = useState<string | null>(null);
  const add = useAction((b: object) => api.post(`/api/projects/${project}/sections`, b), [["projects"]]);
  if (name === null) return <button type="button" className="start" onClick={() => setName("")}><Icon name="plus" size={18} />Add section</button>;
  return (
    <form className="fields" aria-label="New section" onSubmit={(e) => { e.preventDefault(); add.mutate({ name }, { onSuccess: () => setName(null) }); }}>
      <Field label="New section" wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus placeholder="Electrics" /></Field>
      <button className="primary" disabled={add.isPending}>Add</button>
      <button type="button" onClick={() => setName(null)}>Cancel</button>
      <ErrorText error={add.error} />
    </form>
  );
}

/** What was really spent. */
function Spending({ project: p, lines, spending, canEdit, onAdd }: { project: Project; lines: ProjectLine[]; spending: ProjectSpending[]; canEdit: boolean; onAdd: () => void }) {
  const { shown, pages } = usePages(spending);
  const put = useAssign(p);
  const name = (id: string | null) => lines.find((l) => l.id === id)?.text;
  return (
    <section className="section" aria-label="Spending" id="spending">
      <header><h2>Spending</h2><span className="row"><b className="num">{money(p.spentMinor, p.currency)}</b>{canEdit && <button type="button" className="small" onClick={onAdd}><Icon name="plus" size={16} />Other spending</button>}</span></header>
      {spending.length ? (
        <div className="scroll">
          <table>
            <thead><tr><th>Date</th><th>Contact</th><th>For</th><th className="hide-sm">Account</th><th className="num">Amount</th><th /></tr></thead>
            <tbody>
              {shown.map((s) => (
                <tr key={s.entryId}>
                  <td className="nowrap">{date(s.occurredOn)}{s.occurredOn > today() && <div className="warn small">Dated ahead</div>}</td>
                  <td>{s.detailsHidden ? <i className="muted">Private entry by {s.recordedBy}</i> : <b>{s.contact ?? s.category ?? "—"}</b>}</td>
                  <td>{canEdit && s.mine ? (
                    <select aria-label={`What ${s.contact ?? "the entry"} of ${date(s.occurredOn)} was for`} value={s.lineId ?? ""} onChange={(e) => put.mutate({ id: s.entryId, lineId: e.target.value || null })}>
                      <option value="">Not in the estimate</option>{lines.map((l) => <option key={l.id} value={l.id}>{l.text}</option>)}
                    </select>
                  ) : name(s.lineId) ?? <span className="muted">Not in the estimate</span>}</td>
                  <td className="hide-sm">{s.account ?? "—"}</td>
                  <td className="num">{money(s.minor, p.currency)}</td>
                  <td>{(canEdit || s.mine) && <button type="button" className="icon" aria-label={`Take ${s.contact ?? "the entry"} of ${date(s.occurredOn)} out of the project`} title="Take it out of the project. It stays in the ledger." onClick={() => put.mutate({ id: s.entryId, out: true })}><Icon name="close" size={16} /></button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : <p className="muted">Nothing yet. Press Bought on a line, or choose the project when you add an entry or a receipt.</p>}
      <Pager pages={pages} of="spending" />
      {p.communityId && canEdit && spending.length > 0 && <p className="muted small">{seenHint}</p>}
      <ErrorText error={put.error} />
    </section>
  );
}
