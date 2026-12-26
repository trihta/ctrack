import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate } from "react-router";
import { api, type Project } from "../api";
import { BudgetBar } from "../budget";
import { CurrencySelect } from "../CurrencySelect";
import { amountProblem, date, minorToInput, money, parseMoney } from "../format";
import { createIn, saveIn, startHome } from "../home";
import { Icon } from "../icons";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";
import { t } from "../t";

export const statusNames = { planning: t("Planning"), active: t("In progress"), done: t("Finished") };
export const statusChips = { planning: "chip amber", active: "chip green", done: "chip" };

/** Payments that couldn't be converted are in no total, so every place with a total says so. */
export const unratedText = (n: number) => (n === 1 ? t("Totals are incomplete: one payment has no exchange rate and is not included.") : t("Totals are incomplete: {0} payments have no exchange rate and are not included.", n));

/** Something bigger to plan: a renovation, a wedding, a holiday. One tile each. */
export function Projects() {
  const go = useNavigate();
  const projects = useQuery({ queryKey: ["projects"], queryFn: () => api.get<Project[]>("/api/projects") });
  const [adding, setAdding] = useState(false);
  const home = useHomeName();
  const { shown, pages } = usePages(projects.data ?? []);
  const io = useImportExport()({ list: "projects", ids: (projects.data ?? []).map((p) => p.id) });
  const close = () => setAdding(false);
  return (
    <main className="page">
      <PageHead title={t("Projects")}>{io.button}<NewButton onClick={() => setAdding(true)}>{t("New project")}</NewButton></PageHead>
      <Split {...io.split({ id: "new", onClose: close, panel: adding && <ProjectForm project={null} onClose={close} onSaved={(id) => go(`/projects/${id}`)} /> })}>
      <p className="muted">{t("Estimate the cost of larger undertakings such as a renovation, a wedding or a holiday, and track the actual spending. An estimate does not change your accounts.")}</p>
      <ErrorText error={projects.error} />
      {projects.isLoading ? <Loading /> : shown.length ? (<>
        <div className="cards tiles">
          {shown.map((p) => (
            <Link key={p.id} to={`/projects/${p.id}`} className={`card${p.status === "done" ? " finished" : ""}`} aria-label={t("Open {0}", p.name)}>
              <span className="head"><b><Icon name="projects" />{p.name}</b><span className={statusChips[p.status]}>{statusNames[p.status]}</span></span>
              <span className="muted small">{p.endsOn ? t("By {0} · ", date(p.endsOn)) : ""}{home(p)}</span>
              <span className="facts">
                <span><span className="muted">{t("Budget")}</span><b className="num">{money(p.budgetMinor, p.currency)}</b></span>
                <span><span className="muted">{t("Expected total")}</span><b className="num">{money(p.withReserveMinor, p.currency)}</b></span>
                <span><span className="muted">{t("Paid so far")}</span><b className="num">{money(p.spentMinor, p.currency)}</b></span>
                <Left project={p} />
              </span>
              <BudgetBar project={p} />
              {p.unrated > 0 && <span className="warn small">{unratedText(p.unrated)}</span>}
              {p.unpriced > 0 && <span className="muted small">{p.unpriced === 1 ? t("One line has no price yet.") : t("{0} lines have no price yet.", p.unpriced)}</span>}
            </Link>
          ))}
        </div>
        <Pager pages={pages} of="projects" /></>
      ) : <Empty>{t("No projects yet. Add your first project, e.g. a renovation or a holiday.")}</Empty>}
      </Split>
    </main>
  );
}

/** Budget minus the forecast with its reserve: what would be left, or missing. */
export function Left({ project: p }: { project: Project }) {
  const left = p.budgetMinor === null ? null : p.budgetMinor - p.withReserveMinor;
  return <span><span className="muted">{left !== null && left < 0 ? t("Over budget") : t("Remaining budget")}</span><b className={`num${left !== null && left < 0 ? " neg" : ""}`}>{left === null ? "—" : money(Math.abs(left), p.currency)}</b></span>;
}

export function ProjectForm({ project, onClose, onSaved }: { project: Project | null; onClose: () => void; onSaved: (id: string) => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(project?.name ?? "");
  const [budget, setBudget] = useState(minorToInput(project?.budgetMinor));
  const [currency, setCurrency] = useState(project?.currency ?? defaults.defaultCurrency);
  const [reserve, setReserve] = useState(String(project?.reservePercent ?? 10));
  const [starts, setStarts] = useState(project?.startsOn ?? "");
  const [ends, setEnds] = useState(project?.endsOn ?? "");
  const [note, setNote] = useState(project?.note ?? "");
  const [community, setCommunity] = useState(startHome(project, defaults.defaultCommunityId));
  const [wrong, setWrong] = useState("");
  const save = useAction((b: object) => (project ? saveIn("project", `/api/projects/${project.id}`, project.id, b, community, project) : createIn("project", "/api/projects", b, community)), [["projects"]]);
  return (
    <PanelForm title={project ? t("Edit project") : t("New project")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error} onSubmit={() => {
      const budgetMinor = budget.trim() ? parseMoney(budget) : null;
      const reservePercent = parseFloat(reserve.replace(",", ".") || "0");
      if (budget.trim() && (budgetMinor === null || budgetMinor < 0)) return setWrong(amountProblem(budget, t("Enter the budget as an amount, e.g. 5000")));
      if (!(reservePercent >= 0 && reservePercent <= 100)) return setWrong(t("The reserve must be between 0 and 100 %"));
      setWrong("");
      save.mutate({ name, budgetMinor, currency, reservePercent, startsOn: starts || null, endsOn: ends || null, note: note || null, status: project?.status ?? "planning" }, { onSuccess: onSaved });
    }}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus placeholder={t("Kitchen renovation")} /></Field>
        <Field label={t("Budget")}><input inputMode="decimal" value={budget} onChange={(e) => setBudget(e.target.value)} placeholder={t("Not set")} /></Field>
        <Field label={t("Currency")}><CurrencySelect value={currency} onChange={setCurrency} /></Field>
        <Field label={t("Reserve in %")}><input inputMode="decimal" value={reserve} onChange={(e) => setReserve(e.target.value)} /></Field>
        <Field label={t("Start")}><input type="date" value={starts} onChange={(e) => setStarts(e.target.value)} /></Field>
        <Field label={t("Target date")}><input type="date" value={ends} onChange={(e) => setEnds(e.target.value)} /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={project} />
        <Field label={t("Note")} wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} /></Field>
      </div>
    </PanelForm>
  );
}
