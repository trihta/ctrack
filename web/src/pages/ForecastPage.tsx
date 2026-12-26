import { Choose } from "../Choose";
import { useQuery } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import { Link, useLocation, useNavigate, useParams } from "react-router";
import { api, type Account, type Category, type ForecastDetail, type ForecastKind, type ForecastRow } from "../api";
import { byPart, changes, dueBy, partNames, passed, sum, totals } from "../forecast";
import { amountProblem, minorToInput, money, monthName, parseMoney, shiftMonth, today } from "../format";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Section, useAction, useHomeName, useRemoval } from "../ui";
import { EditForecast, periodOf, type Skipped } from "./Forecasts";
import { t, tx } from "../t";

const keys = [["forecasts"]];
const kindNames: Record<ForecastKind, string> = { income: t("Income"), expense: t("Expenses"), saving: t("Savings") };
type Open = { row: ForecastRow } | { add: ForecastKind; category?: string } | "edit" | null;

/** One forecast: the table, what really happened beside it, and whether one is ahead or behind today. */
export function ForecastPage() {
  const { id } = useParams();
  const go = useNavigate();
  const skipped = (useLocation().state as { skipped?: Skipped } | null)?.skipped;
  const home = useHomeName();
  const detail = useQuery({ queryKey: ["forecasts", id], queryFn: () => api.get<ForecastDetail>(`/api/forecasts/${id}`) });
  const [open, setOpen] = useState<Open>(null);
  const remove = useRemoval(() => api.del(`/api/forecasts/${id}`), "forecasts");
  const importExport = useImportExport();

  if (detail.isLoading) return <main className="page"><Loading /></main>;
  if (!detail.data) return <main className="page"><h1>{t("Forecast not found")}</h1><p><Link to="/forecasts">{t("All forecasts")}</Link></p></main>;
  const d = detail.data;
  const f = d.forecast;
  const show = (minor: number) => money(minor, f.currency);
  const share = passed(f.start, f.months, f.parts, today());
  const begun = share.some((x) => x > 0);
  const of = { income: totals(d, "income"), expense: totals(d, "expense"), saving: totals(d, "saving") };
  const close = () => setOpen(null);
  const io = importExport({ list: "forecast-rows", ids: d.rows.map((r) => r.id), into: f.id, canImport: f.canEdit });
  const left = sum(of.income.planned) - sum(of.expense.planned) - sum(of.saving.planned);

  return (
    <main className="page">
      <p className="small"><Link to="/forecasts">{t("Forecasts")}</Link></p>
      <PageHead title={f.name}>
        {f.canDelete && <button type="button" className="danger" disabled={remove.isPending} onClick={() => window.confirm(t("Delete {0}? This action cannot be undone.", f.name)) && remove.mutate(undefined, { onSuccess: () => go("/forecasts") })}>{t("Delete")}</button>}
        {io.button}
        {f.canEdit && <button type="button" onClick={() => setOpen("edit")}>{t("Edit")}</button>}
        {f.canEdit && <NewButton onClick={() => setOpen({ add: "expense" })}>{t("New row")}</NewButton>}
      </PageHead>
      <Split {...io.split({ onClose: close, id: open === null ? "" : open === "edit" ? "edit" : "row" in open ? open.row.id : `new:${open.category ?? ""}`, panel:
        open === null || !f.canEdit ? null
          : open === "edit" ? <EditForecast forecast={f} accountIds={d.accounts.map((a) => a.id)} onClose={close} />
          : <RowForm key={"row" in open ? open.row.id : `${open.add}:${open.category ?? ""}`} d={d} open={open} onKind={(add) => setOpen({ add })} onClose={close} />
      })}>
      <p className="muted">{periodOf(f)} · {home(f)}{d.accounts.length > 0 && t(" · compared with {0}", d.accounts.map((a) => a.name).join(", "))}{f.note && <><br />{f.note}</>}</p>
      <ErrorText error={remove.error} />
      <div className="stats">
        <div><span>{t("Planned income")}</span><b>{show(sum(of.income.planned))}</b></div>
        <div><span>{t("Planned expenses")}</span><b>{show(sum(of.expense.planned))}</b></div>
        <div><span>{t("Planned savings")}</span><b>{show(sum(of.saving.planned))}</b></div>
        <div><span>{left < 0 ? t("Missing") : t("Surplus")}</span><b className={left < 0 ? "neg" : undefined}>{show(Math.abs(left))}</b></div>
      </div>
      {begun && (
        <div className="stats">
          {(["income", "expense", "saving"] as const).map((k) => {
            const due = dueBy(of[k].comparable, share);
            const real = Math.round(sum(of[k].actual));
            const good = k === "expense" ? real <= due : real >= due;
            return (
              <div key={k}><span>{tx("{0} up to today", kindNames[k])}</span><b>{show(real)}</b>
                <span className={real === due ? "muted" : good ? "pos" : "neg"}>{real === due ? t("as planned") : t(real > due ? "{0} above plan to date" : "{0} below plan to date", show(Math.abs(real - due)))}</span></div>
            );
          })}
        </div>
      )}
      {d.accounts.length + d.hiddenAccounts === 0 && <p className="warn">{t("No accounts are selected for comparison. Select them under Edit.")}</p>}
      {d.hiddenAccounts > 0 && <p className="warn">{d.hiddenAccounts === 1 ? t("One of its accounts is not shared with you. Its entries are not included here.") : t("{0} of its accounts are not shared with you. Their entries are not included here.", d.hiddenAccounts)}</p>}
      {d.leftOut.length > 0 && <p className="warn">{tx("Entries in {0} are not included because no exchange rate is available.", d.leftOut.join(", "))}</p>}

      {d.oldRates.length > 0 && <p className="muted">{tx("{0} is converted at an older rate because no newer rate has been published.", d.oldRates.join(", "))}</p>}
      {d.rows.some((r) => r.kind === "saving" && !r.balances && !r.gone) && <p className="muted">{t("Savings on accounts that you cannot view are planned here but not compared.")}</p>}
      {skipped && <p className="card" role="status">{tx("Not planned, but recorded in the preceding period: {0}. These entries have no category, an archived category{1}.", [skipped.incomeMinor !== 0 && t("income of {0}", show(skipped.incomeMinor)), skipped.expenseMinor !== 0 && t("expenses of {0}", show(skipped.expenseMinor)), skipped.currencies.length > 0 && t("all amounts in {0}, for which no exchange rate is available", skipped.currencies.join(", "))].filter(Boolean).join(", "), f.communityId ? t(", or details that are not visible to everyone") : "")}</p>}

      {d.rows.length === 0 && d.other.length === 0 ? <Empty>{t("The table is empty. Add a row for each category you want to plan.")}</Empty> : <Table d={d} show={show} share={share} open={open} onOpen={setOpen} />}
      {begun && <Months d={d} show={show} />}
      </Split>
    </main>
  );
}

