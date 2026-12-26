import { Choose } from "../Choose";
import { SourceLine } from "../sources";
import { Attached } from "../documents";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Account } from "../api";
import { amountProblem, minorToInput, money, parseMoney, today } from "../format";
import { useSuggestion } from "../rates";
import { AssetSelect, emptyLoan, LoanCard, LoanInputs, loanKeys, LoanPanel, loanTerms, type LoanAction } from "../loans";
import { Pager, usePages } from "../paging";
import { NewButton, PageHead, PanelCard, PanelForm, Split } from "../panel";
import { CurrencySelect } from "../CurrencySelect";
import { communityOf, createIn, settle, startHome } from "../home";
import { Empty, ErrorText, Field, Loading, Money, Section, ShareSelect, useAction, useDefaults, useHomeName } from "../ui";
import { t, tx } from "../t";
import { word } from "../words";

type Open = { kind: "new" } | { kind: "sharing" | "opening" | "stop" | LoanAction; id: string };

export function Accounts() {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const home = useHomeName();
  const [open, setOpen] = useState<Open | null>(null);
  const [replaced, setReplaced] = useState<{ id: string; names: string[] } | null>(null);
  const { shown, pages } = usePages(accounts.data ?? []);
  const close = () => setOpen(null);
  const chosen = open && "id" in open ? accounts.data?.find((a) => a.id === open.id) : undefined;

  return (
    <main className="page">
      <PageHead title={t("Accounts")}><NewButton onClick={() => setOpen({ kind: "new" })}>{t("New account")}</NewButton></PageHead>
      <Split id={open ? `${open.kind}:${"id" in open ? open.id : ""}` : ""} onClose={close} panel={
        open?.kind === "new" ? <NewAccount onClose={close} />
          : !chosen || !open ? null
          : open.kind === "sharing" ? <Sharing account={chosen} onClose={close} />
          : open.kind === "opening" ? <Opening account={chosen} onClose={close} />
          : open.kind === "stop" ? <Stop account={chosen} onClose={close} />
          : <LoanPanel account={chosen} what={open.kind} onClose={close} onReplaced={(names) => setReplaced({ id: chosen.id, names })} />
      }>
        {accounts.isLoading ? <Loading /> : shown.length ? (
          <>
            <div className="cards wide-cards">
              {shown.map((a) => (
                <div className={`card${chosen?.id === a.id ? " selected" : ""}`} key={a.id}>
                  <div className="row between">
                    <span>
                      <Link to={`/ledger?account=${a.id}`}><b>{a.name}</b></Link><br />
                      <span className="muted">{tx("{0}{1} · {2} · you are {3}", a.kind === "virtual" ? t("Envelope · ") : "", word(a.type), a.currency, word(a.role))}</span>
                    </span>
                    <span className="right">
                      <span className="num figure">{a.type === "loan" && a.balanceMinor < 0 ? <><Money minor={-a.balanceMinor} currency={a.currency} /><span className="muted">{" "}{t("owed")}</span></> : <Money minor={a.balanceMinor} currency={a.currency} />}</span>
                      {a.laterMinor !== null && <><br /><span className="muted small"><Money minor={a.laterMinor} currency={a.currency} />{" "}{t("after entries dated ahead")}</span></>}
                    </span>
                  </div>
                  {a.communityId && <span className="muted">{tx("Belongs to: {0}", home(a))}</span>}
                  {a.type === "loan" && <LoanCard account={a} replaced={replaced?.id === a.id ? replaced.names : []} onOpen={(kind) => setOpen({ kind, id: a.id })} />}
                  {a.source && <SourceLine account={a} />}
                  <Attached kind="account" id={a.id} community={a.communityId} />
                  {a.role === "owner" && a.type === "loan" && a.openingMinor > 0 && <Owed account={a} />}
                  {(a.role === "owner" || a.role === "manager") && (
                    <div className="row manage">
                      <button type="button" className="small" aria-label={t("Sharing of {0}", a.name)} onClick={() => setOpen({ kind: "sharing", id: a.id })}>{t("Sharing")}</button>
                      {a.role === "owner" && <button type="button" className="small" aria-label={t("{0} of {1}", openingName(a), a.name)} onClick={() => setOpen({ kind: "opening", id: a.id })}>{openingName(a)}</button>}
                      {a.role === "owner" && <button type="button" className="small" aria-label={t("Deactivate or delete {0}", a.name)} onClick={() => setOpen({ kind: "stop", id: a.id })}>{t("Deactivate or delete")}</button>}
                    </div>
                  )}
                </div>
              ))}
            </div>
            <Pager pages={pages} of="accounts" />
          </>
        ) : <Empty>{t("No accounts yet. Add your first account, e.g. a current account.")}</Empty>}
        <ErrorText error={accounts.error} />
        <Inactive />
      </Split>
    </main>
  );
}

