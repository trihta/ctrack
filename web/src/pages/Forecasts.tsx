import { Choose } from "../Choose";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate } from "react-router";
import { api, type Account, type Category, type Forecast } from "../api";
import { CurrencySelect } from "../CurrencySelect";
import { money, monthYear, shiftMonth, thisMonth } from "../format";
import { communityOf, saveIn, settle, startHome } from "../home";
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";
import { t, tx } from "../t";

export const useForecasts = () => useQuery({ queryKey: ["forecasts"], queryFn: () => api.get<Forecast[]>("/api/forecasts") });
export const periodOf = (f: Pick<Forecast, "start" | "months">) =>
  f.months === 1 ? monthYear(f.start) : t("{0} to {1}", monthYear(f.start), monthYear(shiftMonth(f.start, f.months - 1)));
/** What a plan made from real figures doesn't contain. */
export interface Skipped { incomeMinor: number; expenseMinor: number; currencies: string[] }
const partName = (months: number) => (months === 1 ? t("month") : months === 3 ? t("quarter") : months === 6 ? t("half-year") : months === 12 ? t("year") : t("{0} months", months));

/** Plans for a period by category: what should come in, go out and be put aside. */
export function Forecasts() {
  const go = useNavigate();
  const forecasts = useForecasts();
  const [adding, setAdding] = useState(false);
  const home = useHomeName();
  const { shown, pages } = usePages(forecasts.data ?? []);
  const io = useImportExport()({ list: "forecasts", ids: (forecasts.data ?? []).map((f) => f.id) });
  const close = () => setAdding(false);
  return (
    <main className="page">
      <PageHead title={t("Forecasts")}>{io.button}<NewButton onClick={() => setAdding(true)}>{t("New forecast")}</NewButton></PageHead>
      <Split {...io.split({ id: "new", onClose: close, panel: adding && <NewForecast existing={forecasts.data ?? []} onClose={close} onSaved={(id, skipped) => go(`/forecasts/${id}`, { state: { skipped } })} /> })}>
      <p className="muted">{t("Plan income, expenses and savings by category for a year, a quarter or any other period, and compare the plan with actual results. A forecast does not change your accounts.")}</p>
      <ErrorText error={forecasts.error} />
      {forecasts.isLoading ? <Loading /> : shown.length ? (<>
        <div className="cards tiles">
          {shown.map((f) => {
            const left = f.incomeMinor - f.expenseMinor - f.savingMinor;
            return (
              <Link key={f.id} to={`/forecasts/${f.id}`} className="card" aria-label={t("Open {0}", f.name)}>
                <b>{f.name}</b>
                <span className="muted small">{tx("{0}, by {1} · {2}", periodOf(f), partName(f.months / f.parts), home(f))}</span>
                <span className="facts">
                  <span><span className="muted">{t("Income")}</span><b className="num">{money(f.incomeMinor, f.currency)}</b></span>
                  <span><span className="muted">{t("Expenses")}</span><b className="num">{money(f.expenseMinor, f.currency)}</b></span>
                  <span><span className="muted">{t("Savings")}</span><b className="num">{money(f.savingMinor, f.currency)}</b></span>
                  <span><span className="muted">{left < 0 ? t("Missing") : t("Surplus")}</span><b className={`num${left < 0 ? " neg" : ""}`}>{money(Math.abs(left), f.currency)}</b></span>
                </span>
              </Link>
            );
          })}
        </div>
        <Pager pages={pages} of="forecasts" /></>
      ) : <Empty>{t("No forecasts yet. Add your first forecast, e.g. for next year.")}</Empty>}
      </Split>
    </main>
  );
}

/** Planned amounts that came from real ones can tell of private entries. */
function SharedHint() {
  return <p className="warn">{t("All members of the community can view the planned amounts, including those derived from entries that only you can view. Review the rows before sharing.")}</p>;
}

/** Which accounts' entries count. */
export function AccountChoice({ accounts, chosen, onChange }: { accounts: Account[]; chosen: string[]; onChange: (ids: string[]) => void }) {
  return (
    <fieldset className="offers">
      <legend>{t("Accounts for comparison")}</legend>
      {accounts.map((a) => (
        <label key={a.id} className="check">
          <input type="checkbox" checked={chosen.includes(a.id)} onChange={(e) => onChange(e.target.checked ? [...chosen, a.id] : chosen.filter((x) => x !== a.id))} />{a.name} <span className="muted small">{a.currency}</span>
        </label>
      ))}
    </fieldset>
  );
}