function Table({ d, show, share, open, onOpen }: { d: ForecastDetail; show: (m: number) => string; share: number[]; open: Open; onOpen: (o: Open) => void }) {
  const f = d.forecast;
  const names = partNames(f.start, f.months, f.parts);
  const cells = (planned: number[] | null, real: number[] | null) => names.map((n, i) => (
    <td key={n} className="num">{planned && show(planned[i])}{share[i] > 0 && <div className="muted small">{real ? show(real[i]) : "—"}</div>}</td>
  ));
  const ends = (kind: ForecastKind, planned: number[] | null, real: number[] | null) => {
    const [plan, is] = [planned ? sum(planned) : 0, real ? Math.round(sum(real)) : 0];
    const left = plan - is;
    return (
      <>
        <td className="num"><b>{planned ? show(plan) : "—"}</b></td>
        <td className="num">{real ? show(is) : "—"}</td>
        <td className={`num${kind === "expense" && left < 0 ? " neg" : ""}`}>{planned && real ? show(left) : "—"}</td>
      </>
    );
  };
  const line = (key: string, kind: ForecastKind, name: ReactNode, planned: number[] | null, real: number[] | null, selected = false) =>
    <tr key={key} className={selected ? "selected" : undefined}><th scope="row">{name}</th>{cells(planned, real)}{ends(kind, planned, real)}</tr>;

  return (
    <div className="scroll forecast">
      <table>
        <thead><tr><th>{tx("Planned{0}", share[0] > 0 && <span className="muted small">{" "}{t("and actual")}</span>)}</th>{names.map((n) => <th key={n} className="num">{n}</th>)}<th className="num">{t("Total")}</th><th className="num">{t("Actual")}</th><th className="num">{t("Remaining")}</th></tr></thead>
        {(["income", "expense", "saving"] as const).map((kind) => {
          const rows = d.rows.filter((r) => r.kind === kind);
          const other = kind === "saving" ? [] : d.other.filter((x) => x.kind === kind);
          const hidden = kind === "saving" ? [] : d.hidden.filter((x) => x.kind === kind);
          if (rows.length + other.length + hidden.length === 0) return null;
          const all = totals(d, kind);
          return (
            <tbody key={kind}>
              <tr className="kind"><th scope="rowgroup" colSpan={names.length + 4}>{kindNames[kind]}</th></tr>
              {rows.map((r) => {
                const known = r.actual ?? (r.balances ? changes(r.balances, f.months) : null);
                const real = known && byPart(known, f.parts);
                const name = r.name ?? (kind === "saving" ? t("Account not visible to you") : t("Category not visible to you"));
                const goal = r.balances && r.balances[0] + sum(r.amounts);
                return line(r.id, kind, (
                  <>
                    {f.canEdit ? <button type="button" className="linklike" aria-label={t("Change {0}", name)} onClick={() => onOpen({ row: r })}>{name}</button> : name}
                    {r.group && <span className="muted small">{" "}{t("all of the group")}</span>}{r.gone && <span className="muted small">{" "}{t("deleted")}</span>}
                    {goal !== undefined && <div className="muted small">{tx("{0} of {1}", show(r.balances![r.balances!.length - 1]), show(goal))}</div>}
                  </>
                ), r.amounts, real, open !== null && open !== "edit" && "row" in open && open.row.id === r.id);
              })}
              {other.map((x) => line(`o${x.categoryId}`, kind, (
                <>{x.name ?? (x.categoryId ? t("Category not visible to you") : t("No category"))} <span className="muted small">{t("not planned")}</span>
                  {f.canEdit && x.categoryId && x.name && <div><button type="button" className="linklike small-text" onClick={() => onOpen({ add: kind, category: x.categoryId! })}>{t("Plan it")}</button></div>}</>
              ), null, byPart(x.actual, f.parts)))}
              {hidden.map((x) => line("hidden", kind, <>{tx("Private entries {0}", <span className="muted small">{t("amount only")}</span>)}</>, null, byPart(x.actual, f.parts)))}
              <tr className="sum"><th scope="row">{tx("{0} in total", kindNames[kind])}</th>{cells(all.planned, byPart(all.actual, f.parts))}{ends(kind, all.planned, byPart(all.actual, f.parts))}</tr>
            </tbody>
          );
        })}
      </table>
    </div>
  );
}

