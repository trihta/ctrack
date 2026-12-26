import { Choose } from "../Choose";
import { Attached } from "../documents";
import { useQueries, useQuery } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { Link, useSearchParams } from "react-router";
import { AccountPicker } from "../AccountPicker";
import { ContactInput } from "../ContactInput";
import { CostSelect, costsOf, noCosts, readCosts, saveCosts, type CostPart, type Costs } from "../costs";
import { assign, noProject, ProjectSelect, type ProjectChoice } from "../ProjectSelect";
import { useSuggestion } from "../rates";
import { Icon } from "../icons";
import { Pager, usePaging } from "../paging";
import { useImportExport } from "../ImportExport";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { api, type Account, type Category, type Entry, type Me, type Visibility } from "../api";
import { amountProblem, date, minorToInput, money, monthYear, parseMoney, shiftMonth, thisMonth, today } from "../format";
import { Empty, Field, Loading, Money, useAction, useDefaults, VisibilityChip } from "../ui";
import { t, tx } from "../t";
import { word } from "../words";

export function Ledger() {
  const [params, setParams] = useSearchParams();
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const categories = useQuery({ queryKey: ["categories", "all"], queryFn: () => api.get<Category[]>("/api/categories?archived=true") });
  // Archived ones keep their name on old entries, but can't be chosen any more.
  const choices = (categories.data ?? []).filter((c) => !c.archived);
  // ?account= holds one id, several separated by commas, or "all".
  const defaults = useDefaults();
  const wanted = params.get("account") ?? (defaults.ledgerShowsAll ? "all" : defaults.defaultAccountId);
  // An inactive account's history can be looked at and corrected; only new entries are not offered for it.
  const inactive = useQuery({ queryKey: ["accounts", "inactive"], queryFn: () => api.get<Account[]>("/api/accounts?archived=true") });
  const everyAccount = [...(accounts.data ?? []), ...(inactive.data ?? [])];
  const found = wanted === "all" ? everyAccount : everyAccount.filter((a) => wanted?.split(",").includes(a.id));
  const chosen = found.length ? found : everyAccount.slice(0, 1);
  const several = chosen.length > 1;
  const month = params.get("month") ?? thisMonth();
  const currencies = [...new Set(chosen.map((a) => a.currency))];

  // Everything under the "entries" key, so that whatever adds an entry refreshes it too.
  const entries = useQueries({
    queries: chosen.map((a) => ({ queryKey: ["entries", a.id, month], queryFn: () => api.get<Entry[]>(`/api/accounts/${a.id}/entries?month=${month}`) })),
  });
  const months = useQueries({
    queries: chosen.map((a) => ({ queryKey: ["entries", a.id, "months"], queryFn: () => api.get<{ month: string; count: number }[]>(`/api/accounts/${a.id}/months`) })),
  });
  const closings = useQueries({
    queries: chosen.map((a) => ({ queryKey: ["entries", a.id, "closing", month], queryFn: () => api.get<{ closingMinor: number }>(`/api/accounts/${a.id}/balance?month=${month}`) })),
  });
  const loading = entries.some((q) => q.isLoading);
  // A transfer between two chosen accounts comes with both of them; it is one entry.
  const list = [...new Map(entries.flatMap((q) => q.data ?? []).map((e) => [e.id, e])).values()];
  if (several) list.sort((x, y) => y.occurredOn.localeCompare(x.occurredOn));
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });
  // The side panel: a new entry, or the id of the one being edited.
  const [panel, setPanel] = useState<string | null>(null);
  // "New entry" from anywhere in the app lands here as ?new=1.
  useEffect(() => {
    const entry = params.get("entry"); // from Analytics: that one, open
    if (!params.has("new") && !entry) return;
    setPanel(entry ?? "new");
    const next = new URLSearchParams(params);
    next.delete("new");
    next.delete("entry");
    setParams(next, { replace: true });
  }, [params, setParams]);
  const close = () => setPanel(null);
  const [search, setSearch] = useState("");
  const [category, setCategory] = useState("");
  const [kind, setKind] = useState("");
  const importExport = useImportExport();
  const paging = usePaging([month, chosen.map((a) => a.id).join(), search, category, kind].join("|"));
  const edited = list.find((e) => e.id === panel);
  const counts = new Map<string, number>();
  for (const m of months.flatMap((q) => q.data ?? [])) counts.set(m.month, (counts.get(m.month) ?? 0) + m.count);
  const otherMonths = [...counts].map(([m, count]) => ({ month: m, count })).filter((m) => m.month !== month).sort((x, y) => y.month.localeCompare(x.month));
  const categoryName = (id: string | null) => categories.data?.find((c) => c.id === id)?.name ?? "";

  const accountName = (id: string) => everyAccount.find((a) => a.id === id)?.name ?? t("Another account");

  const set = (key: string, value: string) => {
    const next = new URLSearchParams(params);
    next.set(key, value);
    setParams(next, { replace: true });
    setPanel(null);
  };

  if (accounts.isLoading || inactive.isLoading) return <main className="page"><Loading /></main>;
  if (!everyAccount.length) return <main className="page"><PageHead title={t("Ledger")} /><Empty>{tx("Create an account first, under {0}.", <Link to="/accounts">{t("Accounts")}</Link>)}</Empty></main>;

  const has = (id: string | null) => chosen.some((a) => a.id === id);
  const oneCurrency = currencies.length === 1;
  // Newest first, so each row's balance is the one above it minus that row's amount.
  let balance = oneCurrency && closings.every((q) => q.data) ? closings.reduce((t, q) => t + q.data!.closingMinor, 0) : undefined;
  const rows = list.map((e) => {
    const between = e.kind === "transfer" && has(e.accountId) && has(e.toAccountId);
    const incoming = e.kind === "income" || (e.kind === "transfer" && !has(e.accountId));
    // Moving money between the chosen accounts is neither income nor spending.
    const signed = e.amountMinor === null ? null : between ? 0 : e.kind === "transfer" && incoming ? e.toAmountMinor ?? e.amountMinor : incoming ? e.amountMinor : -e.amountMinor;
    const row = { e, signed, between, balance };
    if (balance !== undefined) balance -= signed ?? 0;
    return row;
  });
  const total = (amounts: { currency: string; minor: number }[]) =>
    currencies.map((c) => money(amounts.filter((x) => x.currency === c).reduce((t, x) => t + x.minor, 0), c)).join(" + ");
  // Counted in the currency of the chosen account it touches.
  const currencyOf = (e: Entry) => (chosen.find((a) => a.id === e.accountId) ?? chosen.find((a) => a.id === e.toAccountId))?.currency ?? e.currency;
  // Between two chosen accounts nothing is earned or spent, but in different currencies one goes down and the other up.
  const partsOf = ({ e, signed, between }: (typeof rows)[number]) => (between && e.toAmountMinor !== null && e.amountMinor !== null
    ? [{ currency: e.currency, minor: -e.amountMinor }, { currency: everyAccount.find((a) => a.id === e.toAccountId)?.currency ?? "", minor: e.toAmountMinor }]
    : [{ currency: currencyOf(e), minor: signed ?? 0 }]);
  const sumRows = (rs: typeof rows, pick: (n: number) => number) => total(rs.flatMap(partsOf).map((p) => ({ ...p, minor: pick(p.minor) })));
  const words = search.trim().toLowerCase();
  const shown = rows.filter(({ e }) =>
    (!words || `${e.details?.payee ?? ""} ${e.details?.note ?? ""}`.toLowerCase().includes(words))
    && (!category || e.details?.categoryId === category)
    && (!kind || e.kind === kind));
  const filtered = shown.length !== rows.length;
  const page = paging(shown); // only what is drawn: sums and balances count everything
  const writable = (accounts.data ?? []).filter((a) => a.role !== "viewer");
  const canAdd = writable.length > 0;
  const io = importExport({ list: "ledger", ids: shown.map(({ e }) => e.id), canImport: canAdd, ledger: { accounts: chosen.map((a) => a.id), writable, year: Number(month.slice(0, 4)) } });
  // Show the account and month the new entry went to, so it never seems to vanish.
  const added = (toAccount: string, on: string) => {
    const next = new URLSearchParams(params);
    if (!has(toAccount)) next.set("account", toAccount);
    next.set("month", on.slice(0, 7));
    setParams(next, { replace: true });
    setPanel(null);
  };

  return (
    <main className="page">
      <PageHead title={!several ? chosen[0].name : chosen.length === everyAccount.length ? t("All accounts") : t("{0} accounts", chosen.length)}>
        <div className="stepper">
          <button type="button" aria-label={t("Previous month")} onClick={() => set("month", shiftMonth(month, -1))}><Icon name="left" size={16} /></button>
          <input type="month" aria-label={t("Month")} value={month} onChange={(e) => set("month", e.target.value || thisMonth())} />
          <button type="button" aria-label={t("Next month")} onClick={() => set("month", shiftMonth(month, 1))}><Icon name="right" size={16} /></button>
        </div>
        {io.button}
        {canAdd && <NewButton onClick={() => setPanel("new")}>{t("New entry")}</NewButton>}
      </PageHead>
      <Split {...io.split({ id: panel ?? "", onClose: close, panel:
        panel === "new" && canAdd ? <AddEntry first={writable.find((a) => a.id === defaults.defaultAccountId && has(a.id)) ?? writable.find((a) => has(a.id)) ?? writable[0]} writable={writable} accounts={accounts.data ?? []} categories={choices} onAdded={added} onClose={close} />
          : edited && <EditEntry key={edited.id} entry={edited} accounts={everyAccount} categories={(categories.data ?? []).filter((c) => !c.archived || c.id === edited.details?.categoryId)} onClose={close} />
      })}>
      <div className="stats">
        <div><span>{t("Balance now")}</span><b>{total(chosen.map((a) => ({ currency: a.currency, minor: a.balanceMinor })))}</b>
          {chosen.some((a) => a.laterMinor !== null) && <span className="muted">{tx("{0} including entries dated ahead", total(chosen.map((a) => ({ currency: a.currency, minor: a.laterMinor ?? a.balanceMinor }))))}</span>}</div>
        <div><span>{t("Incoming this month")}</span><b className="pos">{sumRows(rows, (n) => Math.max(n, 0))}</b></div>
        <div><span>{t("Outgoing this month")}</span><b>{sumRows(rows, (n) => Math.max(-n, 0))}</b></div>
        <div><span>{t("Balance at month end")}</span><b>{closings.every((q) => q.data) ? total(chosen.map((a, i) => ({ currency: a.currency, minor: closings[i].data!.closingMinor }))) : "—"}</b></div>
      </div>

          <div className="fields">
            <Field label={t("Account")}>
              <AccountPicker accounts={everyAccount} chosen={chosen.map((a) => a.id)}
                onChange={(ids) => set("account", ids.length === everyAccount.length && ids.length > 1 ? "all" : ids.join(","))} />
            </Field>
            <Field label={t("Search")}><input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder={t("Contact or note")} /></Field>
            <Field label={t("Show category")}>
              <Choose value={category} onChange={(e) => setCategory(e.target.value)}>
                <option value="">{t("All")}</option>
                {categories.data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
              </Choose>
            </Field>
            <Field label={t("Type")}>
              <select value={kind} onChange={(e) => setKind(e.target.value)}>
                <option value="">{t("All")}</option><option value="expense">{t("Expense")}</option><option value="income">{t("Income")}</option><option value="transfer">{t("Transfer")}</option>
              </select>
            </Field>
          </div>
          {loading ? <Loading /> : shown.length ? (<div className="section">
            <div className="scroll">
              <table>
                <thead><tr><th>{t("Date")}</th><th>{t("Contact")}</th>{several && <th className="hide-sm">{t("Account")}</th>}<th className="hide-sm">{t("Category")}</th><th className="hide-sm">{t("Visible to")}</th><th className="num">{t("Amount")}</th>{oneCurrency && <th className="num hide-sm">{t("Balance")}</th>}<th aria-label={t("Actions")} /></tr></thead>
                <tbody>
                  {page.shown.map(({ e, signed, between, balance }) => (
                    <tr key={e.id} className={panel === e.id ? "selected" : undefined}>
                      <td className="nowrap">{date(e.occurredOn)}{e.occurredOn > today() && <div className="warn small">{t("Dated ahead")}</div>}</td>
                      <td>
                        {e.details ? <b>{e.details.payee || (e.kind === "transfer" ? t("Transfer") : "—")}</b> : <i className="muted">{t("Private entry")}</i>}
                        {e.source !== "manual" && <span className="muted small"> {word(e.source)}</span>}
                        {e.refund && <span className="chip">{" "}{t("Refund")}</span>}
                        {e.details?.note && <div className="muted small">{e.details.note}</div>}
                      </td>
                      {several && <td className="hide-sm muted">{accountName(e.accountId)}{e.toAccountId && t(" to {0}", accountName(e.toAccountId))}</td>}
                      <td className="hide-sm muted">{e.details ? categoryName(e.details.categoryId) : t("Hidden")}</td>
                      <td className="hide-sm"><VisibilityChip v={e.visibility} /></td>
                      <td className="num">{between ? <span className="muted" title={t("Between the selected accounts")}>{money(e.amountMinor, e.currency)}{e.toAmountMinor !== null && ` = ${money(e.toAmountMinor, everyAccount.find((a) => a.id === e.toAccountId)?.currency)}`}</span> : <b><Money minor={signed} currency={currencyOf(e)} signed /></b>}</td>
                      {oneCurrency && <td className="num hide-sm muted">{balance === undefined ? "—" : money(balance, currencies[0])}</td>}
                      <td className="right">{e.createdBy === me.data?.id && <button type="button" className="small" onClick={() => setPanel(e.id)} aria-label={t("Edit {0} of {1}", e.details?.payee || "entry", date(e.occurredOn))}>{t("Edit")}</button>}</td>
                    </tr>
                  ))}
                </tbody>
                <tfoot>
                  <tr>
                    <th scope="row" colSpan={2}>{filtered ? t("Total of {0} shown", shown.length) : t("Total")}</th>{several && <td className="hide-sm" />}<td className="hide-sm" /><td className="hide-sm" />
                    <td className="num">{sumRows(shown, (n) => n)}</td>{oneCurrency && <td className="hide-sm" />}<td />
                  </tr>
                </tfoot>
              </table>
            </div>
            <Pager pages={page.pages} of="entries" />
          </div>) : <Empty>{rows.length ? t("No entry matches these filters.") : t("No entries in this month.")}</Empty>}
          {otherMonths.length > 0 && (
            <div className="row">
              <span className="muted">{tx("Also in {0}:", several ? t("these accounts") : t("this account"))}</span>
              {otherMonths.slice(0, 6).map((m) => (
                <button key={m.month} type="button" className="small" onClick={() => set("month", m.month)}>{monthYear(m.month)}{!several && ` (${m.count})`}</button>
              ))}
            </div>
          )}
      </Split>
    </main>
  );
}

