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
import { Pager, usePages } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { PayPlanned } from "../loans";
import { dueUntil, in30Days, inAYear, repeats, sumDue } from "../planned";
import { Empty, Field, Loading, Section, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";
import { t, tx } from "../t";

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
  const nextBill = () => setBills(bills.slice(1));
  const { shown, pages } = usePages(list);
  const io = useImportExport()({ list: "planned", ids: list.filter((p) => !p.series).map((p) => p.id) }); // a loan's instalments come from its plan
  const name = (id: string | null) => accounts.data?.find((a) => a.id === id)?.name;
  const owed = Object.entries(loans.reduce<Record<string, number>>((t, a) => ({ ...t, [a.currency]: (t[a.currency] ?? 0) + Math.max(-a.balanceMinor, 0) }), {}));
  const belongs = (p: Plan) => p.series ? p.itemName ?? "" : name(p.toAccountId) ?? p.itemName ?? categories.data?.find((c) => c.id === p.categoryId)?.name ?? "";

  return (
    <main className="page">
      <PageHead title={t("Planned")}>{io.button}<NewButton onClick={() => { setBills([]); setPanel({ kind: "new" }); }}>{t("New planned cost")}</NewButton></PageHead>
      <Split {...io.split({ id: bills.length ? `bill:${bills.length}` : panel ? `${panel.kind}:${"id" in panel ? panel.id : ""}` : "", onClose: bills.length ? nextBill : close, panel:
        bills.length > 0 ? (
          <BillPanel key={bills.length} bill={bills[0]} more={bills.length - 1} accounts={accounts.data ?? []} categories={categories.data ?? []} onNext={nextBill} />
        ) : panel?.kind === "new" ? <PlanForm accounts={accounts.data ?? []} categories={categories.data ?? []} onClose={close} />
          : chosen?.series ? <PayPlanned key={chosen.id + chosen.nextDue} plan={chosen} onClose={close} />
          : chosen && panel?.kind === "edit" ? <PlanForm key={chosen.id} plan={chosen} accounts={accounts.data ?? []} categories={categories.data ?? []} onClose={close} />
          : chosen && panel?.kind === "pay" ? <PayForm key={chosen.id} plan={chosen} accounts={accounts.data ?? []} categories={categories.data ?? []} onClose={close} /> : null
      })}>
      <div className="stats">
        <div><span>{t("Overdue")}</span><b className={overdue.length ? "neg" : undefined}>{sumDue(overdue.map((p) => ({ plan: p, on: p.nextDue, minor: p.expectedMinor })))}</b></div>
        <div><span>{t("Next 30 days")}</span><b>{sumDue(dueUntil(list, in30Days()).filter((d) => d.on >= today()))}</b></div>
        <div><span>{t("Next 12 months")}</span><b>{sumDue(dueUntil(list, inAYear()).filter((d) => d.on >= today()))}</b></div>
        <div><span>{t("Loans outstanding")}</span><b>{owed.length ? owed.map(([currency, minor]) => money(minor, currency)).join(" + ") : "—"}</b></div>
      </div>

      {list.some((p) => p.expectedMinor === null) && <p className="muted small">{tx("Excluding costs without an amount: {0}.", list.filter((p) => p.expectedMinor === null).map((p) => p.name).join(", "))}</p>}

          {plans.isLoading ? <Loading /> : list.length ? (<div className="section">
            <div className="scroll">
              <table>
                <thead><tr><th>{t("Due")}</th><th>{t("What")}</th><th className="hide-sm">{t("Repeats")}</th><th className="hide-sm">{t("For")}</th><th className="hide-sm">{t("Belongs to")}</th><th className="num">{t("Amount")}</th><th aria-label={t("Actions")} /></tr></thead>
                <tbody>
                  {shown.map((p) => (
                    <tr key={p.id} className={chosen?.id === p.id ? "selected" : undefined}>
                      <td className="nowrap">{date(p.nextDue)}{p.daysLeft < 0 && <div className="neg small">{p.daysLeft === -1 ? t("1 day late") : t("{0} days late", -p.daysLeft)}</div>}{p.daysLeft === 0 && <div className="warn small">{t("Today")}</div>}</td>
                      <td><b>{p.name}</b>{p.interestMinor !== undefined && p.interestMinor !== null && <div className="muted small">{tx("{0} of which interest", money(p.interestMinor, p.currency))}</div>}{p.note && <div className="muted small">{p.note}</div>}</td>
                      <td className="hide-sm muted">{repeats(p)}</td>
                      <td className="hide-sm muted">{belongs(p)}</td>
                      <td className="hide-sm muted">{home(p)}</td>
                      <td className="num">{money(p.expectedMinor, p.currency)}</td>
                      <td className="right actions">
                        {p.canEdit && <>
                          <button type="button" className="small" aria-label={t("Pay {0}", p.name)} onClick={() => { setBills([]); setPanel({ kind: "pay", id: p.id }); }}>{t("Pay")}</button>
                          {!p.series && <button type="button" className="small" aria-label={t("Edit {0}", p.name)} onClick={() => { setBills([]); setPanel({ kind: "edit", id: p.id }); }}>{t("Edit")}</button>}
                        </>}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <Pager pages={pages} of={t("planned costs")} />
          </div>) : <Empty>{t("No planned costs yet. Scan a payment slip, or add rent, insurance, a loan instalment or a one-off cost.")}</Empty>}

          {loans.length > 0 && (
            <Section title={t("Loans")}>
              <div className="scroll">
                <table>
                  <thead><tr><th>{t("Loan")}</th><th className="num">{t("Outstanding")}</th><th className="num">{t("Instalment")}</th><th>{t("Next due")}</th></tr></thead>
                  <tbody>
                    {loans.map((a) => {
                      const next = list.find((p) => p.toAccountId === a.id);
                      return <tr key={a.id}><td><b>{a.name}</b></td><td className="num">{money(Math.max(-a.balanceMinor, 0), a.currency)}</td><td className="num">{next ? money(next.expectedMinor, next.currency) : "—"}</td><td>{next ? date(next.nextDue) : <span className="muted">{t("Add its interest and instalments under Accounts")}</span>}</td></tr>;
                    })}
                  </tbody>
                </table>
              </div>
            </Section>
          )}
      </Split>
    </main>
  );
}

const writable = (accounts: Account[]) => accounts.filter((a) => a.role !== "viewer");

function AccountSelect({ label, value, onChange, accounts, empty }: { label: string; value: string; onChange: (v: string) => void; accounts: Account[]; empty?: string }) {
  return (
    <Field label={label}>
      <select value={value} onChange={(e) => onChange(e.target.value)} required={empty === undefined}>
        <option value="">{empty ?? t("Select…")}</option>
        {accounts.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
      </select>
    </Field>
  );
}

function CategorySelect({ value, onChange, categories }: { value: string; onChange: (v: string) => void; categories: Category[] }) {
  return (
    <Field label={t("Category")}>
      <select value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">{t("None")}</option>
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
    <PanelForm title={plan ? t("Edit planned cost") : t("New planned cost")} onClose={onClose} pending={save.isPending} wrong={formError} error={save.error ?? remove.error} deleting={remove.isPending}
      onDelete={plan ? () => { if (window.confirm(t("Delete {0}? Payments already made are kept in the ledger.", plan.name))) remove.mutate(undefined, { onSuccess: onClose }); } : undefined} onSubmit={() => {
      const minor = amount.trim() ? parseMoney(amount) : null;
      if (amount.trim() && (!minor || minor <= 0)) return setFormError(amountProblem(amount, t("Enter an amount greater than zero, e.g. 12,50, or leave the field empty")));
      setFormError("");
      save.mutate({
        name, nextDue: due, expectedMinor: minor, intervalUnit: every || null, intervalCount: parseInt(count, 10) || 1, categoryId: loanId ? null : categoryId || null,
        accountId: accountId || null, toAccountId: loanId || null, note: note || null, iban: plan?.iban ?? null, reference: plan?.reference ?? null, currency, seenDue,
      }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("What")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Rent, insurance, photographer…")} /></Field>
        <Field label={t("Amount")}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} placeholder="0,00" /></Field>
        {loanCurrency || plan?.forProject ? currency !== defaults.defaultCurrency && <p className="muted small wide">{t(loanCurrency ? "The amount is in {0}, like the loan." : "The amount is in {0}, like the project.", currency)}</p>
          : <Field label={t("Currency")}><CurrencySelect value={currency} onChange={setCurrency} /></Field>}
        <Field label={every ? t("Next due") : t("Due")}><input type="date" value={due} onChange={(e) => setDue(e.target.value)} required /></Field>
        <Field label={t("Repeats")}>
          <select value={every} onChange={(e) => setEvery(e.target.value)}>
            <option value="">{t("Once")}</option><option value="day">{t("Days")}</option><option value="week">{t("Weeks")}</option><option value="month">{t("Months")}</option><option value="year">{t("Years")}</option>
          </select>
        </Field>
        {every && <Field label={t("Interval")}><input inputMode="numeric" value={count} onChange={(e) => setCount(e.target.value)} /></Field>}
        {loans.length > 0 && <AccountSelect label={t("Principal")} value={loanId} onChange={setLoanId} accounts={loans} empty={t("No loan")} />}
        {!loanId && <CategorySelect value={categoryId} onChange={setCategoryId} categories={categories} />}
        <AccountSelect label={t("Usually paid from")} value={accountId} onChange={setAccountId} accounts={writable(accounts).filter((a) => a.id !== loanId)} empty={t("Select when paying")} />
        <Field label={t("Note")} wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <ShareSelect value={community} onChange={setCommunity} record={plan} />
      </div>
      {plan && <Attached kind="planned" id={plan.id} community={plan.communityId} />}
    </PanelForm>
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
    <PanelForm title={t("Pay {0}", plan.name)} submit={t("Mark as paid")} onClose={onClose} pending={pay.isPending} wrong={formError} error={pay.error} onSubmit={() => {
      const minor = parseMoney(amount);
      if (!minor || minor <= 0) return setFormError(amountProblem(amount, t("Enter an amount greater than zero, e.g. 12,50")));
      const toAmountMinor = toLoan ? parseMoney(arrived) : null;
      if (toLoan && (!toAmountMinor || toAmountMinor <= 0)) return setFormError(amountProblem(arrived, t("Enter the amount received in {0}", toLoan.currency)));
      setFormError("");
      pay.mutate({ dueOn: plan.nextDue, accountId, paidOn: on, amountMinor: minor, toAmountMinor, visibility: visibility || null, categoryId: categoryId || null }, { onSuccess: onClose });
    }}>
      <p className="muted">{plan.toAccountId ? t("This records the transfer to the loan in the ledger. {app} does not execute payments.") : t("This records the expense in the ledger. {app} does not execute payments.")}</p>
      <div className="fields">
        <Field label={suggestion.needed ? t("Amount debited in {0}", paying?.currency) : t("Amount")}><input inputMode="decimal" value={amount} onChange={(e) => setTyped(e.target.value)} required /></Field>
        {toLoan && <Field label={t("Amount received in {0}", toLoan.currency)}><input inputMode="decimal" value={arrived} onChange={(e) => setArrived(e.target.value)} required /></Field>}
        <Field label={t("Paid on")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <AccountSelect label={t("From account")} value={accountId} onChange={(v) => { setAccountId(v); setTyped(null); }} accounts={from} />
        {!plan.toAccountId && <CategorySelect value={categoryId} onChange={setCategoryId} categories={categories} />}
        <VisibilitySelect value={visibility} onChange={setVisibility} />
      </div>
      {suggestion.needed && <p className="muted small">{tx("Planned as {0}. {1} Enter the amount actually debited.{2}", money(plan.expectedMinor, plan.currency), suggestion.hint, plan.forProject && t(" The project uses another currency, so this payment is not included in its spending."))}</p>}
    </PanelForm>
  );
}

function VisibilitySelect({ value, onChange }: { value: string; onChange: (v: string) => void }) {
  return (
    <Field label={t("Visibility of details")}>
      <select value={value} onChange={(e) => onChange(e.target.value)}>
        <option value="">{t("As set for the account")}</option><option value="account">{t("Everyone on the account")}</option><option value="amount_only">{t("Amount only")}</option>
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
    if (!minor || minor <= 0) return setFormError(amountProblem(amount, t("Enter an amount greater than zero, e.g. 12,50")));
    if (paid && !accountId && from.length !== 1) return setFormError(t("Select the account used for the payment"));
    if (suggestion.needed && !((parseMoney(left) ?? 0) > 0)) return setFormError(amountProblem(left, t("Enter the amount debited in {0}", paying?.currency)));
    setFormError("");
    save.mutate(allowDuplicate, { onSuccess: onNext });
  };

  return (
    <PanelForm title={more ? t("Payment slip, {0} more to review", more) : t("Payment slip")} label={t("Payment slip")} submit={paid ? t("Add to ledger") : t("Add to planned")} onClose={onNext} pending={save.isPending} wrong={formError} error={save.error}
      more={duplicate && <button type="button" disabled={save.isPending} onClick={() => submit(true)}>{t("Add anyway")}</button>} onSubmit={() => submit(false)}>
      <p className="muted small">{t("Read from the slip's QR code. The photo stays on this device.")}</p>
      <div className="seg" role="group" aria-label={t("Paid?")}>
        <button type="button" aria-pressed={!paid} disabled={!!savedId} onClick={() => setPaid(false)}>{t("Not paid yet")}</button>
        <button type="button" aria-pressed={paid} onClick={() => setPaid(true)}>{t("Already paid")}</button>
      </div>
      <div className="fields">
        <Field label={t("To")} wide><input value={name} onChange={(e) => setName(e.target.value)} required /></Field>
        <Field label={t("Amount")}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required /></Field>
        {suggestion.needed && <Field label={t("Amount debited in {0}", paying?.currency)}><input inputMode="decimal" value={left} onChange={(e) => setTyped(e.target.value)} required /></Field>}
        <Field label={t("Due")}><input type="date" value={due} onChange={(e) => setDue(e.target.value)} required /></Field>
        <Field label={t("Purpose")} wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <CategorySelect value={category} onChange={setCategory} categories={categories} />
        {paid && <Field label={t("Paid on")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>}
        <AccountSelect label={paid ? t("From account") : t("Usually paid from")} value={accountId || (from.length === 1 ? from[0].id : "")} onChange={setAccountId} accounts={from} empty={paid ? undefined : t("Select when paying")} />
        {paid ? <VisibilitySelect value={visibility} onChange={setVisibility} /> : <ShareSelect value={community} onChange={setCommunity} />}
      </div>
      <p className="muted small">{tx("IBAN {0}{1}", bill.iban, bill.reference && t(", reference {0}", bill.reference))}</p>
    </PanelForm>
  );
}
