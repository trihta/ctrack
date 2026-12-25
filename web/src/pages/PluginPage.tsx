import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import { Link, useParams } from "react-router";
import { api } from "../api";
import { ago, amountProblem, date, decimal, minorToInput, money, parseMoney, parseQuantity } from "../format";
import { PageHead, PanelForm, Split } from "../panel";
import { say, usePlugins } from "../plugins";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";
import { language, t } from "../t";

// As in src/Ctrack.Plugins/Page.cs. The server has checked it: only these parts, only links to the plugin's own hosts.
type Tone = "muted" | "good" | "warn" | "bad";
interface Value { text?: string; minor?: number; currency?: string; number?: number; unit?: string; date?: string; at?: string; tone?: Tone }
interface Act { label: string; do?: string; form?: string; link?: string; confirm?: string; tone?: "main" | "danger"; values?: Record<string, string> }
interface FormField { name: string; label: string; kind: "text" | "long" | "number" | "money" | "date" | "choice" | "check"; value?: string; required: boolean; help?: string; choices?: { value: string; label: string }[] }
interface FormDef { id: string; title: string; submit: string; do: string; fields: FormField[]; text?: string }
interface Card { title: string; lines?: Value[]; chip?: string; chipTone?: Tone; actions?: Act[] }
interface Block {
  kind: "text" | "facts" | "cards" | "table" | "bars" | "actions" | "copy" | "steps"; title?: string; text?: string; tone?: Tone; facts?: { label: string; value: Value }[]; cards?: Card[];
  columns?: string[]; rows?: { cells: Value[]; actions?: Act[] }[]; bars?: { label: string; value: Value }[]; actions?: Act[]; steps?: Block[][]; empty?: string;
}
interface View { title: string; blocks: Block[]; main?: Act; forms?: FormDef[] }
interface Done { say: string | null; go: string | null }

const colour: Record<Tone, string> = { muted: "muted", good: "pos", warn: "warn", bad: "neg" };
const chips: Record<Tone, string> = { muted: "", good: "green", warn: "amber", bad: "red" };

/** A page of a plugin, drawn with cTrack's own parts: the plugin only describes it. docs/plugins.md */
export function PluginPage() {
  const { plugin = "", page = "" } = useParams();
  const plugins = usePlugins();
  const about = plugins.data?.find((p) => p.id === plugin && p.on);
  const at = about?.pages.find((p) => p.id === page);
  if (plugins.isLoading) return <main className="page"><Loading /></main>;
  if (!about || !at) return <main className="page"><PageHead title={t("Plugins")} /><Empty>{t("This plugin isn't switched on.")} <Link to="/settings/plugins">{t("Go to Plugins")}</Link></Empty></main>;
  return <Drawn key={`${plugin}/${page}`} plugin={plugin} page={page} name={say(at.title)} shared={at.shared} />;
}

