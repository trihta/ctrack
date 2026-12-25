import { Choose } from "../Choose";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { lazy, Suspense, useState } from "react";
import { Link, useLocation, useNavigate } from "react-router";
import { filterText, groups, has, range, stepOf, steps, toggle, toText, usual, within, type Filter, type Group, type Look, type Names, type Step } from "../analytics";
import { api } from "../api";
import { Columns } from "../charts";
import { date, decimalComma, money, monthName, monthYear, today } from "../format";
import { PageHead, PanelCard, Split } from "../panel";
import { Pager, usePages } from "../paging";
import { t, tx } from "../t";
import { Empty, ErrorText, Field, Loading, Section, useAction } from "../ui";

const QueryLine = lazy(() => import("../QueryLine"));

interface Totals { incomeMinor: number; expenseMinor: number }
interface Sum { name: string | null; hidden: boolean; kind: "income" | "expense"; minor: number; count: number; beforeMinor: number | null }
interface Row { id: string; occurredOn: string; kind: string; minor: number; currency: string; valueMinor: number | null; shop: string | null; category: string | null; account: string | null; accountId: string | null; person: string | null; project: string | null; centre: string | null; hidden: boolean; part: boolean }
interface Answer {
  currency: string; from: string; to: string; totals: Totals; series: ({ period: string } & Totals)[]; before: { from: string; to: string; totals: Totals; series: ({ period: string } & Totals)[] } | null;
  groups: Sum[]; entries: Row[]; more: boolean; leftOut: string[]; oldRates: string[];
}
interface View { id: string; name: string; query: Look }

const groupName: Record<Group, string> = { category: t("Category"), shop: t("Shop"), account: t("Account"), person: t("Person"), centre: t("Cost centre"), project: t("Project") };
const stepName: Record<Step | "auto", string> = { auto: t("Automatic"), day: t("Day"), week: t("Week"), month: t("Month"), year: t("Year") };

/** What was saved or is in the browser's history can be from another version: what isn't known is replaced by the usual. */
const sound = (look: Partial<Look> | null | undefined): Look => {
  const l = { ...usual, ...look };
  return Array.isArray(l.filters) && groups.includes(l.by) && l.step in stepName && ["month", "3", "6", "12", "year", "own"].includes(l.period) ? l : usual;
};

