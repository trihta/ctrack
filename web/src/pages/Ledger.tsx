import { useQuery } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { Link, useSearchParams } from "react-router";
import { Icon } from "../icons";
import { api, type Account, type Category, type Entry, type Me, type Visibility } from "../api";
import { date, minorToInput, money, monthYear, parseMoney, shiftMonth, thisMonth, today } from "../format";
import { Empty, ErrorText, Field, Loading, Money, useAction, VisibilityChip } from "../ui";

export function Ledger() {
  const [params, setParams] = useSearchParams();
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const categories = useQuery({ queryKey: ["categories", "all"], queryFn: () => api.get<Category[]>("/api/categories?archived=true") });
  // Archived ones keep their name on old entries, but can't be chosen any more.
  const choices = (categories.data ?? []).filter((c) => !c.archived);
  const accountId = params.get("account") ?? accounts.data?.[0]?.id ?? "";
  const month = params.get("month") ?? thisMonth();
  const account = accounts.data?.find((a) => a.id === accountId);

  const entries = useQuery({
    queryKey: ["entries", accountId, month],
    queryFn: () => api.get<Entry[]>(`/api/accounts/${accountId}/entries?month=${month}`),
    enabled: !!accountId,
  });
  // Under the "entries" key so that everything that adds an entry refreshes it too.
  const months = useQuery({
    queryKey: ["entries", accountId, "months"],
    queryFn: () => api.get<{ month: string; count: number }[]>(`/api/accounts/${accountId}/months`),
    enabled: !!accountId,
  });
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });
  const closing = useQuery({
    queryKey: ["entries", accountId, "closing", month],
    queryFn: () => api.get<{ closingMinor: number }>(`/api/accounts/${accountId}/balance?month=${month}`),
    enabled: !!accountId,
  });
  // The side panel: a new entry, or the id of the one being edited.
  const [panel, setPanel] = useState<string | null>(null);
  // "New entry" from anywhere in the app lands here as ?new=1.
  useEffect(() => {
    if (!params.has("new")) return;
    setPanel("new");
    const next = new URLSearchParams(params);
    next.delete("new");
    setParams(next, { replace: true });
  }, [params, setParams]);
  const [search, setSearch] = useState("");
  const [category, setCategory] = useState("");
  const [kind, setKind] = useState("");
  const edited = entries.data?.find((e) => e.id === panel);
  const otherMonths = (months.data ?? []).filter((m) => m.month !== month);
  const categoryName = (id: string | null) => categories.data?.find((c) => c.id === id)?.name ?? "";

  const set = (key: string, value: string) => {
    const next = new URLSearchParams(params);
    next.set(key, value);
    setParams(next, { replace: true });
    setPanel(null);
  };

  if (accounts.isLoading) return <main className="page"><Loading /></main>;
  if (!accounts.data?.length) return <main className="page"><h1>Ledger</h1><Empty>Create an account first, under <Link to="/accounts">Accounts</Link>.</Empty></main>;

  // Newest first, so each row's balance is the one above it minus that row's amount.
  let balance = closing.data?.closingMinor;
  const rows = (entries.data ?? []).map((e) => {
    const incoming = e.kind === "income" || (e.kind === "transfer" && e.toAccountId === accountId);
    const signed = e.amountMinor === null ? null : incoming ? e.amountMinor : -e.amountMinor;
    const row = { e, signed, balance };
    if (balance !== undefined) balance -= signed ?? 0;
    return row;
  });
  const inMinor = rows.reduce((t, r) => t + Math.max(r.signed ?? 0, 0), 0);
  const outMinor = rows.reduce((t, r) => t - Math.min(r.signed ?? 0, 0), 0);
  const words = search.trim().toLowerCase();
  const shown = rows.filter(({ e }) =>
    (!words || `${e.details?.payee ?? ""} ${e.details?.note ?? ""}`.toLowerCase().includes(words))
    && (!category || e.details?.categoryId === category)
    && (!kind || e.kind === kind));
  const filtered = shown.length !== rows.length;
  const writable = accounts.data.filter((a) => a.role !== "viewer");
  const canAdd = writable.length > 0;
  // Show the account and month the new entry went to, so it never seems to vanish.
  const added = (toAccount: string, on: string) => {
    const next = new URLSearchParams(params);
    next.set("account", toAccount);
    next.set("month", on.slice(0, 7));
    setParams(next, { replace: true });
    setPanel(null);
  };

  return (
    <main className="page">
      <div className="head">
        <h1>{account?.name ?? "Ledger"}</h1>
        <div className="stepper">
          <button type="button" aria-label="Previous month" onClick={() => set("month", shiftMonth(month, -1))}><Icon name="left" size={16} /></button>
          <input type="month" aria-label="Month" value={month} onChange={(e) => set("month", e.target.value || thisMonth())} />
          <button type="button" aria-label="Next month" onClick={() => set("month", shiftMonth(month, 1))}><Icon name="right" size={16} /></button>
        </div>
        {canAdd && <button type="button" className="primary" onClick={() => setPanel("new")}><Icon name="plus" size={16} />New entry</button>}
      </div>

      <div className="stats">
        <div><span>Balance now</span><b>{account ? money(account.balanceMinor, account.currency) : "—"}</b></div>
        <div><span>In during the month</span><b className="pos">{money(inMinor, account?.currency)}</b></div>
        <div><span>Out during the month</span><b>{money(outMinor, account?.currency)}</b></div>
        <div><span>Balance at month end</span><b>{closing.data ? money(closing.data.closingMinor, account?.currency) : "—"}</b></div>
      </div>

      <div className="split">
        <div className="stack main">
          <div className="fields">
            <Field label="Account">
              <select value={accountId} onChange={(e) => set("account", e.target.value)}>
                {accounts.data.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
              </select>
            </Field>
            <Field label="Search"><input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Payee or note" /></Field>
            <Field label="Show category">
              <select value={category} onChange={(e) => setCategory(e.target.value)}>
                <option value="">All</option>
                {categories.data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
              </select>
            </Field>
            <Field label="Type">
              <select value={kind} onChange={(e) => setKind(e.target.value)}>
                <option value="">All</option><option value="expense">Expense</option><option value="income">Income</option><option value="transfer">Transfer</option>
              </select>
            </Field>
          </div>
          {entries.isLoading ? <Loading /> : shown.length ? (
            <div className="scroll">
              <table>
                <thead><tr><th>Date</th><th>Payee</th><th className="hide-sm">Category</th><th className="hide-sm">Visible to</th><th className="num">Amount</th><th className="num hide-sm">Balance</th><th aria-label="Actions" /></tr></thead>
                <tbody>
                  {shown.map(({ e, signed, balance }) => (
                    <tr key={e.id} className={panel === e.id ? "selected" : undefined}>
                      <td className="nowrap">{date(e.occurredOn)}</td>
                      <td>
                        {e.details ? <b>{e.details.payee || (e.kind === "transfer" ? "Transfer" : "—")}</b> : <i className="muted">Private entry</i>}
                        {e.source !== "manual" && <span className="muted small"> {e.source}</span>}
                        {e.details?.note && <div className="muted small">{e.details.note}</div>}
                      </td>
                      <td className="hide-sm muted">{e.details ? categoryName(e.details.categoryId) : "Hidden"}</td>
                      <td className="hide-sm"><VisibilityChip v={e.visibility} /></td>
                      <td className="num"><b><Money minor={signed} currency={e.currency} signed /></b></td>
                      <td className="num hide-sm muted">{balance === undefined ? "—" : money(balance, account?.currency)}</td>
                      <td className="right">{e.createdBy === me.data?.id && <button type="button" className="small" onClick={() => setPanel(e.id)} aria-label={`Edit ${e.details?.payee || "entry"} of ${date(e.occurredOn)}`}>Edit</button>}</td>
                    </tr>
                  ))}
                </tbody>
                <tfoot>
                  <tr>
                    <th scope="row" colSpan={2}>{filtered ? `Total of ${shown.length} shown` : "Total"}</th><td className="hide-sm" /><td className="hide-sm" />
                    <td className="num">{money(shown.reduce((t, r) => t + (r.signed ?? 0), 0), account?.currency)}</td><td className="hide-sm" /><td />
                  </tr>
                </tfoot>
              </table>
            </div>
          ) : <Empty>{rows.length ? "No entry matches these filters." : "No entries in this month."}</Empty>}
          {otherMonths.length > 0 && (
            <div className="row">
              <span className="muted">Also in this account:</span>
              {otherMonths.slice(0, 6).map((m) => (
                <button key={m.month} type="button" className="small" onClick={() => set("month", m.month)}>{monthYear(m.month)} ({m.count})</button>
              ))}
            </div>
          )}
        </div>
        {panel === "new" && canAdd && <AddEntry first={writable.find((a) => a.id === accountId) ?? writable[0]} writable={writable} accounts={accounts.data} categories={choices} onAdded={added} onClose={() => setPanel(null)} />}
        {edited && <EditEntry key={edited.id} entry={edited} categories={(categories.data ?? []).filter((c) => !c.archived || c.id === edited.details?.categoryId)} onClose={() => setPanel(null)} />}
      </div>
    </main>
  );
}

const entryKeys = [["entries"], ["accounts"], ["recent"], ["networth"], ["cashflow"]];

function EditEntry({ entry, categories, onClose }: { entry: Entry; categories: Category[]; onClose: () => void }) {
  const [amount, setAmount] = useState(minorToInput(entry.amountMinor));
  const [on, setOn] = useState(entry.occurredOn);
  const [payee, setPayee] = useState(entry.details?.payee ?? "");
  const [categoryId, setCategoryId] = useState(entry.details?.categoryId ?? "");
  const [note, setNote] = useState(entry.details?.note ?? "");
  const [visibility, setVisibility] = useState<Visibility>(entry.visibility);
  const [formError, setFormError] = useState("");
  const save = useAction((b: object) => api.put(`/api/entries/${entry.id}`, b), entryKeys);
  const remove = useAction(() => api.del(`/api/entries/${entry.id}`), entryKeys);
  return (
    <form className="card panel" aria-label="Edit entry" onSubmit={(e) => {
      e.preventDefault();
      const minor = parseMoney(amount);
      if (!minor || minor <= 0) return setFormError("Enter an amount above zero, e.g. 12,50");
      setFormError("");
      save.mutate({ occurredOn: on, amountMinor: minor, visibility, categoryId: categoryId || null, payee: payee || null, note: note || null }, { onSuccess: onClose });
    }}>
      <h3>Edit entry</h3>
      <div className="fields">
        <Field label="Amount"><input inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} required /></Field>
        <Field label="Date"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <Field label="Payee"><input value={payee} onChange={(e) => setPayee(e.target.value)} /></Field>
        {entry.kind !== "transfer" && (
          <Field label="Category">
            <select value={categoryId} onChange={(e) => setCategoryId(e.target.value)}>
              <option value="">None</option>
              {categories.filter((c) => c.kind === entry.kind).map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
            </select>
          </Field>
        )}
        <Field label="Note" wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <Field label="Who sees the details">
          <select value={visibility} onChange={(e) => setVisibility(e.target.value as Visibility)}>
            <option value="account">Everyone on the account</option>
            <option value="amount_only">Amount only</option>
            {entry.visibility === "custom" && <option value="custom">Chosen people</option>}
          </select>
        </Field>
      </div>
      <div className="row">
        <button className="primary" type="submit" disabled={save.isPending}>Save changes</button>
        <button type="button" onClick={onClose}>Cancel</button>
        <button type="button" className="danger" disabled={remove.isPending} onClick={() => {
          if (window.confirm("Delete this entry? The balance changes, and a receipt attached to it is deleted too.")) remove.mutate(undefined, { onSuccess: onClose });
        }}>Delete</button>
      </div>
      {formError && <p className="error">{formError}</p>}
      <ErrorText error={save.error ?? remove.error} />
    </form>
  );
}

function AddEntry({ first, writable, accounts, categories, onAdded, onClose }: {
  first: Account; writable: Account[]; accounts: Account[]; categories: Category[]; onAdded: (accountId: string, on: string) => void; onClose: () => void;
}) {
  const [accountId, setAccountId] = useState(first.id);
  const account = writable.find((a) => a.id === accountId) ?? first;
  const [kind, setKind] = useState<"expense" | "income" | "transfer">("expense");
  const [amount, setAmount] = useState("");
  const [on, setOn] = useState(today());
  const [payee, setPayee] = useState("");
  const [categoryId, setCategoryId] = useState("");
  const [note, setNote] = useState("");
  const [visibility, setVisibility] = useState<Visibility>(first.defaultVisibility);
  const [toAccount, setToAccount] = useState("");
  const [formError, setFormError] = useState("");

  const save = useAction(
    (body: object) => api.post("/api/entries", body),
    [["entries"], ["accounts"], ["recent"], ["networth"], ["cashflow"]],
  );

  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    const minor = parseMoney(amount);
    if (!minor || minor <= 0) return setFormError("Enter an amount above zero, e.g. 12,50");
    if (kind === "transfer" && (!toAccount || toAccount === account.id)) return setFormError("Choose the account to transfer to");
    setFormError("");
    save.mutate(
      {
        accountId: account.id, kind, occurredOn: on, amountMinor: minor, visibility,
        toAccountId: kind === "transfer" ? toAccount : null,
        categoryId: kind !== "transfer" && categoryId ? categoryId : null,
        payee: payee || null, note: note || null,
      },
      { onSuccess: () => onAdded(account.id, on) },
    );
  };

  return (
    <form className="card panel" onSubmit={submit} aria-label="New entry">
      <div className="head"><h3>New entry</h3><button type="button" className="icon" aria-label="Close" onClick={onClose}><Icon name="close" size={18} /></button></div>
        <div className="seg" role="group" aria-label="Kind">
          {(["expense", "income", "transfer"] as const).map((k) => (
            <button type="button" key={k} aria-pressed={kind === k} onClick={() => setKind(k)}>{k[0].toUpperCase() + k.slice(1)}</button>
          ))}
        </div>
      <div className="fields">
        <Field label="Amount"><input inputMode="decimal" placeholder="0,00" value={amount} onChange={(e) => setAmount(e.target.value)} required autoFocus /></Field>
        <Field label="Date"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
        <Field label={kind === "income" ? "Into account" : "From account"}>
          <select value={account.id} onChange={(e) => {
            setAccountId(e.target.value);
            setVisibility(writable.find((a) => a.id === e.target.value)?.defaultVisibility ?? "account");
          }}>
            {writable.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </select>
        </Field>
        {kind === "transfer" ? (
          <Field label="To account">
            <select value={toAccount} onChange={(e) => setToAccount(e.target.value)}>
              <option value="">Choose…</option>
              {accounts.filter((a) => a.id !== account.id).map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
            </select>
          </Field>
        ) : (
          <>
            <Field label="Payee"><input value={payee} onChange={(e) => setPayee(e.target.value)} placeholder="Shop, employer…" /></Field>
            <Field label="Category">
              <select value={categoryId} onChange={(e) => setCategoryId(e.target.value)}>
                <option value="">None</option>
                {categories.filter((c) => c.kind === (kind === "income" ? "income" : "expense")).map((c) => <option key={c.id} value={c.id}>{c.group ? `${c.group} · ` : ""}{c.name}</option>)}
              </select>
            </Field>
          </>
        )}
        <Field label="Note" wide><input value={note} onChange={(e) => setNote(e.target.value)} /></Field>
        <Field label="Who sees the details">
          <select value={visibility} onChange={(e) => setVisibility(e.target.value as Visibility)}>
            <option value="account">Everyone on the account</option>
            <option value="amount_only">Amount only</option>
          </select>
        </Field>
        <button className="primary" type="submit" disabled={save.isPending}>Save</button>
      </div>
      {formError && <p className="error">{formError}</p>}
      <ErrorText error={save.error} />
    </form>
  );
}