/** An account that is no longer used: put away with its history, or deleted if nothing was ever entered. */
function Stop({ account: a, onClose }: { account: Account; onClose: () => void }) {
  // Closed before the lists are asked for again: the account leaves them, this form goes with it, and nobody would close the panel any
  // more. It would come back by itself as soon as the account does.
  const stop = useAction(async () => { await api.put(`/api/accounts/${a.id}/archived`, { archived: true }); onClose(); }, balanceKeys);
  const remove = useAction(async () => { await api.del(`/api/accounts/${a.id}`); onClose(); }, balanceKeys);
  const busy = stop.isPending || remove.isPending;
  return (
    <PanelCard title={a.name} label={t("Deactivate or delete")} onClose={onClose}>
      <h3>{t("Deactivate")}</h3>
      <p>{t("The account and all its entries are kept, and you can still view them in the ledger. It is no longer offered for new entries. You can reactivate it at any time.")}</p>
      {a.balanceMinor !== 0 && <p className="warn">{tx("The balance is {0}. An inactive account is not included in your net worth. If the money has moved, record a transfer first.", money(a.balanceMinor, a.currency))}</p>}
      <div className="row"><button type="button" className="primary" disabled={busy} onClick={() => stop.mutate(undefined)}>{t("Deactivate")}</button></div>
      <h3>{t("Delete")}</h3>
      <p>{t("Only an account without entries can be deleted.")}</p>
      <div className="row"><button type="button" className="danger" disabled={busy} onClick={() => window.confirm(t("Delete {0}? This action cannot be undone.", a.name)) && remove.mutate(undefined)}>{t("Delete")}</button></div>
      <ErrorText error={stop.error ?? remove.error} />
    </PanelCard>
  );
}

function Inactive() {
  const { data } = useQuery({ queryKey: ["accounts", "inactive"], queryFn: () => api.get<Account[]>("/api/accounts?archived=true") });
  const start = useAction((id: string) => api.put(`/api/accounts/${id}/archived`, { archived: false }), balanceKeys);
  if (!data?.length) return null;
  return (
    <Section title={t("Inactive accounts")}>
      <div className="list">
        {data.map((a) => (
          <div key={a.id}><span><Link to={`/ledger?account=${a.id}`}><b>{a.name}</b></Link> <span className="muted">{word(a.type)} · {a.currency}</span></span>
            <span className="row"><Money minor={a.balanceMinor} currency={a.currency} />{a.role === "owner" && <button type="button" className="small" aria-label={t("Reactivate {0}", a.name)} disabled={start.isPending} onClick={() => start.mutate(a.id)}>{t("Reactivate")}</button>}</span></div>
        ))}
      </div>
      <ErrorText error={start.error} />
    </Section>
  );
}

function NewAccount({ onClose }: { onClose: () => void }) {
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
  return (
    <PanelForm title={t("New account")} onClose={onClose} pending={create.isPending || createLoan.isPending} wrong={wrong} error={create.error ?? createLoan.error}
      onSubmit={() => {
          const typed = opening.trim() ? parseMoney(opening) : 0;
          if (typed === null) return setWrong(amountProblem(opening));
          const openingMinor = type === "loan" && typed ? -Math.abs(typed) : typed;
          if (withPlan) {
            const answer = loanTerms(loan);
            if (!typed) return setWrong(t("Enter the outstanding amount"));
            if ("wrong" in answer) return setWrong(answer.wrong);
            const arrivedMinor = suggestion.needed ? parseMoney(arrived ?? suggestion.text) : null;
            if (suggestion.needed && !arrivedMinor) return setWrong(amountProblem(arrived ?? "", t("Enter the amount received in {0}", into?.currency)));
            setWrong("");
            return createLoan.mutate({ name, currency, owedMinor: Math.abs(typed), terms: answer.terms, arrivedInId: into?.id ?? null, arrivedOn: into ? arrivedOn : null, arrivedMinor }, { onSuccess: onClose });
          }
          setWrong("");
          create.mutate({ name, type, currency, openingMinor }, { onSuccess: onClose });
      }}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder={t("Joint household")} /></Field>
        <Field label={t("Type")}>
          <Choose value={type} onChange={(e) => setType(e.target.value)}>
            {["checking", "savings", "cash", "credit", "investment", "loan"].map((k) => <option key={k} value={k}>{word(k)}</option>)}
          </Choose>
        </Field>
        <Field label={t("Currency")}><CurrencySelect value={currency} onChange={(c) => { setCurrency(c); setArrived(null); }} /></Field>
        <Field label={type === "loan" ? t("Outstanding amount") : t("Opening balance")}><input inputMode="decimal" value={opening} onChange={(e) => setOpening(e.target.value)} placeholder="0,00" /></Field>
        {isLoan && <>
          <LoanInputs value={loan} onChange={setLoan} owedMinor={parseMoney(opening)} currency={currency} assetAsked={went === "seller"} />
          <Field label={t("Use of the loan")} wide><Choose value={went} onChange={(e) => { setWent(e.target.value); setArrived(null); }}>
            <option value="">{t("Existing loan")}</option><option value="seller">{t("Paid directly to the seller")}</option>
            {accounts.data?.filter((a) => a.role !== "viewer" && a.type !== "loan").map((a) => <option key={a.id} value={a.id}>{t("Into {0}", a.name)}</option>)}
          </Choose></Field>
          {went === "seller" && <AssetSelect label={t("Purchased asset")} value={loan.itemId} onChange={(itemId) => setLoan({ ...loan, itemId })} />}
          {into && <Field label={t("Date received")}><input type="date" value={arrivedOn} onChange={(e) => setArrivedOn(e.target.value)} /></Field>}
          {suggestion.needed && <Field label={t("Amount received in {0}", into?.currency)}><input inputMode="decimal" value={arrived ?? suggestion.text} onChange={(e) => setArrived(e.target.value)} /></Field>}
        </>}
        <ShareSelect value={community} onChange={setCommunity} />
      </div>
    </PanelForm>
  );
}