export function Analytics() {
  const go = useNavigate();
  // In the browser's history and not in the address: names of shops and people don't belong there. "Back" undoes a click.
  const look = sound((useLocation().state as { look?: Look } | null)?.look);
  const set = (change: Partial<Look>) => { setProblem(""); void go(".", { state: { look: { ...look, ...change } } }); };
  const [problem, setProblem] = useState("");
  const [views, setViews] = useState(false);
  const { from, to } = range(look);
  const step = stepOf(look);
  const question = { from, to, step, by: look.by, compare: look.compare || null, filters: look.filters };
  const valid = from <= to;
  const answer = useQuery({ queryKey: ["entries", "analytics", question], queryFn: () => api.post<Answer>("/api/analytics", question), placeholderData: keepPreviousData, enabled: valid });
  const names = useQuery({ queryKey: ["entries", "analytics-names"], queryFn: () => api.get<Names>("/api/analytics/names") });
  const save = useAction(async (format: string) => {
    const ids = await api.post<string[]>("/api/analytics/entries", question);
    await api.download("/api/export/ledger", { ids, format, comma: decimalComma() });
  }, []);
  const a = answer.data;
  const m = (minor: number) => money(minor, a?.currency);
  const pick = (field: Filter["field"], value: string | null) => set({ filters: toggle(look.filters, field, value) });
  // One of a list alone would say nothing: a click goes on to what is in it, the shops of a category and the categories of a shop.
  const into = (field: Filter["field"], value: string | null) => set({ filters: toggle(look.filters, field, value), by: field === look.by && !has(look.filters, field, value) ? (field === "shop" ? "category" : "shop") : look.by });

  return (
    <main className="page">
      <PageHead title={t("Analytics")}><button type="button" onClick={() => setViews(true)}>{t("Saved views")}</button></PageHead>
      <Split id={views ? "views" : ""} onClose={() => setViews(false)} panel={views && <Views look={look} onClose={() => setViews(false)} onOpen={(l) => { set(sound(l)); setViews(false); }} />}>
        <div className="stack">
          <Suspense fallback={<div className="queryline" />}>
            <QueryLine value={toText(look)} names={names.data} onChange={({ filters, by }: { filters: Filter[]; by: Group }) => set({ filters, by })} onProblem={setProblem} />
          </Suspense>
          {problem && <p className="error small" role="alert">{problem}</p>}
          {look.filters.length > 0 && (
            <div className="row" role="group" aria-label={t("Filters")}>
              {look.filters.flatMap((f, n) => (f.field === "amount" || f.field === "text" || f.not ? [undefined] : [...(f.values ?? []), ...(f.none ? [null] : [])]).map((v) => (
                <button key={`${n} ${v}`} type="button" className="chip pickable" aria-label={t("Remove filter {0}", filterText(f, v))} onClick={() => (v === undefined ? set({ filters: look.filters.toSpliced(n, 1) }) : pick(f.field, v))}>{filterText(f, v)} ×</button>
              )))}
              <button type="button" className="linklike small-text" onClick={() => set({ filters: [] })}>{t("Remove all")}</button>
            </div>
          )}
          <div className="fields analytics-menus">
            <Field label={t("Period")}><Choose value={look.period} onChange={(e) => set({ period: e.target.value as Look["period"], from, to, step: "auto" })}>
              <option value="month">{t("This month")}</option>{["3", "6", "12"].map((n) => <option key={n} value={n}>{t("Last {0} months", n)}</option>)}<option value="year">{t("This year")}</option><option value="own">{t("Custom")}</option>
            </Choose></Field>
            {look.period === "own" && <Field label={t("From")}><input type="date" value={from} max={to} onChange={(e) => e.target.value && set({ from: e.target.value, to })} /></Field>}
            {look.period === "own" && <Field label={t("To")}><input type="date" value={to} min={from} max={today()} onChange={(e) => e.target.value && set({ from, to: e.target.value })} /></Field>}
            <Field label={t("Group by")}><Choose value={look.by} onChange={(e) => set({ by: e.target.value as Group })}>{groups.map((g) => <option key={g} value={g}>{groupName[g]}</option>)}</Choose></Field>
            <Field label={t("Interval")}><Choose value={look.step} onChange={(e) => set({ step: e.target.value as Look["step"] })}>{Object.entries(stepName).map(([s, name]) => <option key={s} value={s}>{name}</option>)}</Choose></Field>
            <Field label={t("Compare with")}><select value={look.compare} onChange={(e) => set({ compare: e.target.value as Look["compare"] })}>
              <option value="previous">{t("Previous period")}</option><option value="year">{t("Same period last year")}</option><option value="">{t("No comparison")}</option>
            </select></Field>
          </div>
        </div>
        {!valid && <p className="error">{t("The end date is before the start date")}</p>}
        <ErrorText error={answer.error} />
        {answer.isLoading && <Loading />}
        {a && valid && (
          <div className="stack analytics" aria-busy={answer.isPlaceholderData}>
            <Figures a={a} />
            {a.leftOut.length > 0 && <p className="warn small">{t("Not included because no exchange rate is available: {0}.", a.leftOut.join(", "))}</p>}
            {a.oldRates.length > 0 && <p className="muted small">{t("Converted at an older rate: {0}.", a.oldRates.join(", "))}</p>}
            {a.entries.length === 0 && !a.groups.length ? <Empty>{t("No income or expenses match this selection. Remove a filter or select a longer period.")}</Empty> : (
              <>
                <Section title={t("Over time")}>
                  <Development a={a} step={step} onPick={(day) => { const w = within(day, step, a.from, a.to); set({ period: "own", ...w, step: "auto" }); }} />
                </Section>
                <Breakdown a={a} look={look} money={m} onPick={into} onShow={(show) => set({ show })} />
                {a.before && <Changes a={a} look={look} money={m} onPick={into} />}
                <Payments a={a} money={m} centres={look.by === "centre" || look.filters.some((f) => f.field === "centre")} save={save} />
              </>
            )}
          </div>
        )}
      </Split>
    </main>
  );
}

