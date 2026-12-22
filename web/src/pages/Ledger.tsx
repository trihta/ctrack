import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { useSearchParams } from "react-router";
import { api, type Account, type Category, type Entry, type Me, type Visibility } from "../api";
import { date, minorToInput, money, monthYear, parseMoney, thisMonth, today } from "../format";
import { Empty, ErrorText, Field, Loading, Money, Section, useAction, VisibilityChip } from "../ui";

export function Ledger() {
  const [params, setParams] = useSearchParams();
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });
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
  const [editing, setEditing] = useState<string | null>(null);
  const edited = entries.data?.find((e) => e.id === editing);
  const otherMonths = (months.data ?? []).filter((m) => m.month !== month);
  const categoryName = (id: string | null) => categories.data?.find((c) => c.id === id)?.name ?? "";

  const set = (key: string, value: string) => {
    const next = new URLSearchParams(params);
    next.set(key, value);
    setParams(next, { replace: true });
  };

  const totals = (entries.data ?? []).reduce(
    (t, e) => (e.kind === "income" ? { ...t, in: t.in + (e.amountMinor ?? 0) } : e.kind === "expense" ? { ...t, out: t.out + (e.amountMinor ?? 0) } : t),
    { in: 0, out: 0 },
  );

  if (accounts.isLoading) return <main className="page"><Loading /></main>;
  if (!accounts.data?.length) return <main className="page"><h1>Ledger</h1><Empty>Create an account first, under Accounts.</Empty></main>;

  return (
    <main className="page">
      <div className="row" style={{ justifyContent: "space-between" }}>
        <h1>{account?.name ?? "Ledger"}</h1>
        {account && <span className="num" style={{ fontSize: 24 }}>{money(account.balanceMinor, account.currency)}</span>}
      </div>
      <div className="fields">
        <Field label="Account">
          <select value={accountId} onChange={(e) => set("account", e.target.value)}>
            {accounts.data.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </select>
        </Field>
        <Field label="Month">
          <input type="month" value={month} onChange={(e) => set("month", e.target.value || thisMonth())} />
        </Field>
      </div>

      {account && account.role !== "viewer" && <AddEntry account={account} accounts={accounts.data} categories={categories.data ?? []} />}

      {edited && <EditEntry key={edited.id} entry={edited} categories={categories.data ?? []} onClose={() => setEditing(null)} />}

      <Section title={`Entries`} actions={<span className="muted">In <b className="pos">{money(totals.in)}</b> · Out <b className="neg">{money(totals.out)}</b></span>}>
        {entries.isLoading ? <Loading /> : entries.data?.length ? (
          <div className="scroll">
            <table>
              <thead><tr><th>Date</th><th>Payee</th><th>Category</th><th className="hide-sm">Visible to</th><th className="num">Amount</th><th /></tr></thead>
              <tbody>
                {entries.data.map((e) => {
                  const incoming = e.kind === "income" || (e.kind === "transfer" && e.toAccountId === accountId);
                  return (
                    <tr key={e.id}>
                      <td>{date(e.occurredOn)}</td>
                      <td>
                        {e.details ? <b>{e.details.payee || (e.kind === "transfer" ? "Transfer" : "—")}</b> : <i className="muted">Private entry</i>}
                        {e.details?.note && <div className="muted small">{e.details.note}</div>}
                        {e.source !== "manual" && <span className="chip" style={{ marginLeft: 6 }}>{e.source}</span>}
                      </td>
                      <td>{e.details ? categoryName(e.details.categoryId) : <span className="muted">Hidden</span>}</td>
                      <td className="hide-sm"><VisibilityChip v={e.visibility} /></td>
                      <td className="num"><Money minor={e.amountMinor === null ? null : incoming ? e.amountMinor : -e.amountMinor} currency={e.currency} signed /></td>
                      <td className="right">{e.createdBy === me.data?.id && <button type="button" className="small" onClick={() => setEditing(e.id)} aria-label={`Edit ${e.details?.payee || "entry"} of ${date(e.occurredOn)}`}>Edit</button>}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        ) : <Empty>No entries in this month.</Empty>}
        {otherMonths.length > 0 && (
          <div className="row">
            <span className="muted">Also in this account:</span>
            {otherMonths.slice(0, 6).map((m) => (
              <button key={m.month} type="button" className="small" onClick={() => set("month", m.month)}>{monthYear(m.month)} ({m.count})</button>
            ))}
          </div>
        )}
      </Section>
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
    <form className="card" aria-label="Edit entry" onSubmit={(e) => {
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

function AddEntry({ account, accounts, categories }: { account: Account; accounts: Account[]; categories: Category[] }) {
  const [kind, setKind] = useState<"expense" | "income" | "transfer">("expense");
  const [amount, setAmount] = useState("");
  const [on, setOn] = useState(today());
  const [payee, setPayee] = useState("");
  const [categoryId, setCategoryId] = useState("");
  const [note, setNote] = useState("");
  const [visibility, setVisibility] = useState<Visibility>(account.defaultVisibility);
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
    if (kind === "transfer" && !toAccount) return setFormError("Choose the account to transfer to");
    setFormError("");
    save.mutate(
      {
        accountId: account.id, kind, occurredOn: on, amountMinor: minor, visibility,
        toAccountId: kind === "transfer" ? toAccount : null,
        categoryId: kind !== "transfer" && categoryId ? categoryId : null,
        payee: payee || null, note: note || null,
      },
      { onSuccess: () => { setAmount(""); setPayee(""); setNote(""); } },
    );
  };

  return (
    <form className="card" onSubmit={submit} aria-label="New entry">
      <div className="row" style={{ justifyContent: "space-between" }}>
        <h3>New entry</h3>
        <div className="seg" role="group" aria-label="Kind">
          {(["expense", "income", "transfer"] as const).map((k) => (
            <button type="button" key={k} aria-pressed={kind === k} onClick={() => setKind(k)}>{k[0].toUpperCase() + k.slice(1)}</button>
          ))}
        </div>
      </div>
      <div className="fields">
        <Field label="Amount"><input inputMode="decimal" placeholder="0,00" value={amount} onChange={(e) => setAmount(e.target.value)} required /></Field>
        <Field label="Date"><input type="date" value={on} onChange={(e) => setOn(e.target.value)} required /></Field>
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
