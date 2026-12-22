import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Account } from "../api";
import { ErrorText, Loading, useAction, useCommunities, useDefaults } from "../ui";

const formats: [string, string][] = [["sl-SI", "Slovenian"], ["de-DE", "German"], ["hr-HR", "Croatian"], ["it-IT", "Italian"], ["en-GB", "English (UK)"], ["en-US", "English (US)"]];

const sample = (locale?: string) => {
  const number = new Intl.NumberFormat(locale, { minimumFractionDigits: 2, useGrouping: "always" }).format(1234.5);
  return `${number}, ${new Date(2026, 11, 31).toLocaleDateString(locale)}`;
};

/** What new records start with. Each form still lets you choose something else. */
export function Defaults() {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const communities = useCommunities();
  if (accounts.isLoading || communities.isLoading) return <main className="page"><Loading /></main>;
  return <DefaultsForm accounts={accounts.data ?? []} communities={communities.data ?? []} />;
}

function DefaultsForm({ accounts, communities }: { accounts: Account[]; communities: { id: string; name: string }[] }) {
  const now = useDefaults();
  const [currency, setCurrency] = useState(now.defaultCurrency);
  const [visibility, setVisibility] = useState<string>(now.defaultVisibility ?? "");
  const [account, setAccount] = useState(now.defaultAccountId ?? "");
  const [community, setCommunity] = useState(now.defaultCommunityId ?? "");
  const [all, setAll] = useState(now.ledgerShowsAll ? "all" : "one");
  const [locale, setLocale] = useState(now.locale ?? "");
  const save = useAction((b: object) => api.put("/api/preferences/defaults", b), [["preferences"]]);
  // "Saved" disappears with the next change.
  const change = (set: (v: string) => void) => (v: string) => { save.reset(); set(v); };

  return (
    <main className="page">
      <div>
        <h1>Defaults</h1>
        <p className="muted">What new entries, accounts and plans start with. You can change it each time.</p>
      </div>
      <form className="settings" aria-label="Defaults" onSubmit={(e) => {
        e.preventDefault();
        save.mutate({
          defaultCurrency: currency, defaultVisibility: visibility || null, defaultAccountId: account || null, defaultCommunityId: community || null,
          ledgerShowsAll: all === "all", locale: locale || null,
        });
      }}>
        <Row id="d-account" title="Account" text="Chosen first for new entries, receipts and bills">
          <select id="d-account" value={account} onChange={(e) => change(setAccount)(e.target.value)}>
            <option value="">The first one</option>
            {accounts.filter((a) => a.role !== "viewer").map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
          </select>
        </Row>
        <Row id="d-ledger" title="Ledger opens with" text="You can pick other accounts there at any time">
          <select id="d-ledger" value={all} onChange={(e) => change(setAll)(e.target.value)}><option value="one">The account above</option><option value="all">All accounts</option></select>
        </Row>
        <Row id="d-visibility" title="Who sees the details" text="Payee, category and note of new entries in shared accounts">
          <select id="d-visibility" value={visibility} onChange={(e) => change(setVisibility)(e.target.value)}>
            <option value="">As each account is set</option><option value="account">Everyone on the account</option><option value="amount_only">Amount only</option>
          </select>
        </Row>
        <Row id="d-community" title="Share new things with" text="Accounts, plans, lists, shopping and assets you add">
          <select id="d-community" value={community} onChange={(e) => change(setCommunity)(e.target.value)}>
            <option value="">Only me</option>
            {communities.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
          </select>
        </Row>
        <Row id="d-currency" title="Currency" text="For new accounts. Existing accounts keep theirs">
          <input id="d-currency" value={currency} onChange={(e) => change(setCurrency)(e.target.value.toUpperCase())} maxLength={3} pattern="[A-Z]{3}" required list="currencies" />
          <datalist id="currencies">{["EUR", "USD", "GBP", "CHF", "HUF", "CZK", "PLN", "BAM", "RSD"].map((c) => <option key={c} value={c} />)}</datalist>
        </Row>
        <Row id="d-format" title="Numbers and dates" text={`Looks like ${sample(locale || undefined)}`}>
          <select id="d-format" value={locale} onChange={(e) => change(setLocale)(e.target.value)}>
            <option value="">As the browser is set</option>
            {formats.map(([id, name]) => <option key={id} value={id}>{name}</option>)}
          </select>
        </Row>
        <div className="row">
          <button className="primary" disabled={save.isPending}>Save</button>
          {save.isSuccess && <span className="pos" role="status">Saved.</span>}
        </div>
        <ErrorText error={save.error} />
      </form>
    </main>
  );
}

function Row({ id, title, text, children }: { id: string; title: string; text: string; children: React.ReactNode }) {
  return (
    <div className="setting">
      <div><label htmlFor={id}><b>{title}</b></label><div className="muted small">{text}</div></div>
      <div>{children}</div>
    </div>
  );
}