const percent = (part: number, whole: number) => `${Math.round((part / whole) * 100)} %`;
/** By how much it changed. From nothing or from less than nothing there is no percentage. */
function change(now: number, before: number): string {
  if (now === before) return t("no change");
  const by = before > 0 ? Math.round(((now - before) / before) * 100) : null;
  return by === null || Math.abs(by) > 999 ? (now > before ? "↑" : "↓") : `${by > 0 ? "↑" : by < 0 ? "↓" : "≈"} ${Math.abs(by)} %`;
}

function Figures({ a }: { a: Answer }) {
  const { incomeMinor: income, expenseMinor: spent } = a.totals;
  const was = a.before?.totals;
  const m = (minor: number) => money(minor, a.currency);
  const line = (now: number, before: number | undefined) => before !== undefined && <span>{tx("{0} · previously {1}", change(now, before), m(before))}</span>;
  return (
    <>
      <div className="stats">
        <div><span>{t("Income")}</span><b>{m(income)}</b>{line(income, was?.incomeMinor)}</div>
        <div><span>{t("Expenses")}</span><b>{m(spent)}</b>{line(spent, was?.expenseMinor)}</div>
        <div><span>{t("Surplus")}</span><b className={income < spent ? "neg" : undefined}>{m(income - spent)}</b>{was && <span>{t("previously {0}", m(was.incomeMinor - was.expenseMinor))}</span>}</div>
        <div><span>{t("Savings rate")}</span><b>{income > 0 ? percent(income - spent, income) : "—"}</b>{was && was.incomeMinor > 0 && <span>{t("previously {0}", percent(was.incomeMinor - was.expenseMinor, was.incomeMinor))}</span>}</div>
      </div>
      <p className="muted small">{a.before ? t("{0} – {1}, compared with {2} – {3}", date(a.from), date(a.to), date(a.before.from), date(a.before.to)) : t("{0} – {1}", date(a.from), date(a.to))}</p>
    </>
  );
}

function Development({ a, step, onPick }: { a: Answer; step: Step; onPick: (day: string) => void }) {
  const by = new Map(a.series.map((s) => [s.period, s]));
  const m = (minor: number) => money(minor, a.currency);
  const short = (minor: number) => { const v = minor / 100; return Math.abs(v) >= 10_000 ? `${Math.round(v / 1000)}k` : String(Math.round(v)); };
  const name = (day: string): [string, string] => step === "month" ? [monthName(day.slice(0, 7)), monthYear(day.slice(0, 7))] : step === "year" ? [day.slice(0, 4), day.slice(0, 4)] : [`${Number(day.slice(8))}. ${Number(day.slice(5, 7))}.`, step === "week" ? t("Week from {0}", date(day)) : date(day)];
  const rows = steps(a.from, a.to, step).map((day) => {
    const s = by.get(day) ?? { incomeMinor: 0, expenseMinor: 0 };
    const [label, long] = name(day);
    return { key: day, label, title: `${long}\n${m(s.incomeMinor)}\n${m(s.expenseMinor)}`, values: [s.incomeMinor, s.expenseMinor] };
  });
  return <Columns rows={rows} names={[t("Income"), t("Expenses")]} short={short} onPick={onPick} pickLabel={(title) => t("{0}. Show only this period", title)} />;
}

const label = (g: Sum, by: Group) => (g.hidden ? <i className="muted">{t("Details not visible")}</i> : g.name ?? <i className="muted">{by === "category" ? t("Without category") : t("Not specified")}</i>);

