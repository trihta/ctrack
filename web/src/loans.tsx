import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Account, type Category, type Item, type LoanDetail, type LoanPreview, type Planned } from "./api";
import { amountProblem, date, decimal, minorToInput, money, monthYear, parseMoney, parsePercent, parseQuantity, today } from "./format";
import { useSuggestion } from "./rates";
import { ErrorText, Field, Loading, useAction, useDefaults } from "./ui";

/** Everything that shows money which moves with a loan. */
export const loanKeys = [["loan"], ["accounts"], ["planned"], ["entries"], ["recent"], ["networth"], ["cashflow"], ["forecasts"], ["items"], ["item"]];
const canWrite = (a: Account) => a.role !== "viewer";

/** What the loan form asks, as it is typed. */
export interface LoanFields { nextDue: string; rate: string; by: "years" | "instalment"; years: string; instalment: string; kind: "annuity" | "principal"; categoryId: string; itemId: string; payAccountId: string }
export const emptyLoan = (payAccountId = ""): LoanFields => ({ nextDue: "", rate: "", by: "years", years: "", instalment: "", kind: "annuity", categoryId: "", itemId: "", payAccountId });

/** The answers for the API, or what is wrong with them. */
export function loanTerms(f: LoanFields): { terms: object } | { wrong: string } {
  const rate = parsePercent(f.rate);
  if (!f.nextDue) return { wrong: "Enter when the next instalment is due" };
  if (rate === null || rate < 0 || rate > 100) return { wrong: "Enter the interest rate in % a year, e.g. 3,2" };
  const years = f.by === "years" ? parseQuantity(f.years) : null;
  const months = years === null ? null : Math.round(years * 12);
  if (f.by === "years" && (!months || months > 1200)) return { wrong: "Enter how many years are left, e.g. 19,5" };
  const instalmentMinor = f.by === "instalment" ? parseMoney(f.instalment) : null;
  if (f.by === "instalment" && (!instalmentMinor || instalmentMinor <= 0)) return { wrong: amountProblem(f.instalment, "Enter the instalment, e.g. 554,60") };
  return { terms: { nextDue: f.nextDue, rate, months, instalmentMinor, kind: f.kind, categoryId: f.categoryId || null, itemId: f.itemId || null, payAccountId: f.payAccountId || null } };
}