/** A loan that was entered without a minus counts as money one has. */
function Owed({ account }: { account: Account }) {
  const flip = useAction(() => api.put(`/api/accounts/${account.id}/opening`, { openingMinor: -account.openingMinor }), balanceKeys);
  return (
    <div className="row">
      <span className="warn">{t("This amount is shown as an asset. Is it a debt?")}</span>
      <button type="button" className="small" disabled={flip.isPending} onClick={() => flip.mutate(undefined)}>{t("Yes, it is a debt")}</button>
      <ErrorText error={flip.error} />
    </div>
  );
}

const balanceKeys = [["accounts"], ["entries"], ["networth"], ["forecasts"], ["loan"], ["planned"]];

const openingName = (a: Account) => (a.type === "loan" ? t("Outstanding at the start") : t("Opening balance"));

/** To correct what was entered when the account was made. */
function Opening({ account, onClose }: { account: Account; onClose: () => void }) {
  const sign = account.type === "loan" ? -1 : 1; // a loan asks what is owed
  const [opening, setOpening] = useState(minorToInput(sign * account.openingMinor || 0));
  const [wrong, setWrong] = useState("");
  const save = useAction((openingMinor: number) => api.put(`/api/accounts/${account.id}/opening`, { openingMinor }), balanceKeys);
  return (
    <PanelForm title={`${openingName(account)}, ${account.name}`} label={openingName(account)} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error} onSubmit={() => {
      const minor = parseMoney(opening);
      if (minor === null) return setWrong(amountProblem(opening));
      setWrong("");
      save.mutate(sign * minor || 0, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={sign < 0 ? t("What was the outstanding amount before the first entry?") : t("Balance before the first entry")} wide><input inputMode="decimal" value={opening} onChange={(e) => setOpening(e.target.value)} required /></Field>
      </div>
      <p className="muted small">{t("All balances of this account change by the same amount.")}</p>
    </PanelForm>
  );
}

const roles = <><option value="viewer">{t("Viewer")}</option><option value="contributor">{t("Contributor")}</option><option value="manager">{t("Manager")}</option></>;

function Sharing({ account, onClose }: { account: Account; onClose: () => void }) {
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
    <PanelCard title={t("Sharing, {0}", account.name)} label={t("Sharing")} onClose={onClose}>
      {account.role === "owner" && (
        <form className="stack" aria-label={t("Share with a community")} onSubmit={(e) => { e.preventDefault(); share.mutate(undefined, { onSuccess: onClose }); }}>
          <div className="fields">
            <ShareSelect value={community} onChange={setCommunity} record={account} />
            <Field label={t("Role of its members")} wide><select value={role} onChange={(e) => setRole(e.target.value)}>{roles}</select></Field>
          </div>
          <ErrorText error={share.error} />
          <div className="row"><button className="primary" disabled={share.isPending}>{t("Save")}</button><button type="button" onClick={onClose}>{t("Cancel")}</button></div>
        </form>
      )}
      <form className="stack" aria-label={t("Add a person")} onSubmit={(e) => { e.preventDefault(); addMember.mutate({ email, role: memberRole }, { onSuccess: () => setEmail("") }); }}>
        <h3>{account.role === "owner" ? t("Or add a person") : t("Add a person")}</h3>
        <div className="fields">
          <Field label={t("Email")} wide><input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required /></Field>
          <Field label={t("Role")} wide><select value={memberRole} onChange={(e) => setMemberRole(e.target.value)}>{roles}</select></Field>
        </div>
        <ErrorText error={addMember.error} />
        <div className="row"><button disabled={addMember.isPending}>{t("Add")}</button>{addMember.isSuccess && <span className="muted" role="status">{t("Added.")}</span>}</div>
      </form>
    </PanelCard>
  );
}