/** The amounts of one row, or a new row. */
function RowForm({ d, open, onKind, onClose }: { d: ForecastDetail; open: Exclude<Open, null | "edit">; onKind: (kind: ForecastKind) => void; onClose: () => void }) {
  const f = d.forecast;
  const row = "row" in open ? open.row : null;
  const kind = "row" in open ? open.row.kind : open.add;
  const names = partNames(f.start, f.months, f.parts);
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const [what, setWhat] = useState("add" in open && open.category ? `c:${open.category}` : "");
  const [amounts, setAmounts] = useState<string[]>(row ? row.amounts.map((a) => minorToInput(a)) : names.map(() => ""));
  const [total, setTotal] = useState("");
  const [wrong, setWrong] = useState("");
  const save = useAction((b: { amounts: number[] }) => {
    if (row) return api.put(`/api/forecast-rows/${row.id}`, b);
    const [type, value] = [what.slice(0, 1), what.slice(2)];
    return api.post(`/api/forecasts/${f.id}/rows`, { ...b, kind, categoryId: type === "c" ? value : null, group: type === "g" ? value : null, accountId: type === "a" ? value : null });
  }, keys);
  const remove = useAction(() => api.del(`/api/forecast-rows/${row!.id}`), keys);
  const free = (categories.data ?? []).filter((c) => c.kind === kind && !d.rows.some((r) => r.categoryId === c.id));
  const groups = [...new Set((categories.data ?? []).filter((c) => c.kind === kind && c.group).map((c) => c.group))].filter((g) => !d.rows.some((r) => r.kind === kind && r.group === g)).sort();
  const savings = (accounts.data ?? []).filter((a) => a.currency === f.currency && !d.rows.some((r) => r.accountId === a.id));
  // Spread so that the parts add up to exactly the total: the cents that don't divide go to the first parts.
  const spread = () => {
    const minor = parseMoney(total);
    if (minor === null || (minor < 0 && kind !== "saving")) return setWrong(amountProblem(total, t("Enter the total as an amount, e.g. 5400")));
    setWrong("");
    const [each, over] = [Math.trunc(minor / names.length), Math.abs(minor % names.length)];
    setAmounts(names.map((_, i) => minorToInput(each + (i < over ? Math.sign(minor) : 0))));
  };
  const title = row ? row.name ?? kindNames[kind] : t("New row");

  return (
    <PanelForm title={title} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error ?? remove.error}
      onDelete={row ? () => remove.mutate(undefined, { onSuccess: onClose }) : undefined} deleting={remove.isPending} deleteLabel={t("Remove row")} onSubmit={() => {
      const minor = amounts.map((a) => (a.trim() ? parseMoney(a) : 0));
      const bad = minor.findIndex((m) => m === null || (m < 0 && kind !== "saving"));
      if (bad >= 0) return setWrong(`${names[bad]}: ${amountProblem(amounts[bad], t("enter an amount, e.g. 450"))}`);
      if (!row && !what) return setWrong(kind === "saving" ? t("Select the account") : t("Select a category or a group"));
      setWrong("");
      save.mutate({ amounts: minor as number[] }, { onSuccess: onClose });
    }}>
      {!row && (
        <div className="seg" role="group" aria-label={t("Kind")}>
          {(["expense", "income", "saving"] as const).map((k) => <button key={k} type="button" aria-pressed={k === kind} onClick={() => k !== kind && onKind(k)}>{k === "income" ? t("Income") : k === "expense" ? t("Expense") : t("Saving")}</button>)}
        </div>
      )}
      {!row && (kind === "saving" ? (
        <Field label={t("Account")}><Choose value={what} onChange={(e) => setWhat(e.target.value)}><option value="">{t("Select…")}</option>{savings.map((a) => <option key={a.id} value={`a:${a.id}`}>{a.name}</option>)}</Choose></Field>
      ) : (
        <Field label={t("Category or group")}>
          <Choose value={what} onChange={(e) => setWhat(e.target.value)}>
            <option value="">{t("Select…")}</option>
            <optgroup label={t("Categories")}>{free.map((c) => <option key={c.id} value={`c:${c.id}`}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}</optgroup>
            {groups.length > 0 && <optgroup label={t("Whole groups")}>{groups.map((g) => <option key={g} value={`g:${g}`}>{g}</option>)}</optgroup>}
          </Choose>
        </Field>
      ))}
      {kind === "saving" && <p className="muted small">{t("The amount to save in each period. It is compared with the actual change in the account balance.")}</p>}
      {names.length > 1 && (
        <div className="fields">
          <Field label={t("Total to spread evenly")}><input inputMode="decimal" value={total} onChange={(e) => setTotal(e.target.value)} placeholder="0,00" /></Field>
          <button type="button" onClick={spread}>{t("Spread")}</button>
        </div>
      )}
      <div className="stack">
        {names.map((n, i) => (
          <div key={n} className="row part">
            <Field label={n}><input inputMode="decimal" value={amounts[i]} onChange={(e) => setAmounts(amounts.map((a, j) => (j === i ? e.target.value : a)))} placeholder="0,00" /></Field>
            {i < names.length - 1 && <button type="button" className="small" title={t("Use the amount of {0} for all later parts", n)} aria-label={t("Copy {0} to all later parts", n)} onClick={() => setAmounts(amounts.map((a, j) => (j > i ? amounts[i] : a)))}>{t("Copy forward")}</button>}
          </div>
        ))}
      </div>
      <p className="muted">{tx("Total {0}", amounts.some((a) => a.trim() && parseMoney(a) === null) ? "—" : money(sum(amounts.map((a) => parseMoney(a) ?? 0)), f.currency))}</p>
    </PanelForm>
  );
}