/** Rate, next instalment, how long: the rest is behind More, because most loans don't need it. */
export function LoanInputs({ value: f, onChange, owedMinor, currency, loanId, assetAsked }: {
  value: LoanFields; onChange: (f: LoanFields) => void; owedMinor: number | null; currency: string; loanId?: string; /** The form asks for the asset itself. */ assetAsked?: boolean;
}) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });
  const set = (change: Partial<LoanFields>) => onChange({ ...f, ...change });
  const answer = loanTerms(f);
  const ready = !!owedMinor && owedMinor > 0 && "terms" in answer;
  const preview = useQuery({
    queryKey: ["loan-preview", owedMinor, currency, answer], enabled: ready, retry: false, placeholderData: (before) => before,
    queryFn: () => api.post<LoanPreview>("/api/loans/preview", { owedMinor, currency, terms: "terms" in answer ? answer.terms : null }),
  });
  const p = ready ? preview.data : undefined;
  return (
    <>
      <Field label="Interest, % a year"><input inputMode="decimal" value={f.rate} onChange={(e) => set({ rate: e.target.value })} placeholder="3,2" /></Field>
      <Field label="Next instalment"><input type="date" value={f.nextDue} onChange={(e) => set({ nextDue: e.target.value })} /></Field>
      <Field label="What do you know?"><select value={f.by} onChange={(e) => set({ by: e.target.value as LoanFields["by"] })}><option value="years">Years left</option><option value="instalment">Instalment</option></select></Field>
      {f.by === "years" ? <Field label="Years left"><input inputMode="decimal" value={f.years} onChange={(e) => set({ years: e.target.value })} placeholder="20" /></Field>
        : <Field label="Instalment a month"><input inputMode="decimal" value={f.instalment} onChange={(e) => set({ instalment: e.target.value })} placeholder="554,60" /></Field>}
      {p && (p.months === null ? <p className="warn wide-line">{p.note}</p>
        : <p className="wide-line"><b>{money(p.instalmentMinor, currency)}</b> a month until {monthYear(p.lastDue!.slice(0, 7))}, {money(p.interestMinor, currency)} interest in all{f.kind === "principal" ? ". The instalment falls every month." : "."}</p>)}
      <details className="wide-line">
        <summary className="muted">More</summary>
        <div className="fields" style={{ marginTop: 10 }}>
          <Field label="Paid from"><select value={f.payAccountId} onChange={(e) => set({ payAccountId: e.target.value })}>
            <option value="">Decide when paying</option>{accounts.data?.filter((a) => canWrite(a) && a.type !== "loan" && a.id !== loanId).map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </select></Field>
          <Field label="Category of the interest"><select value={f.categoryId} onChange={(e) => set({ categoryId: e.target.value })}>
            <option value="">None</option>{categories.data?.filter((c) => c.kind === "expense").map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
          </select></Field>
          {!assetAsked && <AssetSelect value={f.itemId} onChange={(itemId) => set({ itemId })} />}
          <Field label="Every month"><select value={f.kind} onChange={(e) => set({ kind: e.target.value as LoanFields["kind"] })}>
            <option value="annuity">The same instalment</option><option value="principal">The same part of the debt, falling instalment</option>
          </select></Field>
        </div>
      </details>
    </>
  );
}

export function AssetSelect({ value, onChange, label = "What it paid for" }: { value: string; onChange: (id: string) => void; label?: string }) {
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  return <Field label={label}><select value={value} onChange={(e) => onChange(e.target.value)}><option value="">No asset</option>{items.data?.filter((i) => i.status === "active").map((i) => <option key={i.id} value={i.id}>{i.name}</option>)}</select></Field>;
}

type Open = "pay" | "repay" | "rate" | "terms" | "plan" | null;

/** A loan on its account: what is next, what it costs, and changing it. */
export function LoanCard({ account }: { account: Account }) {
  const detail = useQuery({ queryKey: ["loan", account.id], queryFn: () => api.get<LoanDetail>(`/api/loans/${account.id}`) });
  const [open, setOpen] = useState<Open>(null);
  const [replaced, setReplaced] = useState<string[]>([]);
  if (detail.isLoading) return <Loading />;
  if (!detail.data) return <ErrorText error={detail.error} />;
  const { loan, plan, payments } = detail.data;
  const show = (minor: number) => money(minor, loan.currency);
  const next = plan[0];
  const toggle = (what: Open) => setOpen(open === what ? null : what);
  const close = () => setOpen(null);
  if (!loan.hasTerms) {
    if (!loan.canEdit || loan.owedMinor <= 0) return null;
    return open === "terms" ? <TermsForm detail={detail.data} onClose={close} onReplaced={setReplaced} /> : <div className="row"><button type="button" className="small" onClick={() => setOpen("terms")}>Add interest and instalments</button></div>;
  }
  return (
    <div className="stack">
      {next ? (
        <div className="metrics two">
          <div><span className="muted small">Next instalment</span><div className="num">{show(next.instalmentMinor)}</div><span className="muted small">{date(next.dueOn)}{next.dueOn < today() && <span className="neg"> late</span>}<br />{show(next.interestMinor)} of it interest</span></div>
          <div><span className="muted small">Last instalment</span><div className="num">{date(plan[plan.length - 1].dueOn)}</div><span className="muted small">{plan.length} to go</span></div>
          <div><span className="muted small">Interest still to come</span><div className="num">{show(plan.reduce((t, r) => t + r.interestMinor, 0))}</div><span className="muted small">at {percent(next.rate)} a year</span></div>
          <div><span className="muted small">Interest paid</span><div className="num">{payments.some((p) => p.hidden) ? "—" : show(payments.filter((p) => p.paidOn <= today()).reduce((t, p) => t + p.interestInLoanMinor, 0))}</div><span className="muted small">since you added it here</span></div>
        </div>
      ) : <p className="pos">Paid off.</p>}
      {replaced.length > 0 && <p className="muted small" role="status">The plan takes the place of {replaced.join(", ")} in Planned.</p>}
      <div className="row">
        {next && loan.canEdit && <>
          <button type="button" className="small primary" aria-expanded={open === "pay"} onClick={() => toggle("pay")}>Pay</button>
          <button type="button" className="small" aria-expanded={open === "repay"} onClick={() => toggle("repay")}>Repay more</button>
          <button type="button" className="small" aria-expanded={open === "rate"} onClick={() => toggle("rate")}>New rate</button>
          <button type="button" className="small" aria-expanded={open === "terms"} onClick={() => toggle("terms")}>Change</button>
        </>}
        <button type="button" className="small" aria-expanded={open === "plan"} onClick={() => toggle("plan")}>{open === "plan" ? "Hide the plan" : "Show the whole plan"}</button>
      </div>
      {open === "pay" && next && <LoanPay loanId={account.id} name={account.name} currency={loan.currency} dueOn={next.dueOn} instalmentMinor={next.instalmentMinor} interestMinor={next.interestMinor} from={loan.payAccountId} onClose={close} />}
      {open === "repay" && <RepayForm detail={detail.data} onClose={close} />}
      {open === "rate" && <RateForm detail={detail.data} onClose={close} />}
      {open === "terms" && <TermsForm detail={detail.data} onClose={close} onReplaced={setReplaced} />}
      {open === "plan" && <PlanTable detail={detail.data} />}
    </div>
  );
}

const percent = (rate: number) => `${decimal(rate)} %`;

function TermsForm({ detail: d, onClose, onReplaced }: { detail: LoanDetail; onClose: () => void; onReplaced: (names: string[]) => void }) {
  const { loan, plan } = d;
  const [f, setF] = useState<LoanFields>(() => ({
    ...emptyLoan(loan.payAccountId ?? ""), kind: loan.kind ?? "annuity", categoryId: loan.categoryId ?? "", itemId: loan.itemId ?? "",
    ...(plan.length > 0 && { nextDue: plan[0].dueOn, rate: decimal(plan[0].rate), years: decimal(plan.length / 12) }),
  }));
  const [wrong, setWrong] = useState("");
  const save = useAction((terms: object) => api.put<{ replaced: string[] }>(`/api/loans/${loan.id}`, terms), loanKeys);
  const remove = useAction(() => api.del(`/api/loans/${loan.id}`), loanKeys);
  return (
    <form className="fields" aria-label="Interest and instalments" onSubmit={(e) => {
      e.preventDefault();
      const answer = loanTerms(f);
      if ("wrong" in answer) return setWrong(answer.wrong);
      setWrong("");
      save.mutate(answer.terms, { onSuccess: (r) => { onReplaced(r.replaced); onClose(); } });
    }}>
      <LoanInputs value={f} onChange={setF} owedMinor={loan.owedMinor} currency={loan.currency} loanId={loan.id} />
      <div className="row wide-line">
        <button className="primary" disabled={save.isPending}>Save</button>
        <button type="button" onClick={onClose}>Cancel</button>
        {loan.hasTerms && <button type="button" className="danger" disabled={remove.isPending} onClick={() => window.confirm("Remove interest and instalments? The loan and what was paid stay.") && remove.mutate(undefined, { onSuccess: onClose })}>Remove</button>}
      </div>
      {wrong && <p className="error wide-line">{wrong}</p>}
      <ErrorText error={save.error ?? remove.error} />
    </form>
  );
}

/** One amount and one confirmation. How it is shared can be changed when the bank's letter says something else. */
export function LoanPay({ loanId, name, currency, dueOn, instalmentMinor, interestMinor, from, onClose }: {
  loanId: string; name: string; currency: string; dueOn: string; instalmentMinor: number; interestMinor: number; from: string | null; onClose: () => void;
}) {
  const defaults = useDefaults();
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const mine = (accounts.data ?? []).filter((a) => canWrite(a) && a.id !== loanId && a.type !== "loan");
  const [chosen, setAccount] = useState(from ?? defaults.defaultAccountId ?? "");
  const accountId = mine.some((a) => a.id === chosen) ? chosen : mine.length === 1 ? mine[0].id : "";
  const [on, setOn] = useState(today());
  const [amount, setAmount] = useState(minorToInput(instalmentMinor));
  const [interest, setInterest] = useState<string | null>(null);
  const [left, setLeft] = useState<string | null>(null);
  const [visibility, setVisibility] = useState<string>(defaults.defaultVisibility ?? "");
  const [wrong, setWrong] = useState("");
  const paying = mine.find((a) => a.id === accountId);
  const suggestion = useSuggestion(parseMoney(amount), currency, paying?.currency, on);
  const pay = useAction((b: object) => api.post(`/api/loans/${loanId}/pay`, b), loanKeys);
  const minor = parseMoney(amount);
  const its = interest === null ? Math.min(interestMinor, minor ?? interestMinor) : parseMoney(interest);
  return (
    <form className="card" aria-label={`Pay ${name}`} onSubmit={(e) => {
      e.preventDefault();
      if (!minor || minor <= 0) return setWrong(amountProblem(amount, "Enter an amount above zero, e.g. 554,60"));
      if (its === null || its < 0 || its > minor) return setWrong(amountProblem(interest ?? "", "The interest is part of the instalment"));
      const leftMinor = suggestion.needed ? parseMoney(left ?? suggestion.text) : null;
      if (suggestion.needed && (!leftMinor || leftMinor <= 0)) return setWrong(amountProblem(left ?? "", `Enter how much left the account in ${paying?.currency}`));
      setWrong("");
      pay.mutate({ dueOn, accountId, paidOn: on, amountMinor: minor, interestMinor: interest === null ? null : its, leftMinor, visibility: visibility || null }, { onSuccess: onClose });
    }}>
      <h3>Pay {name}</h3>
      <div className="fields">
        <Field label={suggestion.needed ? `Instalment in ${currency}` : "Instalment"}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required /></Field>
        <Field label="From account"><select value={accountId} onChange={(e) => { setAccount(e.target.value); setLeft(null); }} required><option value="">Choose…</option>{mine.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
        {suggestion.needed && <Field label={`Left the account in ${paying?.currency}`}><input inputMode="decimal" value={left ?? suggestion.text} onChange={(e) => setLeft(e.target.value)} required /></Field>}
        <Field label="Paid on"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
      </div>
      {minor !== null && its !== null && its <= minor && <p className="muted">{money(minor - its, currency)} pays off the loan, {money(its, currency)} is interest.</p>}
      {suggestion.needed && <p className="muted small">{suggestion.hint} Enter what really left the account.</p>}
      <details>
        <summary className="muted">More</summary>
        <div className="fields" style={{ marginTop: 10 }}>
          <Field label="Interest, if the bank says otherwise"><input inputMode="decimal" value={interest ?? minorToInput(interestMinor)} onChange={(e) => setInterest(e.target.value)} /></Field>
          <Field label="Who sees the details"><select value={visibility} onChange={(e) => setVisibility(e.target.value)}><option value="">As the account is set</option><option value="account">Everyone on the account</option><option value="amount_only">Amount only</option></select></Field>
        </div>
      </details>
      <div className="row"><button className="primary" disabled={pay.isPending}>Mark as paid</button><button type="button" onClick={onClose}>Cancel</button></div>
      <p className="muted small">cTrack doesn't pay anything itself.</p>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={pay.error} />
    </form>
  );
}

/** The same form for Planned, where the instalment stands among the bills. */
export const PayPlanned = ({ plan, onClose }: { plan: Planned; onClose: () => void }) => (
  <LoanPay loanId={plan.id} name={plan.name} currency={plan.currency} dueOn={plan.nextDue} instalmentMinor={plan.expectedMinor ?? 0} interestMinor={plan.interestMinor ?? 0} from={plan.accountId} onClose={onClose} />
);

function RepayForm({ detail: { loan }, onClose }: { detail: LoanDetail; onClose: () => void }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const mine = (accounts.data ?? []).filter((a) => canWrite(a) && a.id !== loan.id && a.type !== "loan");
  const [chosen, setAccount] = useState(loan.payAccountId ?? "");
  const accountId = mine.some((a) => a.id === chosen) ? chosen : mine.length === 1 ? mine[0].id : "";
  const [amount, setAmount] = useState("");
  const [left, setLeft] = useState<string | null>(null);
  const [on, setOn] = useState(today());
  const [shorter, setShorter] = useState(true);
  const [wrong, setWrong] = useState("");
  const paying = mine.find((a) => a.id === accountId);
  const suggestion = useSuggestion(parseMoney(amount), loan.currency, paying?.currency, on);
  const repay = useAction((b: object) => api.post(`/api/loans/${loan.id}/repay`, b), loanKeys);
  return (
    <form className="card" aria-label="Repay more" onSubmit={(e) => {
      e.preventDefault();
      const amountMinor = parseMoney(amount);
      if (!amountMinor || amountMinor <= 0) return setWrong(amountProblem(amount, "Enter an amount above zero, e.g. 5000"));
      const leftMinor = suggestion.needed ? parseMoney(left ?? suggestion.text) : null;
      if (suggestion.needed && (!leftMinor || leftMinor <= 0)) return setWrong(amountProblem(left ?? "", `Enter how much left the account in ${paying?.currency}`));
      setWrong("");
      repay.mutate({ accountId, paidOn: on, amountMinor, leftMinor, shorter }, { onSuccess: onClose });
    }}>
      <h3>Repay more than the instalment</h3>
      <div className="fields">
        <Field label={`Amount in ${loan.currency}`}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} placeholder="0,00" required /></Field>
        <Field label="From account"><select value={accountId} onChange={(e) => { setAccount(e.target.value); setLeft(null); }} required><option value="">Choose…</option>{mine.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
        {suggestion.needed && <Field label={`Left the account in ${paying?.currency}`}><input inputMode="decimal" value={left ?? suggestion.text} onChange={(e) => setLeft(e.target.value)} required /></Field>}
        <Field label="Paid on"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <Field label="What changes?" wide><select value={shorter ? "s" : "l"} onChange={(e) => setShorter(e.target.value === "s")}><option value="s">Shorter loan, the same instalment</option><option value="l">Lower instalment, the same end</option></select></Field>
      </div>
      <div className="row"><button className="primary" disabled={repay.isPending}>Repay</button><button type="button" onClick={onClose}>Cancel</button></div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={repay.error} />
    </form>
  );
}

function RateForm({ detail: { loan, rates }, onClose }: { detail: LoanDetail; onClose: () => void }) {
  const [from, setFrom] = useState(today());
  const [rate, setRate] = useState("");
  const [wrong, setWrong] = useState("");
  const add = useAction((b: object) => api.put(`/api/loans/${loan.id}/rates`, b), loanKeys);
  const remove = useAction((day: string) => api.del(`/api/loans/${loan.id}/rates/${day}`), loanKeys);
  return (
    <form className="card" aria-label="New rate" onSubmit={(e) => {
      e.preventDefault();
      const value = parsePercent(rate);
      if (value === null || value < 0 || value > 100) return setWrong("Enter the interest rate in % a year, e.g. 3,2");
      setWrong("");
      add.mutate({ from, rate: value }, { onSuccess: onClose });
    }}>
      <h3>New interest rate</h3>
      <div className="fields">
        <Field label="Interest, % a year"><input inputMode="decimal" value={rate} onChange={(e) => setRate(e.target.value)} required /></Field>
        <Field label="From"><input type="date" value={from} onChange={(e) => setFrom(e.target.value)} required /></Field>
      </div>
      <p className="muted small">The loan ends on the same day; the instalment changes from the first one after this date.</p>
      {rates.length > 1 && <div className="list">{rates.map((r) => <div key={r.from}><span>{percent(r.rate)} <span className="muted">from {date(r.from)}</span></span><button type="button" className="small" disabled={remove.isPending} onClick={() => remove.mutate(r.from)} aria-label={`Remove the rate from ${date(r.from)}`}>Remove</button></div>)}</div>}
      <div className="row"><button className="primary" disabled={add.isPending}>Save</button><button type="button" onClick={onClose}>Cancel</button></div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={add.error ?? remove.error} />
    </form>
  );
}

function PlanTable({ detail: { loan, plan, payments } }: { detail: LoanDetail }) {
  const show = (minor: number) => money(minor, loan.currency);
  const [fixing, setFixing] = useState<string | null>(null);
  const [interest, setInterest] = useState("");
  const [wrong, setWrong] = useState("");
  const split = useAction((b: { due: string; interestMinor: number }) => api.put(`/api/loans/${loan.id}/payments/${b.due}`, { interestMinor: b.interestMinor }), loanKeys);
  return (
    <>
      {payments.length > 0 && (
        <details>
          <summary className="muted">Paid so far ({payments.length})</summary>
          <div className="list">
            {payments.map((p) => (
              <div key={p.dueOn}>
                {fixing === p.dueOn ? (
                  <form className="row" onSubmit={(e) => {
                    e.preventDefault();
                    const interestMinor = parseMoney(interest);
                    if (!interestMinor || interestMinor <= 0 || interestMinor >= p.paidMinor) return setWrong(amountProblem(interest, "The interest is above zero and below the whole instalment"));
                    setWrong("");
                    split.mutate({ due: p.dueOn, interestMinor }, { onSuccess: () => setFixing(null) });
                  }}>
                    <label className="row small">Interest in {p.paidCurrency} <input inputMode="decimal" value={interest} onChange={(e) => setInterest(e.target.value)} style={{ width: 110 }} autoFocus /></label>
                    <button className="small primary" disabled={split.isPending}>Save</button><button type="button" className="small" onClick={() => setFixing(null)}>Cancel</button>
                  </form>
                ) : <>
                  <span>{date(p.dueOn)} <span className="muted small">{p.hidden ? "paid from an account you can't see" : `${money(p.interestMinor ?? 0, p.paidCurrency)} interest`}</span></span>
                  <span className="row"><span className="num">{p.hidden ? "" : money(p.paidMinor, p.paidCurrency)}</span>
                    {p.mine && <button type="button" className="small" onClick={() => { setFixing(p.dueOn); setInterest(minorToInput(p.interestMinor)); }} aria-label={`Correct the interest of ${date(p.dueOn)}`}>Correct</button>}</span>
                </>}
              </div>
            ))}
          </div>
          <p className="muted small">To take a payment back, delete one of its two entries in the ledger; the other goes with it.</p>
          {wrong && <p className="error">{wrong}</p>}
          <ErrorText error={split.error} />
        </details>
      )}
      <div className="scroll plan">
        <table>
          <thead><tr><th>Due</th><th className="num">Instalment</th><th className="num">Interest</th><th className="num hide-sm">Pays off</th><th className="num">Left</th></tr></thead>
          <tbody>{plan.map((r) => <tr key={r.dueOn}><td className="nowrap">{date(r.dueOn)}</td><td className="num">{show(r.instalmentMinor)}</td><td className="num">{show(r.interestMinor)}</td><td className="num hide-sm">{show(r.principalMinor)}</td><td className="num">{show(r.leftMinor)}</td></tr>)}</tbody>
        </table>
      </div>
    </>
  );
}
