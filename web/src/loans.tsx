import { Choose } from "./Choose";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Account, type Category, type Item, type LoanDetail, type LoanPreview, type Planned } from "./api";
import { amountProblem, date, decimal, minorToInput, money, monthYear, parseMoney, parsePercent, parseQuantity, today } from "./format";
import { Pager, usePages } from "./paging";
import { PanelCard, PanelForm } from "./panel";
import { useSuggestion } from "./rates";
import { ErrorText, Field, Loading, useAction, useDefaults } from "./ui";
import { t, tx } from "./t";

/** Everything that shows money which moves with a loan. */
export const loanKeys = [["loan"], ["accounts"], ["planned"], ["entries"], ["recent"], ["networth"], ["cashflow"], ["forecasts"], ["items"], ["item"]];
const canWrite = (a: Account) => a.role !== "viewer";

/** What the loan form asks, as it is typed. */
export interface LoanFields { nextDue: string; rate: string; by: "years" | "instalment"; years: string; instalment: string; kind: "annuity" | "principal"; categoryId: string; itemId: string; payAccountId: string }
export const emptyLoan = (payAccountId = ""): LoanFields => ({ nextDue: "", rate: "", by: "years", years: "", instalment: "", kind: "annuity", categoryId: "", itemId: "", payAccountId });

