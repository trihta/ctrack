import { Choose } from "../Choose";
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
import { ErrorText, Field, Loading, useAction, useRemoval } from "../ui";
import { BuyForm, LineForm, seenHint, useAssign } from "./ProjectForms";
import { SectionCard, type Section, unitPrice } from "./ProjectLines";
import { ProjectForm, statusChips, statusNames, unratedText } from "./Projects";
import { t, tx } from "../t";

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
  const remove = useRemoval(() => api.del(`/api/projects/${id}`), "projects", [["entries"], ["planned"], ["shopping"]]);
  const order = useAction((ids: string[]) => api.put(`/api/projects/${id}/sections/order`, { ids }), keys);
  const importExport = useImportExport();

  if (detail.isLoading) return <main className="page"><Loading /></main>;
  if (!detail.data) return <main className="page"><h1>{t("Project not found")}</h1><p><Link to="/projects">{t("All projects")}</Link></p></main>;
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
      <p className="small"><Link to="/projects">{t("Projects")}</Link></p>
      <PageHead title={<>{p.name} <span className={statusChips[p.status]}>{statusNames[p.status]}</span></>}>
        {p.canDelete && <button type="button" className="danger" disabled={remove.isPending} onClick={() => window.confirm(t("Delete {0} and its estimate? This action cannot be undone.", p.name)) && remove.mutate(undefined, { onSuccess: () => go("/projects") })}>{t("Delete")}</button>}
        {io.button}
        {canEdit && <button type="button" onClick={() => setOpen({ form: "project" })}>{t("Edit")}</button>}
        {p.canEdit && p.status === "planning" && <button type="button" disabled={status.isPending} onClick={() => status.mutate("active")}>{t("Start")}</button>}
        {p.canEdit && p.status === "active" && <button type="button" disabled={status.isPending} onClick={() => status.mutate("done")}>{t("Finish")}</button>}
        {p.canEdit && p.status === "done" && <button type="button" disabled={status.isPending} onClick={() => status.mutate("active")}>{t("Reopen")}</button>}
      </PageHead>
      <Split {...io.split({ id: open ? `${open.form} ${chosen?.id ?? ""}` : "", onClose: close, panel: panel() })}>
        {(p.startsOn || p.endsOn || p.note) && <p className="muted">{[p.startsOn && t("From {0}", date(p.startsOn)), p.endsOn && t("by {0}", date(p.endsOn))].filter(Boolean).join(", ")}{(p.startsOn || p.endsOn) && p.note ? ". " : ""}{p.note}</p>}
        <ErrorText error={status.error ?? remove.error ?? order.error} />
        <Figures project={p} mixed={lines.some((l) => unitPrice(l).minor !== null && unitPrice(l).currency !== p.currency) || spending.some((s) => s.currency !== p.currency)} onBudget={canEdit ? () => setOpen({ form: "project" }) : undefined} />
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
function Figures({ project: p, mixed, onBudget }: { project: Project; /** Something in it is in another currency. */ mixed: boolean; onBudget?: () => void }) {
  const left = p.budgetMinor === null ? null : p.budgetMinor - p.withReserveMinor;
  const m = (minor: number) => money(minor, p.currency);
  return (
    <div className="stack">
      <div className="stats figures">
        <div><span>{t("Budget")}</span>{p.budgetMinor === null && onBudget ? <button type="button" className="linklike" onClick={onBudget}>{t("Set a budget")}</button> : <b>{money(p.budgetMinor, p.currency)}</b>}</div>
        <div><span>{t("Estimate")}</span><b>{m(p.chosenMinor)}</b></div>
        <div><span>{t("Committed")}</span><b>{m(p.committedMinor)}</b><span>{tx("{0} paid so far{1}", m(p.spentMinor), p.aheadMinor !== 0 && t(", {0} dated ahead", m(p.aheadMinor)))}</span></div>
        <div><span>{t("Expected total")}</span><b>{m(p.withReserveMinor)}</b>{p.withReserveMinor !== p.forecastMinor && <span>{tx("with {0} % reserve", decimal(p.reservePercent))}</span>}</div>
        {left !== null && <div><span>{left < 0 ? t("Over budget") : t("Remaining")}</span><b className={left < 0 ? "neg" : undefined}>{m(Math.abs(left))}</b></div>}
      </div>
      <BudgetBar project={p} />
      {mixed && <p className="muted small">{t("Amounts in other currencies are converted to {0}: planned amounts at the latest reference rate, payments at the rate of their date.", p.currency)}</p>}
      {p.unrated > 0 && <p className="warn">{unratedText(p.unrated)}</p>}
      {p.unpriced > 0 && <p className="warn">{p.unpriced === 1 ? t("One line has no price yet. The actual cost will be higher.") : t("{0} lines have no price yet. The actual cost will be higher.", p.unpriced)}</p>}
      <details>
        <summary className="muted">{t("More details")}</summary>
        <p className="totals">
          <span>{tx("Lowest offers {0}", <b>{m(p.lowMinor)}</b>)}</span><span>{tx("Highest offers {0}", <b>{m(p.highMinor)}</b>)}</span><span>{tx("Expected without reserve {0}", <b>{m(p.forecastMinor)}</b>)}</span>
        </p>
        <p className="muted small">{t("Committed amounts are those decided on or purchased: the amount paid for purchased lines, and the price for all others. Expected amounts also include open lines and a reserve for unforeseen costs.")}</p>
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
  if (name === null) return <button type="button" className="start" onClick={() => setName("")}><Icon name="plus" size={18} />{t("Add section")}</button>;
  return (
    <form className="fields" aria-label={t("New section")} onSubmit={(e) => { e.preventDefault(); add.mutate({ name }, { onSuccess: () => setName(null) }); }}>
      <Field label={t("New section")} wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus placeholder={t("Electrics")} /></Field>
      <button className="primary" disabled={add.isPending}>{t("Add")}</button>
      <button type="button" onClick={() => setName(null)}>{t("Cancel")}</button>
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
    <section className="section" aria-label={t("Spending")} id="spending">
      <header><h2>{t("Spending")}</h2><span className="row"><b className="num">{money(p.spentMinor, p.currency)}</b>{canEdit && <button type="button" className="small" onClick={onAdd}><Icon name="plus" size={16} />{t("Other spending")}</button>}</span></header>
      {spending.length ? (
        <div className="scroll">
          <table>
            <thead><tr><th>{t("Date")}</th><th>{t("Contact")}</th><th>{t("For")}</th><th className="hide-sm">{t("Account")}</th><th className="num">{t("Amount")}</th><th /></tr></thead>
            <tbody>
              {shown.map((s) => (
                <tr key={s.entryId}>
                  <td className="nowrap">{date(s.occurredOn)}{s.occurredOn > today() && <div className="warn small">{t("Dated ahead")}</div>}</td>
                  <td>{s.detailsHidden ? <i className="muted">{tx("Private entry by {0}", s.recordedBy)}</i> : <b>{s.contact ?? s.category ?? "—"}</b>}</td>
                  <td>{canEdit && s.mine ? (
                    <Choose aria-label={t("Purpose of {0} of {1}", s.contact ?? t("the entry"), date(s.occurredOn))} value={s.lineId ?? ""} onChange={(e) => put.mutate({ id: s.entryId, lineId: e.target.value || null })}>
                      <option value="">{t("Not in the estimate")}</option>{lines.map((l) => <option key={l.id} value={l.id}>{l.text}</option>)}
                    </Choose>
                  ) : name(s.lineId) ?? <span className="muted">{t("Not in the estimate")}</span>}</td>
                  <td className="hide-sm">{s.account ?? "—"}</td>
                  <td className="num">{s.minor === null ? <span className="warn">{t("No exchange rate")}</span> : money(s.minor, p.currency)}{s.currency !== p.currency && <div className="muted small">{money(s.originalMinor, s.currency)}</div>}</td>
                  <td>{(canEdit || s.mine) && <button type="button" className="icon" aria-label={t("Remove {0} of {1} from the project", s.contact ?? t("the entry"), date(s.occurredOn))} title={t("Remove from the project. The entry is kept in the ledger.")} onClick={() => put.mutate({ id: s.entryId, out: true })}><Icon name="close" size={16} /></button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : <p className="muted">{t("No spending yet. Select Bought on a line, or select the project when adding an entry or a receipt.")}</p>}
      <Pager pages={pages} of="spending" />
      {p.communityId && canEdit && spending.length > 0 && <p className="muted small">{seenHint}</p>}
      <ErrorText error={put.error} />
    </section>
  );
}