function Breakdown({ a, look, money: m, onPick, onShow }: { a: Answer; look: Look; money: (minor: number) => string; onPick: (field: Filter["field"], value: string | null) => void; onShow: (show: Look["show"]) => void }) {
  const [most, setMost] = useState(10);
  const rows = a.groups.filter((g) => g.kind === look.show && g.minor !== 0).sort((x, y) => y.minor - x.minor);
  const whole = look.show === "income" ? a.totals.incomeMinor : a.totals.expenseMinor;
  const top = Math.max(...rows.map((r) => r.minor), 1);
  return (
    <Section title={t("Breakdown: {0}", groupName[look.by])} actions={
      <div className="seg" role="group" aria-label={t("Show")}><button type="button" aria-pressed={look.show === "expense"} onClick={() => onShow("expense")}>{t("Expenses")}</button><button type="button" aria-pressed={look.show === "income"} onClick={() => onShow("income")}>{t("Income")}</button></div>
    }>
      {rows.length === 0 ? <p className="muted">{t("No amounts in this period.")}</p> : (
        <ul className={`breakdown ${look.show}`}>
          {rows.slice(0, most).map((g) => (
            <li key={`${g.hidden} ${g.name}`}>
              <button type="button" aria-pressed={g.hidden ? has(look.filters, "details", "hidden") : has(look.filters, look.by, g.name)} onClick={() => (g.hidden ? onPick("details", "hidden") : onPick(look.by, g.name))}>
                <span className="name">{label(g, look.by)}</span>
                <i aria-hidden="true">{g.minor > 0 && <i style={{ width: `${(g.minor / top) * 100}%` }} />}</i>
                <b className="num">{m(g.minor)}</b>
                <span className="num muted small">{whole > 0 ? percent(g.minor, whole) : ""}</span>
              </button>
            </li>
          ))}
        </ul>
      )}
      {rows.length > most && <div className="row"><button type="button" className="small" onClick={() => setMost(most + 40)}>{t("Show more")}</button></div>}
    </Section>
  );
}

/** Where the difference to the other period comes from: the groups that changed most, up and down. */
function Changes({ a, look, money: m, onPick }: { a: Answer; look: Look; money: (minor: number) => string; onPick: (field: Filter["field"], value: string | null) => void }) {
  const rows = a.groups.filter((g) => g.kind === look.show && !g.hidden).map((g) => ({ g, by: g.minor - (g.beforeMinor ?? 0) })).filter((r) => r.by !== 0);
  const lists = [[t("Largest increases"), rows.filter((r) => r.by > 0).sort((x, y) => y.by - x.by)], [t("Largest decreases"), rows.filter((r) => r.by < 0).sort((x, y) => x.by - y.by)]] as const;
  if (!rows.length) return null;
  return (
    <Section title={t("Changes")}>
      <div className="cards wide-cards">
        {lists.map(([title, list]) => (
          <div key={title} className="card" role="group" aria-label={title}>
            <h3>{title}</h3>
            {list.length === 0 && <p className="muted">{t("None in this period.")}</p>}
            <div className="list">
              {list.slice(0, 5).map(({ g, by }) => (
                <div key={g.name}>
                  <span><button type="button" className="linklike" onClick={() => onPick(look.by, g.name)}>{label(g, look.by)}</button><br /><span className="muted small">{t("{0}, previously {1}", m(g.minor), m(g.beforeMinor ?? 0))}</span></span>
                  <b className="num">{by > 0 ? "+" : ""}{m(by)}</b>
                </div>
              ))}
            </div>
          </div>
        ))}
      </div>
    </Section>
  );
}