/** The answers for the API, or what is wrong with them. */
export function loanTerms(f: LoanFields): { terms: object } | { wrong: string } {
  const rate = parsePercent(f.rate);
  if (!f.nextDue) return { wrong: t("Enter the due date of the next instalment") };
  if (rate === null || rate < 0 || rate > 100) return { wrong: t("Enter the annual interest rate in %, e.g. 3,2") };
  const years = f.by === "years" ? parseQuantity(f.years) : null;
  const months = years === null ? null : Math.round(years * 12);
  if (f.by === "years" && (!months || months > 1200)) return { wrong: t("Enter the remaining term in years, e.g. 19,5") };
  const instalmentMinor = f.by === "instalment" ? parseMoney(f.instalment) : null;
  if (f.by === "instalment" && (!instalmentMinor || instalmentMinor <= 0)) return { wrong: amountProblem(f.instalment, t("Enter the instalment, e.g. 554,60")) };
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
      <Field label={t("Annual interest rate in %")}><input inputMode="decimal" value={f.rate} onChange={(e) => set({ rate: e.target.value })} placeholder="3,2" /></Field>
      <Field label={t("Next instalment")}><input type="date" value={f.nextDue} onChange={(e) => set({ nextDue: e.target.value })} /></Field>
      <Field label={t("Known values")}><select value={f.by} onChange={(e) => set({ by: e.target.value as LoanFields["by"] })}><option value="years">{t("Years left")}</option><option value="instalment">{t("Instalment")}</option></select></Field>
      {f.by === "years" ? <Field label={t("Years left")}><input inputMode="decimal" value={f.years} onChange={(e) => set({ years: e.target.value })} placeholder="20" /></Field>
        : <Field label={t("Monthly instalment")}><input inputMode="decimal" value={f.instalment} onChange={(e) => set({ instalment: e.target.value })} placeholder="554,60" /></Field>}
      {p && (p.months === null ? <p className="warn wide-line">{p.note}</p>
        : <p className="wide-line">{tx("{0} per month until {1}, total interest {2}{3}", <b>{money(p.instalmentMinor, currency)}</b>, monthYear(p.lastDue!.slice(0, 7)), money(p.interestMinor, currency), f.kind === "principal" ? t(". The instalment decreases every month.") : ".")}</p>)}
      <details className="wide-line">
        <summary className="muted">{t("More")}</summary>
        <div className="fields" style={{ marginTop: 10 }}>
          <Field label={t("Paid from")}><select value={f.payAccountId} onChange={(e) => set({ payAccountId: e.target.value })}>
            <option value="">{t("Select when paying")}</option>{accounts.data?.filter((a) => canWrite(a) && a.type !== "loan" && a.id !== loanId).map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </select></Field>
          <Field label={t("Category of the interest")}><Choose value={f.categoryId} onChange={(e) => set({ categoryId: e.target.value })}>
            <option value="">{t("None")}</option>{categories.data?.filter((c) => c.kind === "expense").map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
          </Choose></Field>
          {!assetAsked && <AssetSelect value={f.itemId} onChange={(itemId) => set({ itemId })} />}
          <Field label={t("Every month")}><select value={f.kind} onChange={(e) => set({ kind: e.target.value as LoanFields["kind"] })}>
            <option value="annuity">{t("The same instalment")}</option><option value="principal">{t("Equal principal, decreasing instalment")}</option>
          </select></Field>
        </div>
      </details>
    </>
  );
}

export function AssetSelect({ value, onChange, label = t("Purpose") }: { value: string; onChange: (id: string) => void; label?: string }) {
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  return <Field label={label}><Choose value={value} onChange={(e) => onChange(e.target.value)}><option value="">{t("No asset")}</option>{items.data?.filter((i) => i.status === "active").map((i) => <option key={i.id} value={i.id}>{i.name}</option>)}</Choose></Field>;
}

export type LoanAction = "pay" | "repay" | "rate" | "terms" | "plan";
const useLoan = (id: string) => useQuery({ queryKey: ["loan", id], queryFn: () => api.get<LoanDetail>(`/api/loans/${id}`) });

/** A loan on its account: what is next and what it costs. Everything it offers opens in the page's panel (LoanPanel). */
export function LoanCard({ account, replaced, onOpen }: { account: Account; /** What the plan took the place of in Planned. */ replaced: string[]; onOpen: (what: LoanAction) => void }) {
  const detail = useLoan(account.id);
  if (detail.isLoading) return <Loading />;
  if (!detail.data) return <ErrorText error={detail.error} />;
  const { loan, plan, payments } = detail.data;
  const show = (minor: number) => money(minor, loan.currency);
  const next = plan[0];
  if (!loan.hasTerms) {
    if (!loan.canEdit || loan.owedMinor <= 0) return null;
    return <div className="row"><button type="button" className="small" onClick={() => onOpen("terms")}>{t("Add interest and instalments")}</button></div>;
  }
  return (
    <div className="stack">
      {next ? (
        <div className="metrics two">
          <div><span className="muted small">{t("Next instalment")}</span><div className="num">{show(next.instalmentMinor)}</div><span className="muted small">{tx("{0}{1}{2}{3} of which interest", date(next.dueOn), next.dueOn < today() && <span className="neg">{" "}{t("late")}</span>, <br />, show(next.interestMinor))}</span></div>
          <div><span className="muted small">{t("Last instalment")}</span><div className="num">{date(plan[plan.length - 1].dueOn)}</div><span className="muted small">{tx("{0} remaining", plan.length)}</span></div>
          <div><span className="muted small">{t("Remaining interest")}</span><div className="num">{show(plan.reduce((t, r) => t + r.interestMinor, 0))}</div><span className="muted small">{tx("at {0} per year", percent(next.rate))}</span></div>
          <div><span className="muted small">{t("Interest paid")}</span><div className="num">{payments.some((p) => p.hidden) ? "—" : show(payments.filter((p) => p.paidOn <= today()).reduce((t, p) => t + p.interestInLoanMinor, 0))}</div><span className="muted small">{t("since you added it here")}</span></div>
        </div>
      ) : <p className="pos">{t("Fully repaid.")}</p>}
      {replaced.length > 0 && <p className="muted small" role="status">{tx("This plan replaces {0} in Planned.", replaced.join(", "))}</p>}
      <div className="row">
        {next && loan.canEdit && <>
          <button type="button" className="small primary" onClick={() => onOpen("pay")}>{t("Pay")}</button>
          <button type="button" className="small" onClick={() => onOpen("repay")}>{t("Additional repayment")}</button>
          <button type="button" className="small" onClick={() => onOpen("rate")}>{t("New rate")}</button>
          <button type="button" className="small" onClick={() => onOpen("terms")}>{t("Change")}</button>
        </>}
        <button type="button" className="small" onClick={() => onOpen("plan")}>{t("Show the whole plan")}</button>
      </div>
    </div>
  );
}

/** What was chosen on the loan's card. */
export function LoanPanel({ account, what, onClose, onReplaced }: { account: Account; what: LoanAction; onClose: () => void; onReplaced: (names: string[]) => void }) {
  const detail = useLoan(account.id);
  if (!detail.data) return <PanelCard title={account.name} label={account.name} onClose={onClose}>{detail.isLoading ? <Loading /> : <ErrorText error={detail.error} />}</PanelCard>;
  const { loan, plan } = detail.data;
  const next = plan[0];
  if (what === "repay") return <RepayForm detail={detail.data} onClose={onClose} />;
  if (what === "rate") return <RateForm detail={detail.data} onClose={onClose} />;
  if (what === "terms") return <TermsForm detail={detail.data} onClose={onClose} onReplaced={onReplaced} />;
  if (what === "pay" && next) return <LoanPay loanId={account.id} name={account.name} currency={loan.currency} dueOn={next.dueOn} instalmentMinor={next.instalmentMinor} interestMinor={next.interestMinor} from={loan.payAccountId} onClose={onClose} />;
  return <PanelCard title={t("Plan, {0}", account.name)} label={t("Plan")} onClose={onClose}><PlanTable detail={detail.data} /></PanelCard>;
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
    <PanelForm title={t("Interest and instalments, {0}", loan.name)} label={t("Interest and instalments")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error ?? remove.error}
      onDelete={loan.hasTerms ? () => window.confirm(t("Remove interest and instalments? The loan and recorded payments are kept.")) && remove.mutate(undefined, { onSuccess: onClose }) : undefined} deleting={remove.isPending} deleteLabel={t("Remove")} onSubmit={() => {
      const answer = loanTerms(f);
      if ("wrong" in answer) return setWrong(answer.wrong);
      setWrong("");
      save.mutate(answer.terms, { onSuccess: (r) => { onReplaced(r.replaced); onClose(); } });
    }}>
      <div className="fields"><LoanInputs value={f} onChange={setF} owedMinor={loan.owedMinor} currency={loan.currency} loanId={loan.id} /></div>
    </PanelForm>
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
    <PanelForm title={t("Pay {0}", name)} submit={t("Mark as paid")} onClose={onClose} pending={pay.isPending} wrong={wrong} error={pay.error} after={<p className="muted small">{t("{app} does not execute payments.")}</p>} onSubmit={() => {
      if (!minor || minor <= 0) return setWrong(amountProblem(amount, t("Enter an amount greater than zero, e.g. 554,60")));
      if (its === null || its < 0 || its > minor) return setWrong(amountProblem(interest ?? "", t("The interest is part of the instalment")));
      const leftMinor = suggestion.needed ? parseMoney(left ?? suggestion.text) : null;
      if (suggestion.needed && (!leftMinor || leftMinor <= 0)) return setWrong(amountProblem(left ?? "", t("Enter the amount debited in {0}", paying?.currency)));
      setWrong("");
      pay.mutate({ dueOn, accountId, paidOn: on, amountMinor: minor, interestMinor: interest === null ? null : its, leftMinor, visibility: visibility || null }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={suggestion.needed ? t("Instalment in {0}", currency) : t("Instalment")}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required /></Field>
        <Field label={t("From account")}><select value={accountId} onChange={(e) => { setAccount(e.target.value); setLeft(null); }} required><option value="">{t("Select…")}</option>{mine.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
        {suggestion.needed && <Field label={t("Amount debited in {0}", paying?.currency)}><input inputMode="decimal" value={left ?? suggestion.text} onChange={(e) => setLeft(e.target.value)} required /></Field>}
        <Field label={t("Paid on")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
      </div>
      {minor !== null && its !== null && its <= minor && <p className="muted">{tx("Principal: {0}. Interest: {1}.", money(minor - its, currency), money(its, currency))}</p>}
      {suggestion.needed && <p className="muted small">{tx("{0} Enter the amount actually debited.", suggestion.hint)}</p>}
      <details>
        <summary className="muted">{t("More")}</summary>
        <div className="fields" style={{ marginTop: 10 }}>
          <Field label={t("Interest, if different according to the bank")}><input inputMode="decimal" value={interest ?? minorToInput(interestMinor)} onChange={(e) => setInterest(e.target.value)} /></Field>
          <Field label={t("Visibility of details")}><select value={visibility} onChange={(e) => setVisibility(e.target.value)}><option value="">{t("As set for the account")}</option><option value="account">{t("Everyone on the account")}</option><option value="amount_only">{t("Amount only")}</option></select></Field>
        </div>
      </details>
    </PanelForm>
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
    <PanelForm title={t("Make an additional repayment")} label={t("Additional repayment")} submit={t("Repay")} onClose={onClose} pending={repay.isPending} wrong={wrong} error={repay.error} onSubmit={() => {
      const amountMinor = parseMoney(amount);
      if (!amountMinor || amountMinor <= 0) return setWrong(amountProblem(amount, t("Enter an amount greater than zero, e.g. 5000")));
      const leftMinor = suggestion.needed ? parseMoney(left ?? suggestion.text) : null;
      if (suggestion.needed && (!leftMinor || leftMinor <= 0)) return setWrong(amountProblem(left ?? "", t("Enter the amount debited in {0}", paying?.currency)));
      setWrong("");
      repay.mutate({ accountId, paidOn: on, amountMinor, leftMinor, shorter }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("Amount in {0}", loan.currency)}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} placeholder="0,00" required /></Field>
        <Field label={t("From account")}><select value={accountId} onChange={(e) => { setAccount(e.target.value); setLeft(null); }} required><option value="">{t("Select…")}</option>{mine.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}</select></Field>
        {suggestion.needed && <Field label={t("Amount debited in {0}", paying?.currency)}><input inputMode="decimal" value={left ?? suggestion.text} onChange={(e) => setLeft(e.target.value)} required /></Field>}
        <Field label={t("Paid on")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <Field label={t("Effect")} wide><select value={shorter ? "s" : "l"} onChange={(e) => setShorter(e.target.value === "s")}><option value="s">{t("Shorter term, same instalment")}</option><option value="l">{t("Lower instalment, same term")}</option></select></Field>
      </div>
    </PanelForm>
  );
}

function RateForm({ detail: { loan, rates }, onClose }: { detail: LoanDetail; onClose: () => void }) {
  const [from, setFrom] = useState(today());
  const [rate, setRate] = useState("");
  const [wrong, setWrong] = useState("");
  const add = useAction((b: object) => api.put(`/api/loans/${loan.id}/rates`, b), loanKeys);
  const remove = useAction((day: string) => api.del(`/api/loans/${loan.id}/rates/${day}`), loanKeys);
  return (
    <PanelForm title={t("New interest rate")} label={t("New rate")} onClose={onClose} pending={add.isPending} wrong={wrong} error={add.error ?? remove.error} onSubmit={() => {
      const value = parsePercent(rate);
      if (value === null || value < 0 || value > 100) return setWrong(t("Enter the annual interest rate in %, e.g. 3,2"));
      setWrong("");
      add.mutate({ from, rate: value }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("Annual interest rate in %")}><input inputMode="decimal" value={rate} onChange={(e) => setRate(e.target.value)} required /></Field>
        <Field label={t("From")}><input type="date" value={from} onChange={(e) => setFrom(e.target.value)} required /></Field>
      </div>
      <p className="muted small">{t("The end date of the loan stays the same. The instalment changes from the first due date after this date.")}</p>
      {rates.length > 1 && <div className="list">{rates.map((r) => <div key={r.from}><span>{percent(r.rate)} <span className="muted">{tx("from {0}", date(r.from))}</span></span><button type="button" className="small" disabled={remove.isPending} onClick={() => remove.mutate(r.from)} aria-label={t("Remove the rate from {0}", date(r.from))}>{t("Remove")}</button></div>)}</div>}
    </PanelForm>
  );
}

function PlanTable({ detail: { loan, plan, payments } }: { detail: LoanDetail }) {
  const show = (minor: number) => money(minor, loan.currency);
  const paid = usePages(payments);
  const due = usePages(plan);
  const [fixing, setFixing] = useState<string | null>(null);
  const [interest, setInterest] = useState("");
  const [wrong, setWrong] = useState("");
  const split = useAction((b: { due: string; interestMinor: number }) => api.put(`/api/loans/${loan.id}/payments/${b.due}`, { interestMinor: b.interestMinor }), loanKeys);
  return (
    <>
      {payments.length > 0 && (
        <details>
          <summary className="muted">{tx("Paid so far ({0})", payments.length)}</summary>
          <div className="list">
            {paid.shown.map((p) => (
              <div key={p.dueOn}>
                {fixing === p.dueOn ? (
                  <form className="row" onSubmit={(e) => {
                    e.preventDefault();
                    const interestMinor = parseMoney(interest);
                    if (!interestMinor || interestMinor <= 0 || interestMinor >= p.paidMinor) return setWrong(amountProblem(interest, t("The interest must be greater than zero and below the total instalment")));
                    setWrong("");
                    split.mutate({ due: p.dueOn, interestMinor }, { onSuccess: () => setFixing(null) });
                  }}>
                    <label className="row small">{tx("Interest in {0}", p.paidCurrency)}{" "}<input inputMode="decimal" value={interest} onChange={(e) => setInterest(e.target.value)} style={{ width: 110 }} autoFocus /></label>
                    <button className="small primary" disabled={split.isPending}>{t("Save")}</button><button type="button" className="small" onClick={() => setFixing(null)}>{t("Cancel")}</button>
                  </form>
                ) : <>
                  <span>{date(p.dueOn)} <span className="muted small">{p.hidden ? t("its interest is private") : t("{0} interest", money(p.interestMinor ?? 0, p.paidCurrency))}</span></span>
                  <span className="row"><span className="num">{p.hidden ? "" : money(p.paidMinor, p.paidCurrency)}</span>
                    {p.mine && <button type="button" className="small" onClick={() => { setFixing(p.dueOn); setInterest(minorToInput(p.interestMinor)); }} aria-label={t("Correct the interest of {0}", date(p.dueOn))}>{t("Correct")}</button>}</span>
                </>}
              </div>
            ))}
          </div>
          <Pager pages={paid.pages} of="payments" />
          <p className="muted small">{t("To reverse a payment, delete one of its two entries in the ledger. The other entry is deleted automatically.")}</p>
          {wrong && <p className="error">{wrong}</p>}
          <ErrorText error={split.error} />
        </details>
      )}
      <div className="scroll plan">
        <table>
          <thead><tr><th>{t("Due")}</th><th className="num">{t("Instalment")}</th><th className="num">{t("Interest")}</th><th className="num hide-sm">{t("Principal")}</th><th className="num">{t("Remaining")}</th></tr></thead>
          <tbody>{due.shown.map((r) => <tr key={r.dueOn}><td className="nowrap">{date(r.dueOn)}</td><td className="num">{show(r.instalmentMinor)}</td><td className="num">{show(r.interestMinor)}</td><td className="num hide-sm">{show(r.principalMinor)}</td><td className="num">{show(r.leftMinor)}</td></tr>)}</tbody>
        </table>
      </div>
      <Pager pages={due.pages} of="instalments" />
    </>
  );
}
