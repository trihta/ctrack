import { Attached } from "../documents";
import { useQuery } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useLocation, useNavigate } from "react-router";
import { api, ApiError, type Account, type Category, type Payee, type Planned as Plan } from "../api";
import type { Bill } from "../bill";
import { amountProblem, date, minorToInput, money, parseMoney, today } from "../format";
import { communityOf, createIn, saveIn, settle, startHome } from "../home";
import { useSuggestion } from "../rates";
import { CurrencySelect } from "../CurrencySelect";
import { Icon } from "../icons";
import { PayPlanned } from "../loans";
import { dueUntil, in30Days, inAYear, repeats, sumDue } from "../planned";
import { Empty, ErrorText, Field, Loading, Section, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";

const keys = [["planned"]];
const paidKeys = [...keys, ["entries"], ["accounts"], ["recent"], ["networth"], ["cashflow"], ["item"], ["items"], ["projects"]];

/** What is due and what is expected: bills, repeating costs, one-off plans and loan instalments. */
export function Planned() {
  const plans = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Plan[]>("/api/planned") });
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });
  const home = useHomeName();
  const [panel, setPanel] = useState<{ kind: "new" } | { kind: "edit" | "pay"; id: string } | null>(null);

  // Scanned payment slips arrive with the navigation, never in the address.
  const location = useLocation();
  const go = useNavigate();
  const [bills, setBills] = useState<Bill[]>([]);
  useEffect(() => {
    const found = (location.state as { bills?: Bill[] } | null)?.bills;
    if (!found?.length) return;
    setBills(found);
    setPanel(null);
    go(".", { replace: true, state: null });
  }, [location.state, go]);

  const list = plans.data ?? [];
  const chosen = panel && "id" in panel ? list.find((p) => p.id === panel.id) : undefined;
  const loans = (accounts.data ?? []).filter((a) => a.type === "loan");
  const overdue = list.filter((p) => p.nextDue < today());
  const close = () => setPanel(null);
  const name = (id: string | null) => accounts.data?.find((a) => a.id === id)?.name;
  const owed = Object.entries(loans.reduce<Record<string, number>>((t, a) => ({ ...t, [a.currency]: (t[a.currency] ?? 0) + Math.max(-a.balanceMinor, 0) }), {}));
  const belongs = (p: Plan) => p.series ? p.itemName ?? "" : name(p.toAccountId) ?? p.itemName ?? categories.data?.find((c) => c.id === p.categoryId)?.name ?? "";

  return (
    <main className="page">
      <div className="head">
        <h1>Planned</h1>
        <button type="button" className="primary" onClick={() => { setBills([]); setPanel({ kind: "new" }); }}><Icon name="plus" size={16} />New planned cost</button>
      </div>
      <div className="stats">
        <div><span>Overdue</span><b className={overdue.length ? "neg" : undefined}>{sumDue(overdue.map((p) => ({ plan: p, on: p.nextDue, minor: p.expectedMinor })))}</b></div>
        <div><span>Next 30 days</span><b>{sumDue(dueUntil(list, in30Days()).filter((d) => d.on >= today()))}</b></div>
        <div><span>Next 12 months</span><b>{sumDue(dueUntil(list, inAYear()).filter((d) => d.on >= today()))}</b></div>
        <div><span>Loans outstanding</span><b>{owed.length ? owed.map(([currency, minor]) => money(minor, currency)).join(" + ") : "—"}</b></div>
      </div>

      {list.some((p) => p.expectedMinor === null) && <p className="muted small">Without those that have no amount: {list.filter((p) => p.expectedMinor === null).map((p) => p.name).join(", ")}.</p>}

      <div className="split">
        <div className="main stack">
          {plans.isLoading ? <Loading /> : list.length ? (
            <div className="scroll">
              <table>
                <thead><tr><th>Due</th><th>What</th><th className="hide-sm">Repeats</th><th className="hide-sm">For</th><th className="hide-sm">Belongs to</th><th className="num">Amount</th><th aria-label="Actions" /></tr></thead>
                <tbody>
                  {list.map((p) => (
                    <tr key={p.id} className={chosen?.id === p.id ? "selected" : undefined}>
                      <td className="nowrap">{date(p.nextDue)}{p.daysLeft < 0 && <div className="neg small">{-p.daysLeft} {p.daysLeft === -1 ? "day" : "days"} late</div>}{p.daysLeft === 0 && <div className="warn small">Today</div>}</td>
                      <td><b>{p.name}</b>{p.interestMinor !== undefined && p.interestMinor !== null && <div className="muted small">{money(p.interestMinor, p.currency)} of it interest</div>}{p.note && <div className="muted small">{p.note}</div>}</td>
                      <td className="hide-sm muted">{repeats(p)}</td>
                      <td className="hide-sm muted">{belongs(p)}</td>
                      <td className="hide-sm muted">{home(p)}</td>
                      <td className="num">{money(p.expectedMinor, p.currency)}</td>
                      <td className="right actions">
                        {p.canEdit && <>
                          <button type="button" className="small" aria-label={`Pay ${p.name}`} onClick={() => { setBills([]); setPanel({ kind: "pay", id: p.id }); }}>Pay</button>
                          {!p.series && <button type="button" className="small" aria-label={`Edit ${p.name}`} onClick={() => { setBills([]); setPanel({ kind: "edit", id: p.id }); }}>Edit</button>}
                        </>}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          ) : <Empty>Nothing planned yet. Scan a payment slip, or add rent, insurance, a loan instalment or a one-off cost.</Empty>}

          {loans.length > 0 && (
            <Section title="Loans">
              <div className="scroll">
                <table>
                  <thead><tr><th>Loan</th><th className="num">Outstanding</th><th className="num">Instalment</th><th>Next due</th></tr></thead>
                  <tbody>
                    {loans.map((a) => {
                      const next = list.find((p) => p.toAccountId === a.id);
                      return <tr key={a.id}><td><b>{a.name}</b></td><td className="num">{money(Math.max(-a.balanceMinor, 0), a.currency)}</td><td className="num">{next ? money(next.expectedMinor, next.currency) : "—"}</td><td>{next ? date(next.nextDue) : <span className="muted">Add its interest and instalments under Accounts</span>}</td></tr>;
                    })}
                  </tbody>
                </table>
              </div>
            </Section>
          )}
        </div>

        {bills.length > 0 ? (
          <BillPanel key={bills.length} bill={bills[0]} more={bills.length - 1} accounts={accounts.data ?? []} categories={categories.data ?? []}
            onNext={() => setBills(bills.slice(1))} />
        ) : panel?.kind === "new" ? <PlanForm accounts={accounts.data ?? []} categories={categories.data ?? []} onClose={close} />
          : chosen?.series ? <div className="panel"><PayPlanned key={chosen.id + chosen.nextDue} plan={chosen} onClose={close} /></div>
          : chosen && panel?.kind === "edit" ? <PlanForm key={chosen.id} plan={chosen} accounts={accounts.data ?? []} categories={categories.data ?? []} onClose={close} />
          : chosen && panel?.kind === "pay" ? <PayForm key={chosen.id} plan={chosen} accounts={accounts.data ?? []} categories={categories.data ?? []} onClose={close} /> : null}
      </div>
    </main>
  );
}

function PanelHead({ title, onClose }: { title: string; onClose: () => void }) {
  return <div className="head"><h3>{title}</h3><button type="button" className="icon" aria-label="Close" onClick={onClose}><Icon name="close" size={18} /></button></div>;
}

const writable = (accounts: Account[]) => accounts.filter((a) => a.role !== "viewer");

function AccountSelect({ label, value, onChange, accounts, empty }: { label: string; value: string; onChange: (v: string) => void; accounts: Account[]; empty?: string }) {
  return (
    <Field label={label}>
      <select value={value} onChange={(e) => onChange(e.target.value)} required={empty === undefined}>
        <option value="">{empty ?? "Choose…"}</option>
        {accounts.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
      </select>
    </Field>
  );
}

function CategorySelect({ value, onChange, categories }: { value: string; onChange: (v: string) => void; categories: Category[] }) {
  return (
    <Field label="Category">
      <select value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">None</option>
        {categories.filter((c) => c.kind === "expense").map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
      </select>
    </Field>
  );
}

function PlanForm({ plan, accounts, categories, onClose }: { plan?: Plan; accounts: Account[]; categories: Category[]; onClose: () => void }) {
  const defaults = useDefaults();
  const [name, setName] = useState(plan?.name ?? "");
  const [amount, setAmount] = useState(minorToInput(plan?.expectedMinor));
  const [due, setDue] = useState(plan?.nextDue ?? today());
  const [seenDue] = useState(plan?.nextDue); // when this was opened: someone may pay it before it is saved
  const [every, setEvery] = useState(plan?.intervalUnit ?? "");
  const [count, setCount] = useState(String(plan?.intervalCount ?? 1));
  const [categoryId, setCategoryId] = useState(plan?.categoryId ?? "");
  const [accountId, setAccountId] = useState(plan ? plan.accountId ?? "" : defaults.defaultAccountId ?? "");
  const [loanId, setLoanId] = useState(plan?.toAccountId ?? "");
  const [note, setNote] = useState(plan?.note ?? "");
  const [community, setCommunity] = useState(startHome(plan, defaults.defaultCommunityId));
  const [formError, setFormError] = useState("");
  const planned = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Plan[]>("/api/planned") });
  // The instalments of a loan with a plan are here already.
  const loans = accounts.filter((a) => a.type === "loan" && (a.id === plan?.toAccountId || !planned.data?.some((p) => p.series && p.id === a.id)));
  const [chosenCurrency, setCurrency] = useState(plan?.currency ?? defaults.defaultCurrency);
  const loanCurrency = accounts.find((a) => a.id === loanId)?.currency;
  const currency = loanCurrency ?? chosenCurrency;
  const save = useAction((b: object) => (plan ? saveIn("planned", `/api/planned/${plan.id}`, plan.id, b, community, plan) : createIn("planned", "/api/planned", b, community)), keys);
  const remove = useAction(() => api.del(`/api/planned/${plan?.id}`), keys);
  return (
    <form className="card panel" aria-label={plan ? "Edit planned cost" : "New planned cost"} onSubmit={(e) => {
      e.preventDefault();
      const minor = amount.trim() ? parseMoney(amount) : null;
      if (amount.trim() && (!minor || minor <= 0)) return setFormError(amountProblem(amount, "Enter an amount above zero, e.g. 12,50, or leave it empty"));
      setFormError("");
      save.mutate({
        name, nextDue: due, expectedMinor: minor, intervalUnit: every || null, intervalCount: parseInt(count, 10) || 1, categoryId: loanId ? null : categoryId || null,
        accountId: accountId || null, toAccountId: loanId || null, note: note || null, iban: plan?.iban ?? null, reference: plan?.reference ?? null, currency, seenDue,
      }, { onSuccess: onClose });
    }}>
      <PanelHead title={plan ? "Edit planned cost" : "New planned cost"} onClose={onClose} />
      <div className="fields">
        <Field label="What" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Rent, insurance, photographer…" /></Field>
        <Field label="Amount"><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} placeholder="0,00" /></Field>
        {loanCurrency || plan?.forProject ? currency !== defaults.defaultCurrency && <p className="muted small wide">The amount is in {currency}, like the {loanCurrency ? "loan" : "project"}.</p>
          : <Field label="Currency"><CurrencySelect value={currency} onChange={setCurrency} /></Field>}
        <Field label={every ? "Next due" : "Due"}><input type="date" value={due} onChange={(e) => setDue(e.target.value)} required /></Field>
        <Field label="Repeats">
          <select value={every} onChange={(e) => setEvery(e.target.value)}>
            <option value="">Once</option><option value="day">Days</option><option value="week">Weeks</option><option value="month">Months</option><option value="year">Years</option>
          </select>
        </Field>
        {every && <Field label={`Every how many ${every}s`}><input inputMode="numeric" value={count} onChange={(e) => setCount(e.target.value)} /></Field>}
        {loans.length > 0 && <AccountSelect label="Pays off" value={loanId} onChange={setLoanId} accounts={loans} empty="No loan" />}
        {!loanId && <CategorySelect value={categoryId} onChange={setCategoryId} categories={categories} />}
        <AccountSelect label="Usually paid from" value={accountId} onChange={setAccountId} accounts={writable(accounts).filter((a) => a.id !== loanId)} empty="Decide when paying" />
        <Field label="Note" wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={plan} />
      </div>
      {plan && <Attached kind="planned" id={plan.id} community={plan.communityId} />}
      <div className="row">
        <button className="primary" disabled={save.isPending}>Save</button>
        {plan && <button type="button" className="danger" onClick={() => {
          if (window.confirm(`Delete ${plan.name}? What was already paid stays in the ledger.`)) remove.mutate(undefined, { onSuccess: onClose });
        }}>Delete</button>}
      </div>
      {formError && <p className="error">{formError}</p>}
      <ErrorText error={save.error ?? remove.error} />
    </form>
  );
}

function PayForm({ plan, accounts, categories, onClose }: { plan: Plan; accounts: Account[]; categories: Category[]; onClose: () => void }) {
  const defaults = useDefaults();
  const loan = accounts.find((a) => a.id === plan.toAccountId);
  const from = writable(accounts).filter((a) => a.id !== plan.toAccountId);
  const [typed, setTyped] = useState<string | null>(null);
  const [arrived, setArrived] = useState(minorToInput(plan.expectedMinor));
  const [on, setOn] = useState(today());
  const [accountId, setAccountId] = useState(plan.accountId ?? (from.length === 1 ? from[0].id : from.find((a) => a.id === defaults.defaultAccountId)?.id ?? ""));
  const [categoryId, setCategoryId] = useState(plan.categoryId ?? "");
  const [visibility, setVisibility] = useState<string>(defaults.defaultVisibility ?? "");
  const [formError, setFormError] = useState("");
  // The plan is in one currency and the account in another: what leaves the account is suggested until the person types it.
  const paying = accounts.find((a) => a.id === accountId);
  const toLoan = loan && paying && loan.currency !== paying.currency ? loan : null;
  const suggestion = useSuggestion(toLoan ? parseMoney(arrived) : plan.expectedMinor, plan.currency, paying?.currency, on);
  const amount = typed ?? (suggestion.needed ? suggestion.text : minorToInput(plan.expectedMinor));
  const pay = useAction((b: object) => api.post(`/api/planned/${plan.id}/pay`, b), paidKeys);
  return (
    <form className="card panel" aria-label={`Pay ${plan.name}`} onSubmit={(e) => {
      e.preventDefault();
      const minor = parseMoney(amount);
      if (!minor || minor <= 0) return setFormError(amountProblem(amount, "Enter an amount above zero, e.g. 12,50"));
      const toAmountMinor = toLoan ? parseMoney(arrived) : null;
      if (toLoan && (!toAmountMinor || toAmountMinor <= 0)) return setFormError(amountProblem(arrived, `Enter how much arrived in ${toLoan.currency}`));
      setFormError("");
      pay.mutate({ dueOn: plan.nextDue, accountId, paidOn: on, amountMinor: minor, toAmountMinor, visibility: visibility || null, categoryId: categoryId || null }, { onSuccess: onClose });
    }}>
      <PanelHead title={`Mark ${plan.name} as paid`} onClose={onClose} />
      <p className="muted">This writes the {plan.toAccountId ? "transfer to the loan" : "expense"} into the ledger. cTrack doesn't pay anything itself.</p>
      <div className="fields">
        <Field label={suggestion.needed ? `Left the account in ${paying?.currency}` : "Amount"}><input inputMode="decimal" value={amount} onChange={(e) => setTyped(e.target.value)} required /></Field>
        {toLoan && <Field label={`Arrived in ${toLoan.currency}`}><input inputMode="decimal" value={arrived} onChange={(e) => setArrived(e.target.value)} required /></Field>}
        <Field label="Paid on"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <AccountSelect label="From account" value={accountId} onChange={(v) => { setAccountId(v); setTyped(null); }} accounts={from} />
        {!plan.toAccountId && <CategorySelect value={categoryId} onChange={setCategoryId} categories={categories} />}
        <VisibilitySelect value={visibility} onChange={setVisibility} />
      </div>
      {suggestion.needed && <p className="muted small">Planned as {money(plan.expectedMinor, plan.currency)}. {suggestion.hint} Enter what really left the account.{plan.forProject && " The project is in another currency, so this payment won't count as its spending."}</p>}
      <button className="primary" disabled={pay.isPending}>Mark as paid</button>
      {formError && <p className="error">{formError}</p>}
      <ErrorText error={pay.error} />
    </form>
  );
}

function VisibilitySelect({ value, onChange }: { value: string; onChange: (v: string) => void }) {
  return (
    <Field label="Who sees the details">
      <select value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">As the account is set</option><option value="account">Everyone on the account</option><option value="amount_only">Amount only</option>
      </select>
    </Field>
  );
}

/** A scanned payment slip: already paid (goes into the ledger) or still to pay (goes into the list). */
function BillPanel({ bill, more, accounts, categories, onNext }: { bill: Bill; more: number; accounts: Account[]; categories: Category[]; onNext: () => void }) {
  const defaults = useDefaults();
  const payees = useQuery({ queryKey: ["payees"], queryFn: () => api.get<Payee[]>("/api/payees") });
  const usual = payees.data?.find((p) => p.name.trim().toLowerCase() === bill.recipient.toLowerCase())?.defaultCategoryId ?? "";
  const from = writable(accounts);
  const [name, setName] = useState(bill.recipient);
  const [amount, setAmount] = useState(minorToInput(bill.amountMinor));
  const [due, setDue] = useState(bill.dueOn ?? bill.payOn ?? today());
  const [note, setNote] = useState(bill.purpose);
  const [chosenCategory, setCategory] = useState<string | null>(null);
  const category = chosenCategory ?? usual;
  const [paid, setPaid] = useState(false);
  const [on, setOn] = useState(today());
  const [typed, setTyped] = useState<string | null>(null);
  const [accountId, setAccountId] = useState(from.some((a) => a.id === defaults.defaultAccountId) ? defaults.defaultAccountId! : "");
  const [visibility, setVisibility] = useState<string>(defaults.defaultVisibility ?? "");
  const [community, setCommunity] = useState(defaults.defaultCommunityId ?? "");
  const [formError, setFormError] = useState("");
  // Payment slips are in euros; an account in another currency was charged something else.
  const paying = accounts.find((a) => a.id === (accountId || (from.length === 1 ? from[0].id : "")));
  const suggestion = useSuggestion(parseMoney(amount), "EUR", paid ? paying?.currency : undefined, on);
  const left = typed ?? suggestion.text;
  // Saving and paying are two steps; if the second fails, trying again must not save the bill twice.
  const [savedId, setSavedId] = useState<string | null>(null);

  const save = useAction(async (allowDuplicate: boolean) => {
    const minor = parseMoney(amount);
    const account = accountId || (from.length === 1 ? from[0].id : "");
    let id = savedId;
    if (!id) {
      id = (await api.post<{ id: string }>("/api/planned", {
        name, nextDue: due, expectedMinor: minor, intervalUnit: null, categoryId: category || null, accountId: account || null, toAccountId: null,
        note: note || null, iban: bill.iban, reference: bill.reference || null, communityId: communityOf(community), allowDuplicate, currency: "EUR",
      })).id;
      setSavedId(id);
    }
    if (paid) await api.post(`/api/planned/${id}/pay`, { dueOn: due, accountId: account, paidOn: on, amountMinor: suggestion.needed ? parseMoney(left) : minor, visibility: visibility || null, categoryId: category || null });
    else await settle("planned", id, community);
  }, paidKeys);
  const duplicate = !savedId && save.error instanceof ApiError && save.error.status === 409;

  const submit = (allowDuplicate: boolean) => {
    const minor = parseMoney(amount);
    if (!minor || minor <= 0) return setFormError(amountProblem(amount, "Enter an amount above zero, e.g. 12,50"));
    if (paid && !accountId && from.length !== 1) return setFormError("Choose the account it was paid from");
    if (suggestion.needed && !((parseMoney(left) ?? 0) > 0)) return setFormError(amountProblem(left, `Enter how much left the account in ${paying?.currency}`));
    setFormError("");
    save.mutate(allowDuplicate, { onSuccess: onNext });
  };

  return (
    <form className="card panel" aria-label="Payment slip" onSubmit={(e) => { e.preventDefault(); submit(false); }}>
      <PanelHead title={more ? `Payment slip, ${more} more to review` : "Payment slip"} onClose={onNext} />
      <p className="muted small">Read from the slip's QR code. The photo stays on this device.</p>
      <div className="seg" role="group" aria-label="Paid?">
        <button type="button" aria-pressed={!paid} disabled={!!savedId} onClick={() => setPaid(false)}>Not paid yet</button>
        <button type="button" aria-pressed={paid} onClick={() => setPaid(true)}>Paid already</button>
      </div>
      <div className="fields">
        <Field label="To" wide><input value={name} onChange={(e) => setName(e.target.value)} required /></Field>
        <Field label="Amount"><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required /></Field>
        {suggestion.needed && <Field label={`Left the account in ${paying?.currency}`}><input inputMode="decimal" value={left} onChange={(e) => setTyped(e.target.value)} required /></Field>}
        <Field label="Due"><input type="date" value={due} onChange={(e) => setDue(e.target.value)} required /></Field>
        <Field label="Purpose" wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <CategorySelect value={category} onChange={setCategory} categories={categories} />
        {paid && <Field label="Paid on"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>}
        <AccountSelect label={paid ? "From account" : "Usually paid from"} value={accountId || (from.length === 1 ? from[0].id : "")} onChange={setAccountId} accounts={from} empty={paid ? undefined : "Decide when paying"} />
        {paid ? <VisibilitySelect value={visibility} onChange={setVisibility} /> : <ShareSelect value={community} onChange={setCommunity} />}
      </div>
      <p className="muted small">IBAN {bill.iban}{bill.reference && `, reference ${bill.reference}`}</p>
      <div className="row">
        <button className="primary" disabled={save.isPending}>{paid ? "Add to ledger" : "Add to planned"}</button>
        {duplicate && <button type="button" disabled={save.isPending} onClick={() => submit(true)}>Add anyway</button>}
      </div>
      {formError && <p className="error">{formError}</p>}
      <ErrorText error={save.error} />
    </form>
  );
}
