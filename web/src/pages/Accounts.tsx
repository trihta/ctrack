import { Attached } from "../documents";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Account } from "../api";
import { amountProblem, minorToInput, parseMoney, today } from "../format";
import { useSuggestion } from "../rates";
import { AssetSelect, emptyLoan, LoanCard, LoanInputs, loanKeys, loanTerms } from "../loans";
import { CurrencySelect } from "../CurrencySelect";
import { communityOf, createIn, settle, startHome } from "../home";
import { Empty, ErrorText, Field, Loading, Money, Section, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";

export function Accounts() {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const home = useHomeName();

  return (
    <main className="page">
      <h1>Accounts</h1>
      <div className="grid">
        <Section title="Your accounts">
          {accounts.isLoading ? <Loading /> : accounts.data?.length ? (
            <div className="stack">
              {accounts.data.map((a) => (
                <div className="card" key={a.id}>
                  <div className="row" style={{ justifyContent: "space-between" }}>
                    <span>
                      <Link to={`/ledger?account=${a.id}`}><b>{a.name}</b></Link><br />
                      <span className="muted">{a.kind === "virtual" ? "Envelope · " : ""}{a.type} · {a.currency} · you are {a.role}</span>
                    </span>
                    <span className="right">
                      <span className="num" style={{ fontSize: 20 }}>{a.type === "loan" && a.balanceMinor < 0 ? <><Money minor={-a.balanceMinor} currency={a.currency} /><span className="muted"> owed</span></> : <Money minor={a.balanceMinor} currency={a.currency} />}</span>
                      {a.laterMinor !== null && <><br /><span className="muted small"><Money minor={a.laterMinor} currency={a.currency} /> after entries dated ahead</span></>}
                    </span>
                  </div>
                  {a.communityId && <span className="muted">Belongs to: {home(a)}</span>}
                  {a.type === "loan" && <LoanCard account={a} />}
                  <Attached kind="account" id={a.id} community={a.communityId} />
                  {(a.role === "owner" || a.role === "manager") && <Sharing account={a} />}
                  {a.role === "owner" && <Opening account={a} />}
                  {a.role === "owner" && a.type === "loan" && a.openingMinor > 0 && <Owed account={a} />}
                </div>
              ))}
            </div>
          ) : <Empty>No accounts yet. Create one on the right.</Empty>}
        </Section>
        <NewAccount />
      </div>
    </main>
  );
}

function NewAccount() {
  const [name, setName] = useState("");
  const [type, setType] = useState("checking");
  const defaults = useDefaults();
  const [currency, setCurrency] = useState(defaults.defaultCurrency);
  const [opening, setOpening] = useState("");
  const [wrong, setWrong] = useState("");
  const [community, setCommunity] = useState(defaults.defaultCommunityId ?? "");
  const create = useAction((b: object) => createIn("account", "/api/accounts", b, community), [["accounts"], ["networth"]]);
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  // A loan: with an interest rate it gets a plan, without one it is only a debt.
  const [loan, setLoan] = useState(() => emptyLoan(defaults.defaultAccountId ?? ""));
  const [went, setWent] = useState(""); // "": an older loan; "seller"; else the account the money arrived in
  const into = accounts.data?.find((a) => a.id === went);
  const [arrivedOn, setArrivedOn] = useState(today());
  const [arrived, setArrived] = useState<string | null>(null);
  const suggestion = useSuggestion(parseMoney(opening), currency, into?.currency, arrivedOn);
  const createLoan = useAction((b: object) => createIn("account", "/api/loans", b, community), loanKeys);
  const isLoan = type === "loan";
  const withPlan = isLoan && (loan.rate.trim() || loan.nextDue || loan.years.trim() || loan.instalment.trim() || went);
  const clear = () => { setName(""); setOpening(""); setLoan(emptyLoan(defaults.defaultAccountId ?? "")); setWent(""); setArrived(null); };
  return (
    <Section title="New account">
      <form
        className="fields"
        onSubmit={(e) => {
          e.preventDefault();
          const typed = opening.trim() ? parseMoney(opening) : 0;
          if (typed === null) return setWrong(amountProblem(opening));
          const openingMinor = type === "loan" && typed ? -Math.abs(typed) : typed;
          if (withPlan) {
            const answer = loanTerms(loan);
            if (!typed) return setWrong("Enter how much you owe");
            if ("wrong" in answer) return setWrong(answer.wrong);
            const arrivedMinor = suggestion.needed ? parseMoney(arrived ?? suggestion.text) : null;
            if (suggestion.needed && !arrivedMinor) return setWrong(amountProblem(arrived ?? "", `Enter how much arrived in ${into?.currency}`));
            setWrong("");
            return createLoan.mutate({ name, currency, owedMinor: Math.abs(typed), terms: answer.terms, arrivedInId: into?.id ?? null, arrivedOn: into ? arrivedOn : null, arrivedMinor }, { onSuccess: clear });
          }
          setWrong("");
          create.mutate({ name, type, currency, openingMinor }, { onSuccess: clear });
        }}
      >
        <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Joint household" /></Field>
        <Field label="Type">
          <select value={type} onChange={(e) => setType(e.target.value)}>
            {["checking", "savings", "cash", "credit", "investment", "loan"].map((t) => <option key={t}>{t}</option>)}
          </select>
        </Field>
        <Field label="Currency"><CurrencySelect value={currency} onChange={(c) => { setCurrency(c); setArrived(null); }} /></Field>
        <Field label={type === "loan" ? "How much do you owe?" : "Opening balance"}><input inputMode="decimal" value={opening} onChange={(e) => setOpening(e.target.value)} placeholder="0,00" /></Field>
        {isLoan && <>
          <LoanInputs value={loan} onChange={setLoan} owedMinor={parseMoney(opening)} currency={currency} assetAsked={went === "seller"} />
          <Field label="Where did the money go?" wide><select value={went} onChange={(e) => { setWent(e.target.value); setArrived(null); }}>
            <option value="">I already had this loan</option><option value="seller">Straight to the seller</option>
            {accounts.data?.filter((a) => a.role !== "viewer" && a.type !== "loan").map((a) => <option key={a.id} value={a.id}>Into {a.name}</option>)}
          </select></Field>
          {went === "seller" && <AssetSelect label="What was bought?" value={loan.itemId} onChange={(itemId) => setLoan({ ...loan, itemId })} />}
          {into && <Field label="Arrived on"><input type="date" value={arrivedOn} onChange={(e) => setArrivedOn(e.target.value)} /></Field>}
          {suggestion.needed && <Field label={`Arrived in ${into?.currency}`}><input inputMode="decimal" value={arrived ?? suggestion.text} onChange={(e) => setArrived(e.target.value)} /></Field>}
        </>}
        <ShareSelect value={community} onChange={setCommunity} />
        <button className="primary" disabled={create.isPending || createLoan.isPending}>Create</button>
      </form>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={create.error ?? createLoan.error} />
    </Section>
  );
}

/** A loan that was entered without a minus counts as money one has. */
function Owed({ account }: { account: Account }) {
  const flip = useAction(() => api.put(`/api/accounts/${account.id}/opening`, { openingMinor: -account.openingMinor }), balanceKeys);
  return (
    <div className="row">
      <span className="warn">Shown as money you have. Is this what you owe?</span>
      <button type="button" className="small" disabled={flip.isPending} onClick={() => flip.mutate(undefined)}>Yes, I owe it</button>
      <ErrorText error={flip.error} />
    </div>
  );
}

const balanceKeys = [["accounts"], ["entries"], ["networth"], ["forecasts"], ["loan"], ["planned"]];

/** To correct what was entered when the account was made. */
function Opening({ account }: { account: Account }) {
  const sign = account.type === "loan" ? -1 : 1; // a loan asks what is owed
  const [opening, setOpening] = useState(minorToInput(sign * account.openingMinor || 0));
  const [wrong, setWrong] = useState("");
  const save = useAction((openingMinor: number) => api.put(`/api/accounts/${account.id}/opening`, { openingMinor }), balanceKeys);
  return (
    <details>
      <summary className="muted">{sign < 0 ? "What you owed at the start" : "Opening balance"}</summary>
      <form className="fields" style={{ marginTop: 10 }} onSubmit={(e) => {
        e.preventDefault();
        const minor = parseMoney(opening);
        if (minor === null) return setWrong(amountProblem(opening));
        setWrong("");
        save.mutate(sign * minor || 0);
      }}>
        <Field label={sign < 0 ? "How much did you owe before the first entry?" : "Balance before the first entry"}><input inputMode="decimal" value={opening} onChange={(e) => setOpening(e.target.value)} required /></Field>
        <button className="small" disabled={save.isPending}>Save</button>
      </form>
      <p className="muted small">Every balance of this account changes by the same amount.</p>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={save.error} />
      {save.isSuccess && !wrong && <p className="muted">Saved.</p>}
    </details>
  );
}

function Sharing({ account }: { account: Account }) {
  const [community, setCommunity] = useState(startHome(account, null));
  const [role, setRole] = useState(account.communityRole);
  const [email, setEmail] = useState("");
  const [memberRole, setMemberRole] = useState("contributor");
  const share = useAction(async () => {
    await api.put(`/api/accounts/${account.id}/community`, { communityId: communityOf(community), role });
    await settle("account", account.id, community, account);
  }, [["accounts"], ["communities"]]);
  const addMember = useAction((b: object) => api.post(`/api/accounts/${account.id}/members`, b), [["accounts"]]);
  return (
    <details>
      <summary className="muted">Sharing</summary>
      <div className="stack" style={{ marginTop: 10 }}>
        {account.role === "owner" && <div className="fields">
          <ShareSelect value={community} onChange={setCommunity} record={account} />
          <Field label="Role of its members">
            <select value={role} onChange={(e) => setRole(e.target.value)}>
              <option value="viewer">Viewer</option><option value="contributor">Contributor</option><option value="manager">Manager</option>
            </select>
          </Field>
          <button className="small" disabled={share.isPending} onClick={() => share.mutate(undefined)}>Save</button>
        </div>}
        <ErrorText error={share.error} />
        <form className="fields" onSubmit={(e) => { e.preventDefault(); addMember.mutate({ email, role: memberRole }, { onSuccess: () => setEmail("") }); }}>
          <Field label={account.role === "owner" ? "Or add one person by email" : "Add one person by email"} wide><input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required /></Field>
          <Field label="Role">
            <select value={memberRole} onChange={(e) => setMemberRole(e.target.value)}>
              <option value="viewer">Viewer</option><option value="contributor">Contributor</option><option value="manager">Manager</option>
            </select>
          </Field>
          <button className="small">Add</button>
        </form>
        <ErrorText error={addMember.error} />
        {addMember.isSuccess && <p className="muted">Added.</p>}
      </div>
    </details>
  );
}