/** Month by month, whatever the parts are: a part's plan is shared evenly by its months. */
function Months({ d, show }: { d: ForecastDetail; show: (m: number) => string }) {
  const f = d.forecast;
  const [what, setWhat] = useState("expense");
  const row = d.rows.find((r) => r.id === what);
  const { planned, actual } = row ? { planned: row.amounts, actual: row.actual ?? changes(row.balances ?? [], f.months) } : totals(d, what as ForecastKind);
  const size = f.months / f.parts;
  const months = Array.from({ length: f.months }, (_, i) => ({ month: shiftMonth(f.start, i), planned: planned[Math.floor(i / size)] / size, actual: actual[i] }));
  const now = today().slice(0, 7);
  const max = Math.max(1, ...months.flatMap((m) => [m.planned, m.actual]));
  return (
    <Section title={t("Month by month")} actions={
      <Choose className="fit" aria-label={t("Show")} value={row ? what : ["income", "expense", "saving"].includes(what) ? what : "expense"} onChange={(e) => setWhat(e.target.value)}>
        <option value="expense">{t("All expenses")}</option><option value="income">{t("All income")}</option>{d.rows.some((r) => r.kind === "saving") && <option value="saving">{t("All savings")}</option>}
        {d.rows.filter((r) => r.name && (r.actual || r.balances)).map((r) => <option key={r.id} value={r.id}>{r.name}</option>)}
      </Choose>
    }>
      <div className="scroll plain">
        <div className="bars" role="img" aria-label={t("Planned and actual amounts per month; the same figures are shown in the table above")} style={{ minWidth: f.months * 34 }}>
          {months.map((m) => (
            <div className="m" key={m.month}>
              <div className="pair">
                <i style={{ height: `${(Math.max(m.planned, 0) / max) * 100}%`, background: "var(--edge)" }} title={t("Planned {0}", show(Math.round(m.planned)))} />
                <i style={{ height: `${(Math.max(m.actual, 0) / max) * 100}%`, background: "var(--green)" }} title={m.month > now ? t("Not yet") : t("Actual {0}", show(m.actual))} />
              </div>
              <span className="muted small">{monthName(m.month)}</span>
            </div>
          ))}
        </div>
      </div>
      <div className="legend"><span><i style={{ background: "var(--edge)" }} />{t("Planned")}</span><span><i style={{ background: "var(--green)" }} />{t("Actual")}</span></div>
      {size > 1 && <p className="muted small">{t("The planned amount of a period is distributed evenly over its months.")}</p>}
    </Section>
  );
}
