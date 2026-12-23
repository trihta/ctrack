import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate } from "react-router";
import { api, type Account, type Category, type Forecast } from "../api";
import { CurrencySelect } from "../CurrencySelect";
import { money, monthYear, shiftMonth, thisMonth } from "../format";
import { communityOf, saveIn, settle, startHome } from "../home";
import { Icon } from "../icons";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";

export const useForecasts = () => useQuery({ queryKey: ["forecasts"], queryFn: () => api.get<Forecast[]>("/api/forecasts") });
export const periodOf = (f: Pick<Forecast, "start" | "months">) =>
  f.months === 1 ? monthYear(f.start) : `${monthYear(f.start)} to ${monthYear(shiftMonth(f.start, f.months - 1))}`;
/** What a plan made from real figures doesn't contain. */
export interface Skipped { incomeMinor: number; expenseMinor: number; currencies: string[] }
const partName = (months: number) => (months === 1 ? "month" : months === 3 ? "quarter" : months === 6 ? "half-year" : months === 12 ? "year" : `${months} months`);

/** Plans for a period by category: what should come in, go out and be put aside. */
export function Forecasts() {
  const go = useNavigate();
  const forecasts = useForecasts();
  const [adding, setAdding] = useState(false);
  const home = useHomeName();
  return (
    <main className="page">
      <div className="head"><h1>Forecasts</h1><button className="primary" onClick={() => setAdding(true)}><Icon name="plus" size={18} />New forecast</button></div>
      <p className="muted">Plan income, expenses and savings for a year, a quarter or any other period, by category. Then see how it compares with what really happens. A forecast never changes your accounts.</p>
      {adding && <NewForecast existing={forecasts.data ?? []} onClose={() => setAdding(false)} onSaved={(id, skipped) => go(`/forecasts/${id}`, { state: { skipped } })} />}
      <ErrorText error={forecasts.error} />
      {forecasts.isLoading ? <Loading /> : forecasts.data?.length ? (
        <div className="cards tiles">
          {forecasts.data.map((f) => {
            const left = f.incomeMinor - f.expenseMinor - f.savingMinor;
            return (
              <Link key={f.id} to={`/forecasts/${f.id}`} className="card" aria-label={`Open ${f.name}`}>
                <b>{f.name}</b>
                <span className="muted small">{periodOf(f)}, by {partName(f.months / f.parts)} · {home(f)}</span>
                <span className="facts">
                  <span><span className="muted">Income</span><b className="num">{money(f.incomeMinor, f.currency)}</b></span>
                  <span><span className="muted">Expenses</span><b className="num">{money(f.expenseMinor, f.currency)}</b></span>
                  <span><span className="muted">Savings</span><b className="num">{money(f.savingMinor, f.currency)}</b></span>
                  <span><span className="muted">{left < 0 ? "Missing" : "Left over"}</span><b className={`num${left < 0 ? " neg" : ""}`}>{money(Math.abs(left), f.currency)}</b></span>
                </span>
              </Link>
            );
          })}
        </div>
      ) : !adding && <Empty>No forecasts yet.</Empty>}
    </main>
  );
}

/** Planned amounts that came from real ones can tell of private entries. */
function SharedHint() {
  return <p className="warn">Everyone in the community will see the planned amounts, also those that came from entries only you can see. Check the rows first.</p>;
}

/** Which accounts' entries count. */
export function AccountChoice({ accounts, chosen, onChange }: { accounts: Account[]; chosen: string[]; onChange: (ids: string[]) => void }) {
  return (
    <fieldset className="offers">
      <legend>Accounts it is compared with</legend>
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
  const [name, setName] = useState(`Year ${nextYear.slice(0, 4)}`);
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
    <form className="card" aria-label="New forecast" onSubmit={(e) => {
      e.preventDefault();
      if (!copyOf && !(Number.isInteger(n) && n >= 1 && n <= 60)) return setWrong("A forecast has 1 to 60 months");
      setWrong("");
      const part = eachChoices.includes(Number(each)) ? Number(each) : 1;
      save.mutate({ name, currency, start, months: n, parts: n / part, accountIds: chosen, from: copyOf ? "copy" : from, copyOf }, { onSuccess: (made) => onSaved(made.id, made.skipped) });
    }}>
      <h3>New forecast</h3>
      <div className="fields">
        <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required autoFocus /></Field>
        <Field label="Start with" wide>
          <select value={from} onChange={(e) => setFrom(e.target.value)}>
            <option value="actual">What was really earned and spent in the period before</option>
            {budgets && <option value="budgets">The monthly budgets of your categories</option>}
            <option value="empty">An empty table</option>
            {existing.map((f) => <option key={f.id} value={`copy:${f.id}`}>A copy of {f.name}</option>)}
          </select>
        </Field>
        <Field label="First month"><input type="month" value={start} onChange={(e) => setStart(e.target.value)} required /></Field>
        {!copyOf && (
          <>
            <Field label="Months"><input inputMode="numeric" value={months} onChange={(e) => setMonths(e.target.value)} required /></Field>
            <Field label="An amount for every">
              <select value={eachChoices.includes(Number(each)) ? each : "1"} onChange={(e) => setEach(e.target.value)}>{(eachChoices.length ? eachChoices : [1]).map((m) => <option key={m} value={m}>{partName(m)}</option>)}</select>
            </Field>
            <Field label="Currency"><CurrencySelect value={currency} onChange={setCurrency} /></Field>
          </>
        )}
        <ShareSelect value={community} onChange={(v) => { setCommunity(v); setPicked(null); }} />
      </div>
      {communityOf(community) && copyOf && <SharedHint />}
      <AccountChoice accounts={everyone} chosen={chosen} onChange={setPicked} />
      <div className="row"><button className="primary" disabled={save.isPending || accounts.isLoading}>Create</button><button type="button" onClick={onClose}>Cancel</button></div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={save.error} />
    </form>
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
    <form className="card" aria-label="Edit forecast" onSubmit={(e) => { e.preventDefault(); save.mutate({ name, note: note || null, accountIds: chosen }, { onSuccess: onClose }); }}>
      <h3>Edit forecast</h3>
      <div className="fields">
        <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} maxLength={100} required /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={f} />
        <Field label="Note" wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} maxLength={2000} /></Field>
      </div>
      {communityOf(community) && !f.communityId && <SharedHint />}
      <AccountChoice accounts={accounts.data ?? []} chosen={chosen} onChange={setChosen} />
      <p className="muted small">The period and its parts stay as they are. For another period, make a new forecast that starts with a copy of this one.</p>
      <div className="row"><button className="primary" disabled={save.isPending || accounts.isLoading}>Save</button><button type="button" onClick={onClose}>Cancel</button></div>
      <ErrorText error={save.error} />
    </form>
  );
}