function NewForecast({ existing, onClose, onSaved }: { existing: Forecast[]; onClose: () => void; onSaved: (id: string, skipped: Skipped | null) => void }) {
  const defaults = useDefaults();
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });
  const nextYear = `${Number(thisMonth().slice(0, 4)) + (thisMonth().slice(5) > "06" ? 1 : 0)}-01`;
  const [name, setName] = useState(t("Year {0}", nextYear.slice(0, 4)));
  const [start, setStart] = useState(nextYear);
  const [months, setMonths] = useState("12");
  const [each, setEach] = useState("1");
  const [currency, setCurrency] = useState(defaults.defaultCurrency);
  const budgets = currency === defaults.defaultCurrency && (categories.data?.some((c) => c.monthlyBudgetMinor) ?? false); // they never had a currency of their own
  const [from, setFrom] = useState("actual");
  const [community, setCommunity] = useState(startHome(null, defaults.defaultCommunityId));
  const [picked, setPicked] = useState<string[] | null>(null);
  const [wrong, setWrong] = useState("");
  // For a community: its accounts. For oneself: all of one's own.
  const everyone = accounts.data ?? [];
  const usual = everyone.filter((a) => (communityOf(community) ? a.communityId === communityOf(community) : a.mine)).map((a) => a.id);
  const chosen = picked ?? usual;
  const n = Number(months);
  const copyOf = from.startsWith("copy:") ? from.slice(5) : null;
  const eachChoices = [1, 2, 3, 4, 6, 12].filter((m) => n > 0 && n % m === 0);
  const save = useAction(async (b: object) => {
    const made = await api.post<{ id: string; skipped: Skipped | null }>("/api/forecasts", { ...b, communityId: communityOf(community) });
    await settle("forecast", made.id, community);
    return made;
  }, [["forecasts"]]);
  return (
    <PanelForm title={t("New forecast")} onClose={onClose} pending={save.isPending || accounts.isLoading} wrong={wrong} error={save.error} onSubmit={() => {
      if (!copyOf && !(Number.isInteger(n) && n >= 1 && n <= 60)) return setWrong(t("A forecast has 1 to 60 months"));
      setWrong("");
      const part = eachChoices.includes(Number(each)) ? Number(each) : 1;
      save.mutate({ name, currency, start, months: n, parts: n / part, accountIds: chosen, from: copyOf ? "copy" : from, copyOf }, { onSuccess: (made) => onSaved(made.id, made.skipped) });
    }}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus /></Field>
        <Field label={t("Start with")} wide>
          <Choose value={from} onChange={(e) => setFrom(e.target.value)}>
            <option value="actual">{t("Actual income and expenses of the preceding period")}</option>
            {budgets && <option value="budgets">{t("The monthly budgets of your categories")}</option>}
            <option value="empty">{t("Empty table")}</option>
            {existing.map((f) => <option key={f.id} value={`copy:${f.id}`}>{t("Copy of {0}", f.name)}</option>)}
          </Choose>
        </Field>
        <Field label={t("First month")}><input type="month" value={start} onChange={(e) => setStart(e.target.value)} required /></Field>
        {!copyOf && (
          <>
            <Field label={t("Months")}><input inputMode="numeric" value={months} onChange={(e) => setMonths(e.target.value)} required /></Field>
            <Field label={t("Amount per")}>
              <Choose value={eachChoices.includes(Number(each)) ? each : "1"} onChange={(e) => setEach(e.target.value)}>{(eachChoices.length ? eachChoices : [1]).map((m) => <option key={m} value={m}>{partName(m)}</option>)}</Choose>
            </Field>
            <Field label={t("Currency")}><CurrencySelect value={currency} onChange={setCurrency} /></Field>
          </>
        )}
        <ShareSelect value={community} onChange={(v) => { setCommunity(v); setPicked(null); }} />
      </div>
      {communityOf(community) && copyOf && <SharedHint />}
      <AccountChoice accounts={everyone} chosen={chosen} onChange={setPicked} />
    </PanelForm>
  );
}

export function EditForecast({ forecast: f, accountIds, onClose }: { forecast: Forecast; accountIds: string[]; onClose: () => void }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const [name, setName] = useState(f.name);
  const [note, setNote] = useState(f.note ?? "");
  const [community, setCommunity] = useState(startHome(f, null));
  const [chosen, setChosen] = useState(accountIds);
  const save = useAction((b: object) => saveIn("forecast", `/api/forecasts/${f.id}`, f.id, b, community, f), [["forecasts"]]);
  return (
    <PanelForm title={t("Edit forecast")} onClose={onClose} pending={save.isPending || accounts.isLoading} error={save.error} onSubmit={() => save.mutate({ name, note: note || null, accountIds: chosen }, { onSuccess: onClose })}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={f} />
        <Field label={t("Note")} wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} maxLength={2000} /></Field>
      </div>
      {communityOf(community) && !f.communityId && <SharedHint />}
      <AccountChoice accounts={accounts.data ?? []} chosen={chosen} onChange={setChosen} />
      <p className="muted small">{t("The period and its parts cannot be changed. For another period, create a new forecast based on a copy of this one.")}</p>
    </PanelForm>
  );
}