const entryKeys = [["entries"], ["accounts"], ["recent"], ["networth"], ["cashflow"], ["payees", "names"], ["projects"], ["entry-project"], ["cost-centres"], ["entry-costs"],
  // An entry takes its receipt and stock with it, and counts for the assets it is attached to.
  ["stock"], ["expiring"], ["products"], ["waste"], ["items"], ["item"], ["loan"], ["planned"]];

function Refund({ value, onChange }: { value: boolean; onChange: (v: boolean) => void }) {
  return <label className="check wide"><input type="checkbox" checked={value} onChange={(e) => onChange(e.target.checked)} />{t("Refund of a purchase. It reduces spending and is not counted as income.")}</label>;
}

function EditEntry({ entry, accounts, categories, onClose }: { entry: Entry; accounts: Account[]; categories: Category[]; onClose: () => void }) {
  const [amount, setAmount] = useState(minorToInput(entry.amountMinor));
  const [arrived, setArrived] = useState(minorToInput(entry.toAmountMinor));
  // Empty when both accounts have one currency, or when the other account isn't mine to see and the amounts are the same.
  const arrivedIn = entry.kind !== "transfer" ? undefined : accounts.find((a) => a.id === entry.toAccountId && a.currency !== entry.currency)?.currency ?? (entry.toAmountMinor === null ? undefined : t("the other currency"));
  const [on, setOn] = useState(entry.occurredOn);
  const [payee, setPayee] = useState(entry.details?.payee ?? "");
  const [categoryId, setCategoryId] = useState(entry.details?.categoryId ?? "");
  const [note, setNote] = useState(entry.details?.note ?? "");
  const [refund, setRefund] = useState(entry.refund);
  const ofKind = refund ? "expense" : entry.kind; // a refund belongs to what was bought
  const [visibility, setVisibility] = useState<Visibility>(entry.visibility);
  const [formError, setFormError] = useState("");
  // Which project it is in is asked for separately; until it is known, saving leaves it alone.
  const inProject = useQuery({ queryKey: ["entry-project", entry.id], queryFn: () => api.get<ProjectChoice>(`/api/entries/${entry.id}/project`), enabled: entry.kind !== "transfer" });
  const [project, setProject] = useState<ProjectChoice | null>(null);
  // Only who made the entry says what it was for.
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });
  const inCosts = useQuery({ queryKey: ["entry-costs", entry.id], queryFn: () => api.get<CostPart[]>(`/api/entries/${entry.id}/cost-centres`), enabled: entry.kind !== "transfer" && entry.createdBy === me.data?.id });
  const [costs, setCosts] = useState<Costs | null>(null);
  const save = useAction(async ({ parts, ...b }: { parts: CostPart[] | null; amountMinor: number; [key: string]: unknown }) => {
    // The parts are never more than the entry: when it gets smaller they go first.
    const smaller = b.amountMinor < (entry.amountMinor ?? 0);
    if (parts && smaller) await saveCosts(entry.id, parts);
    await api.put(`/api/entries/${entry.id}`, b);
    if (parts && !smaller) await saveCosts(entry.id, parts);
    if (project) await assign(entry.id, project, inProject.data);
  }, entryKeys);
  const remove = useAction(() => api.del(`/api/entries/${entry.id}`), entryKeys);
  return (
    <PanelForm title={t("Edit entry")} onClose={onClose} pending={save.isPending} wrong={formError} error={save.error ?? remove.error} deleting={remove.isPending} after={<Attached kind="entry" id={entry.id} />}
      onDelete={() => { if (window.confirm(entry.loanPart ? t("Delete this instalment? Both entries, interest and principal, are deleted, and the instalment becomes due again.") : t("Delete this entry? The balance changes. The related receipt, stock and prices are also deleted."))) remove.mutate(undefined, { onSuccess: onClose }); }} onSubmit={() => {
      const minor = parseMoney(amount);
      if (!minor || minor <= 0) return setFormError(amountProblem(amount, t("Enter an amount greater than zero, e.g. 12,50")));
      const toAmountMinor = arrivedIn ? parseMoney(arrived) : null;
      if (arrivedIn && (!toAmountMinor || toAmountMinor <= 0)) return setFormError(amountProblem(arrived, t("Enter the amount received in {0}", arrivedIn)));
      const parts = costs && readCosts(costs, minor);
      if (typeof parts === "string") return setFormError(parts);
      setFormError("");
      save.mutate({ parts, occurredOn: on, amountMinor: minor, toAmountMinor, visibility, categoryId: categoryId || null, payee: payee || null, note: note || null, refund }, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={arrivedIn ? t("Left in {0}", entry.currency) : t("Amount")}><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required /></Field>
        {arrivedIn && <Field label={t("Amount received in {0}", arrivedIn)}><input inputMode="decimal" value={arrived} onChange={(e) => setArrived(e.target.value)} required /></Field>}
        <Field label={t("Date")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <Field label={entry.kind === "income" ? t("Received from") : entry.kind === "transfer" ? t("Contact") : t("Paid to")}><ContactInput value={payee} onChange={setPayee} /></Field>
        {entry.kind !== "transfer" && (
          <Field label={t("Category")}>
            <Choose value={categoryId} onChange={(e) => setCategoryId(e.target.value)}>
              <option value="">{t("None")}</option>
              {categories.filter((c) => c.kind === ofKind || (c.id === categoryId && refund === entry.refund)).map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
            </Choose>
          </Field>
        )}
        {entry.kind === "income" && <Refund value={refund} onChange={(r) => { setRefund(r); setCategoryId(""); }} />}
        {inProject.data && <ProjectSelect value={project ?? inProject.data} onChange={setProject} currency={entry.currency} />}
        {inCosts.data && <CostSelect value={costs ?? costsOf(inCosts.data)} onChange={setCosts} currency={entry.currency} totalMinor={parseMoney(amount)} />}
        <Field label={t("Note")} wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <Field label={t("Visibility of details")}>
          <select value={visibility} onChange={(e) => setVisibility(e.target.value as Visibility)}>
            <option value="account">{t("Everyone on the account")}</option>
            <option value="amount_only">{t("Amount only")}</option>
            {entry.visibility === "custom" && <option value="custom">{t("Selected people")}</option>}
          </select>
        </Field>
      </div>
    </PanelForm>
  );
}

function AddEntry({ first, writable, accounts, categories, onAdded, onClose }: {
  first: Account; writable: Account[]; accounts: Account[]; categories: Category[]; onAdded: (accountId: string, on: string) => void; onClose: () => void;
}) {
  const defaults = useDefaults();
  const [accountId, setAccountId] = useState(first.id);
  const account = writable.find((a) => a.id === accountId) ?? first;
  const [kind, setKind] = useState<"expense" | "income" | "transfer">("expense");
  const [amount, setAmount] = useState("");
  const [on, setOn] = useState(today());
  const [payee, setPayee] = useState("");
  const [categoryId, setCategoryId] = useState("");
  const [note, setNote] = useState("");
  const [visibility, setVisibility] = useState<Visibility>(defaults.defaultVisibility ?? first.defaultVisibility);
  const [toAccount, setToAccount] = useState("");
  const [back, setBack] = useState(false);
  const refund = kind === "income" && back;
  const ofKind = kind === "income" && !refund ? "income" : "expense"; // a refund belongs to what was bought
  const [project, setProject] = useState<ProjectChoice>(noProject);
  const [costs, setCosts] = useState<Costs>(noCosts);
  const [formError, setFormError] = useState("");
  // One id per entry: pressing Save again after a lost connection finds the first one instead of adding another.
  const [id] = useState(() => crypto.randomUUID());
  const targets = accounts.filter((a) => a.id !== account.id);
  const other = kind === "transfer" ? targets.find((a) => a.id === toAccount && a.currency !== account.currency)?.currency : undefined;
  // What arrives in another currency: suggested from the central bank's rate of the day until the person types what the bank really did.
  const [arrived, setArrived] = useState<string | null>(null);
  const suggestion = useSuggestion(parseMoney(amount), account.currency, other, on);
  const suggested = suggestion.text;

  const save = useAction(
    async ({ parts, ...body }: { parts: CostPart[]; [key: string]: unknown }) => {
      await api.post("/api/entries", body);
      if (kind !== "transfer") await assign(id, project);
      if (parts.length) await saveCosts(id, parts);
    },
    entryKeys,
  );

  const submit = () => {
    const minor = parseMoney(amount);
    if (!minor || minor <= 0) return setFormError(amountProblem(amount, t("Enter an amount greater than zero, e.g. 12,50")));
    if (kind === "transfer" && !targets.some((a) => a.id === toAccount)) return setFormError(t("Select the target account of the transfer"));
    const toAmountMinor = other ? parseMoney(arrived ?? suggested) : null;
    if (other && (!toAmountMinor || toAmountMinor <= 0)) return setFormError(amountProblem(arrived ?? suggested, t("Enter the amount received in {0}", other)));
    const parts = kind === "transfer" ? [] : readCosts(costs, minor);
    if (typeof parts === "string") return setFormError(parts);
    setFormError("");
    save.mutate(
      {
        parts, id, accountId: account.id, kind, occurredOn: on, amountMinor: minor, toAmountMinor, visibility,
        toAccountId: kind === "transfer" ? toAccount : null,
        categoryId: kind !== "transfer" && categoryId ? categoryId : null,
        payee: payee || null, note: note || null, refund,
      },
      { onSuccess: () => onAdded(account.id, on) },
    );
  };

  return (
    <PanelForm title={t("New entry")} onSubmit={submit} onClose={onClose} pending={save.isPending} wrong={formError} error={save.error}>
        <div className="seg" role="group" aria-label={t("Kind")}>
          {(["expense", "income", "transfer"] as const).map((k) => (
            <button type="button" key={k} aria-pressed={kind === k} onClick={() => { setKind(k); setCategoryId(""); }}>{k === "expense" ? t("Expense") : k === "income" ? t("Income") : t("Transfer")}</button>
          ))}
        </div>
      {account.source && <p className="muted small">{t("Payments of this account are imported from the bank. Record here only payments that the bank has not booked yet or does not report. They are matched later.")}</p>}
      <div className="fields">
        <Field label={t("Amount")}><input inputMode="decimal" placeholder="0,00" value={amount} onChange={(e) => setAmount(e.target.value)} required autoFocus /></Field>
        <Field label={t("Date")}><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <Field label={kind === "income" ? t("Target account") : t("From account")}>
          <Choose value={account.id} onChange={(e) => {
            setAccountId(e.target.value);
            setArrived(null);
            setProject(noProject); // it may have another currency
            setCosts(noCosts);
            setVisibility(defaults.defaultVisibility ?? writable.find((a) => a.id === e.target.value)?.defaultVisibility ?? "account");
          }}>
            {writable.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </Choose>
        </Field>
        {kind === "transfer" ? (
          <Field label={t("To account")}>
            <Choose value={toAccount} onChange={(e) => { setToAccount(e.target.value); setArrived(null); }}>
              <option value="">{t("Select…")}</option>
              {targets.map((a) => <option key={a.id} value={a.id}>{a.name}{a.currency !== account.currency && ` (${a.currency})`}</option>)}
            </Choose>
          </Field>
        ) : (
          <>
            <Field label={kind === "income" ? t("Received from") : t("Paid to")}>
              <ContactInput value={payee} onChange={setPayee} placeholder={t("Search or type a name")}
                onPick={(c) => { if (!categoryId && categories.some((x) => x.id === c.defaultCategoryId && x.kind === ofKind)) setCategoryId(c.defaultCategoryId!); }} />
            </Field>
            <Field label={t("Category")}>
              <Choose value={categoryId} onChange={(e) => setCategoryId(e.target.value)}>
                <option value="">{t("None")}</option>
                {categories.filter((c) => c.kind === ofKind).map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
              </Choose>
            </Field>
          </>
        )}
        {kind === "income" && <Refund value={back} onChange={(r) => { setBack(r); setCategoryId(""); }} />}
        {kind !== "transfer" && <ProjectSelect value={project} onChange={setProject} currency={account.currency} />}
        {kind !== "transfer" && <CostSelect value={costs} onChange={setCosts} currency={account.currency} totalMinor={parseMoney(amount)} />}
        {other && <Field label={t("Amount received in {0}", other)}><input inputMode="decimal" value={arrived ?? suggested} onChange={(e) => setArrived(e.target.value)} placeholder="0,00" required /></Field>}
        {other && (
          <p className="muted small wide">
            {tx("{0} Enter the amount actually credited, after bank fees.", suggestion.hint)}
          </p>
        )}
        <Field label={t("Note")} wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <Field label={t("Visibility of details")}>
          <select value={visibility} onChange={(e) => setVisibility(e.target.value as Visibility)}>
            <option value="account">{t("Everyone on the account")}</option>
            <option value="amount_only">{t("Amount only")}</option>
          </select>
        </Field>
      </div>
    </PanelForm>
  );
}