function Payments({ a, money: m, centres, save }: { a: Answer; money: (minor: number) => string; centres: boolean; save: { mutate: (format: string) => void; isPending: boolean; error: unknown } }) {
  const { shown, pages } = usePages(a.entries, `${a.from} ${a.to} ${a.entries.length}`);
  return (
    <Section title={t("Income and expenses in detail")} actions={<div className="row"><button type="button" className="small" disabled={save.isPending} onClick={() => save.mutate("xlsx")}>{t("Excel")}</button><button type="button" className="small" disabled={save.isPending} onClick={() => save.mutate("csv")}>{t("CSV")}</button></div>}>
      <div className="scroll">
        <table>
          <thead><tr><th>{t("Date")}</th><th>{t("Contact")}</th><th className="hide-sm">{t("Category")}</th><th className="hide-sm">{centres ? t("Cost centre") : t("Account")}</th><th className="hide-sm">{t("Person")}</th><th className="num">{t("Amount")}</th></tr></thead>
          <tbody>
            {shown.map((r) => (
              <tr key={`${r.id} ${r.centre}`}>
                <td className="nowrap">{date(r.occurredOn)}</td>
                <td>{(() => { const who = r.hidden ? <i className="muted">{t("Private entry")}</i> : <b>{r.shop || r.category || "—"}</b>; return r.accountId ? <Link to={`/ledger?account=${r.accountId}&month=${r.occurredOn.slice(0, 7)}&entry=${r.id}`}>{who}</Link> : who; })()}</td>
                <td className="hide-sm">{r.category ?? "—"}</td>
                <td className="hide-sm">{(centres ? r.centre : r.account) ?? "—"}</td>
                <td className="hide-sm">{r.person ?? "—"}</td>
                <td className={`num ${r.kind === "income" ? "pos" : ""}`}>{r.kind === "income" ? "+" : ""}{r.valueMinor === null ? money(r.minor, r.currency) : m(r.valueMinor)}
                  {r.currency !== a.currency && r.valueMinor !== null && <div className="muted small">{money(r.minor, r.currency)}</div>}{r.part && <div className="muted small">{t("partial")}</div>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <Pager pages={pages} of="entries" />
      {a.more && <p className="muted small">{t("Only the {0} most recent entries are listed. The totals include all entries.", a.entries.length)}</p>}
      <ErrorText error={save.error} />
    </Section>
  );
}

function Views({ look, onOpen, onClose }: { look: Look; onOpen: (look: Look) => void; onClose: () => void }) {
  const views = useQuery({ queryKey: ["analytics-views"], queryFn: () => api.get<View[]>("/api/analytics/views") });
  const [name, setName] = useState("");
  const add = useAction(() => api.post("/api/analytics/views", { name, query: look }), [["analytics-views"]]);
  const remove = useAction((id: string) => api.del(`/api/analytics/views/${id}`), [["analytics-views"]]);
  return (
    <PanelCard title={t("Saved views")} label={t("Saved views")} onClose={onClose}>
      <form className="stack" aria-label={t("Save this view")} onSubmit={(e) => { e.preventDefault(); add.mutate(undefined, { onSuccess: () => setName("") }); }}>
        <Field label={t("Name of the current view")}><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required placeholder={t("Monthly household costs")} /></Field>
        <p className="muted small">{t("Saves the filters, the grouping and the period. An existing view with the same name is replaced.")}</p>
        <div className="row"><button className="primary" disabled={add.isPending}>{t("Save")}</button></div>
        <ErrorText error={add.error} />
      </form>
      {views.data?.length === 0 && <Empty>{t("No saved views yet.")}</Empty>}
      <ul className="lines">
        {views.data?.map((v) => (
          <li key={v.id}><span className="what"><button type="button" className="linklike" onClick={() => onOpen(v.query)}>{v.name}</button></span>
            <button type="button" className="small danger" disabled={remove.isPending} aria-label={t("Delete {0}", v.name)} onClick={() => window.confirm(t("Delete {0}? This action cannot be undone.", v.name)) && remove.mutate(v.id)}>{t("Delete")}</button></li>
        ))}
      </ul>
      <ErrorText error={views.error ?? remove.error} />
    </PanelCard>
  );
}