function Drawn({ plugin, page, name, shared }: { plugin: string; page: string; name: string; shared: boolean }) {
  const [whose, setWhose] = useState("");
  const [open, setOpen] = useState<{ form: FormDef; values: Record<string, string> } | null>(null);
  const communities = useCommunities();
  const address = `/api/plugins/${plugin}/pages/${page}`;
  const view = useQuery({ queryKey: ["plugin", plugin, page, whose], queryFn: () => api.get<View>(`${address}?language=${language()}${whose && `&whose=${whose}`}`), placeholderData: keepPreviousData, staleTime: 0 });
  const act = useAction((b: { what: string; values?: Record<string, string> }) => api.post<Done>(`${address}/${b.what}?language=${language()}`, { values: b.values ?? {}, whose: whose || null }), [["plugin", plugin], ["calendar"]]);
  const close = () => { setOpen(null); act.reset(); };
  const run = (what: string, values?: Record<string, string>, then?: () => void) =>
    act.mutate({ what, values }, { onSuccess: (r) => { then?.(); if (r.go && new URL(r.go).protocol === "https:") window.location.assign(r.go); } });

  const press = (a: Act) => {
    if (a.confirm && !window.confirm(a.confirm)) return;
    const form = view.data?.forms?.find((f) => f.id === a.form);
    if (form) { act.reset(); setOpen({ form, values: a.values ?? {} }); } else if (a.do) { setOpen(null); run(a.do, a.values); }
  };
  const button = (a: Act, small = true) => {
    const cls = [small ? "small" : "", a.tone === "main" ? "primary" : a.tone === "danger" ? "danger" : ""].filter(Boolean).join(" ") || undefined;
    return a.link ? <a key={a.label} className={`btn ${cls ?? ""}`} href={a.link} target="_blank" rel="noreferrer">{a.label}</a>
      : <button key={a.label} type="button" className={cls} disabled={act.isPending} onClick={() => press(a)}>{a.label}</button>;
  };

  return (
    <main className="page">
      <PageHead title={view.data?.title ?? name}>
        {shared && !!communities.data?.length && <select aria-label={t("Belongs to")} value={whose} onChange={(e) => { close(); setWhose(e.target.value); }}>
          <option value="">{t("Only me")}</option>{communities.data.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select>}
        {view.data?.main && button(view.data.main, false)}
      </PageHead>
      <Split id={open ? `${open.form.id}:${open.values.key ?? ""}` : ""} onClose={close} panel={open && (
        <PluginForm form={open.form} start={open.values} pending={act.isPending} error={act.error} onClose={close} onSubmit={(values) => run(open.form.do, values, () => setOpen(null))} />)}>
        <ErrorText error={view.error ?? (open ? null : act.error)} />
        {act.data?.say && <p className="pos" role="status">{act.data.say}</p>}
        {view.isLoading ? <Loading /> : view.data?.blocks.map((b, i) => <Drawing key={i} block={b} button={button} />)}
      </Split>
    </main>
  );
}

function Shown({ v }: { v: Value }) {
  const text = v.minor !== undefined ? money(v.minor, v.currency) : v.number !== undefined ? `${decimal(v.number)}${v.unit ? ` ${v.unit}` : ""}` : v.date ? date(v.date) : v.at ? ago(v.at) : v.text;
  return v.tone ? <span className={colour[v.tone]}>{text}</span> : <>{text}</>;
}
const isNumber = (v: Value) => v.minor !== undefined || v.number !== undefined;

function Drawing({ block: b, button }: { block: Block; button: (a: Act) => ReactNode }) {
  const inside = part(b, button);
  return b.title ? <Section title={b.title}>{inside}</Section> : <>{inside}</>;
}

function part(b: Block, button: (a: Act) => ReactNode): ReactNode {
  const actions = b.actions?.length ? <div className="row">{b.actions.map(button)}</div> : null;
  switch (b.kind) {
    case "text": return <>{b.text!.split("\n").map((line, i) => <p key={i} className={b.tone && colour[b.tone]}>{line}</p>)}{actions}</>;
    case "copy": return <Copy text={b.text!} />;
    case "facts": return <div className="stats">{b.facts!.map((f) => <div key={f.label}><span>{f.label}</span><b><Shown v={f.value} /></b></div>)}</div>;
    case "actions": return actions;
    case "steps": return <ol className="stack steps">{b.steps!.map((s, i) => <li key={i}><div className="stack">{s.map((x, j) => <Drawing key={j} block={x} button={button} />)}</div></li>)}</ol>;
    case "cards": return b.cards!.length ? (
      <div className="cards wide-cards">{b.cards!.map((c, i) => (
        <div key={i} className="card" role="group" aria-label={c.title}>
          <div className="row between"><h3>{c.title}</h3>{c.chip && <span className={`chip ${chips[c.chipTone ?? "muted"]}`}>{c.chip}</span>}</div>
          {c.lines?.map((l, j) => <span key={j}><Shown v={l} /></span>)}
          {!!c.actions?.length && <div className="row bottom">{c.actions.map(button)}</div>}
        </div>
      ))}</div>
    ) : <Empty>{b.empty ?? t("Nothing here yet.")}</Empty>;
    case "table": {
      const numbers = b.columns!.map((_, i) => b.rows!.some((r) => isNumber(r.cells[i])));
      return b.rows!.length ? (
      <div className="plugtable" role="region" aria-label={b.title} tabIndex={0}><table>
        <thead><tr>{b.columns!.map((c, i) => <th key={i} scope="col" className={numbers[i] ? "num" : undefined}>{c}</th>)}{b.rows!.some((r) => r.actions?.length) && <th />}</tr></thead>
        <tbody>{b.rows!.map((r, i) => (
          <tr key={i}>{r.cells.map((c, j) => <td key={j} data-label={b.columns![j]} className={numbers[j] ? "num" : undefined}><Shown v={c} /></td>)}
            {b.rows!.some((x) => x.actions?.length) && <td className="acts"><div className="row">{r.actions?.map(button)}</div></td>}</tr>
        ))}</tbody>
      </table></div>
      ) : <Empty>{b.empty ?? t("Nothing here yet.")}</Empty>;
    }
    case "bars": {
      const size = (v: Value) => Math.abs(v.minor ?? v.number ?? 0);
      const most = Math.max(...b.bars!.map((x) => size(x.value)), 1e-9);
      return b.bars!.length ? <ul className="plugbars">{b.bars!.map((x, i) => (
        <li key={i}><span>{x.label}</span><i aria-hidden="true"><i style={{ width: `${(size(x.value) / most) * 100}%` }} /></i><b className="num"><Shown v={x.value} /></b></li>
      ))}</ul> : <Empty>{b.empty ?? t("Nothing here yet.")}</Empty>;
    }
  }
}

function Copy({ text }: { text: string }) {
  const [copied, setCopied] = useState(false);
  return <div className="row"><code className="wrap">{text}</code><button type="button" className="small" onClick={() => void navigator.clipboard.writeText(text).then(() => setCopied(true), () => { /* not allowed here: it can be marked by hand */ })}>{copied ? t("Copied") : t("Copy")}</button></div>;
}

/** Shows amounts and numbers the way the person writes them, and sends them the way every plugin gets them. */
function PluginForm({ form, start, pending, error, onSubmit, onClose }: { form: FormDef; start: Record<string, string>; pending: boolean; error: unknown; onSubmit: (values: Record<string, string>) => void; onClose: () => void }) {
  const first = (f: FormField) => { const v = start[f.name] ?? f.value ?? ""; return v === "" ? "" : f.kind === "money" ? minorToInput(Number(v)) : f.kind === "number" ? decimal(Number(v)) : v; };
  const [values, setValues] = useState(() => Object.fromEntries(form.fields.map((f) => [f.name, first(f)])));
  const [wrong, setWrong] = useState("");
  const set = (name: string, v: string) => setValues((old) => ({ ...old, [name]: v }));
  const submit = () => {
    const out: Record<string, string> = { ...start };
    for (const f of form.fields) {
      const v = values[f.name];
      if (f.kind === "money" && v.trim()) { const minor = parseMoney(v); if (minor === null) return setWrong(amountProblem(v)); out[f.name] = String(minor); }
      else if (f.kind === "number" && v.trim()) { const n = parseQuantity(v); if (n === null) return setWrong(t("Enter a number: {0}", f.label)); out[f.name] = String(n); }
      else out[f.name] = v;
    }
    setWrong("");
    onSubmit(out);
  };
  const input = (f: FormField) => {
    const p = { value: values[f.name], required: f.required, onChange: (e: { target: { value: string } }) => set(f.name, e.target.value) };
    return f.kind === "choice" ? <select {...p}>{!f.choices!.some((c) => c.value === "") && <option value="">{t("Choose")}</option>}{f.choices!.map((c) => <option key={c.value} value={c.value}>{c.label}</option>)}</select>
      : f.kind === "long" ? <textarea rows={4} maxLength={10_000} {...p} /> : f.kind === "date" ? <input type="date" {...p} />
        : f.kind === "money" || f.kind === "number" ? <input inputMode="decimal" {...p} /> : <input maxLength={2000} autoComplete="off" {...p} />;
  };
  return (
    <PanelForm title={form.title} submit={form.submit} onClose={onClose} pending={pending} wrong={wrong} error={error} onSubmit={submit}>
      {form.text && <p>{form.text}</p>}
      <div className="fields">
        {form.fields.map((f) => f.kind === "check"
          ? <label key={f.name} className="check"><input type="checkbox" checked={values[f.name] === "true"} onChange={(e) => set(f.name, e.target.checked ? "true" : "")} /> {f.label}</label>
          : <div key={f.name} className="wide-line stack"><Field label={f.label}>{input(f)}</Field>{f.help && <span className="muted small">{f.help}</span>}</div>)}
      </div>
    </PanelForm>
  );
}
