import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate } from "react-router";
import { api, type Project } from "../api";
import { CurrencySelect } from "../CurrencySelect";
import { amountProblem, date, minorToInput, money, parseMoney } from "../format";
import { createIn, saveIn, startHome } from "../home";
import { Icon } from "../icons";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";

export const statusNames = { planning: "Planning", active: "In progress", done: "Finished" };
export const statusChips = { planning: "chip amber", active: "chip green", done: "chip" };

/** Something bigger to plan: a renovation, a wedding, a holiday. One tile each. */
export function Projects() {
  const go = useNavigate();
  const projects = useQuery({ queryKey: ["projects"], queryFn: () => api.get<Project[]>("/api/projects") });
  const [adding, setAdding] = useState(false);
  const home = useHomeName();
  return (
    <main className="page">
      <div className="head"><h1>Projects</h1><button className="primary" onClick={() => setAdding(true)}><Icon name="plus" size={18} />New project</button></div>
      <p className="muted">Estimate what something bigger will cost before you spend the money: a renovation, a wedding, a holiday. Then follow what is really spent. An estimate never changes your accounts.</p>
      {adding && <ProjectForm project={null} onClose={() => setAdding(false)} onSaved={(id) => go(`/projects/${id}`)} />}
      <ErrorText error={projects.error} />
      {projects.isLoading ? <Loading /> : projects.data?.length ? (
        <div className="cards tiles">
          {projects.data.map((p) => (
            <Link key={p.id} to={`/projects/${p.id}`} className={`card${p.status === "done" ? " finished" : ""}`} aria-label={`Open ${p.name}`}>
              <span className="head"><b><Icon name="projects" />{p.name}</b><span className={statusChips[p.status]}>{statusNames[p.status]}</span></span>
              <span className="muted small">{p.endsOn ? `By ${date(p.endsOn)} · ` : ""}{home(p)}</span>
              <span className="facts">
                <span><span className="muted">Budget</span><b className="num">{money(p.budgetMinor, p.currency)}</b></span>
                <span><span className="muted">Forecast with reserve</span><b className="num">{money(p.withReserveMinor, p.currency)}</b></span>
                <span><span className="muted">Spent</span><b className="num">{money(p.spentMinor, p.currency)}</b></span>
                <Left project={p} />
              </span>
            </Link>
          ))}
        </div>
      ) : !adding && <Empty>No projects yet.</Empty>}
    </main>
  );
}

/** Budget minus the forecast with its reserve: what would be left, or missing. */
export function Left({ project: p }: { project: Project }) {
  const left = p.budgetMinor === null ? null : p.budgetMinor - p.withReserveMinor;
  return <span><span className="muted">{left !== null && left < 0 ? "Over budget" : "Left of the budget"}</span><b className={`num${left !== null && left < 0 ? " neg" : ""}`}>{left === null ? "—" : money(Math.abs(left), p.currency)}</b></span>;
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
    <form className="card" aria-label={project ? "Edit project" : "New project"} onSubmit={(e) => {
      e.preventDefault();
      const budgetMinor = budget.trim() ? parseMoney(budget) : null;
      const reservePercent = parseFloat(reserve.replace(",", ".") || "0");
      if (budget.trim() && (budgetMinor === null || budgetMinor < 0)) return setWrong(amountProblem(budget, "Enter the budget as an amount, e.g. 5000"));
      if (!(reservePercent >= 0 && reservePercent <= 100)) return setWrong("The reserve is between 0 and 100 %");
      setWrong("");
      save.mutate({ name, budgetMinor, currency, reservePercent, startsOn: starts || null, endsOn: ends || null, note: note || null, status: project?.status ?? "planning" }, { onSuccess: onSaved });
    }}>
      <h3>{project ? "Edit project" : "New project"}</h3>
      <div className="fields">
        <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus placeholder="Kitchen renovation" /></Field>
        <Field label="Budget"><input inputMode="decimal" value={budget} onChange={(e) => setBudget(e.target.value)} placeholder="Not set" /></Field>
        <Field label="Currency"><CurrencySelect value={currency} onChange={setCurrency} /></Field>
        <Field label="Reserve in %"><input inputMode="decimal" value={reserve} onChange={(e) => setReserve(e.target.value)} /></Field>
        <Field label="Start"><input type="date" value={starts} onChange={(e) => setStarts(e.target.value)} /></Field>
        <Field label="Finished by"><input type="date" value={ends} onChange={(e) => setEnds(e.target.value)} /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={project} />
        <Field label="Note" wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} /></Field>
      </div>
      <div className="row"><button className="primary" disabled={save.isPending}>Save</button><button type="button" onClick={onClose}>Cancel</button></div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={save.error} />
    </form>
  );
}
