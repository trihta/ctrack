import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { useNavigate, useSearchParams } from "react-router";
import { api, type Account, type Fit } from "../api";
import { bankKeys, bankState, Difference, untilText, type Bound } from "../bank";
import { ago, date, thisMonth, today } from "../format";
import { PairingCode } from "./Agents";
import { BuildLine } from "../versions";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Section, useAction } from "../ui";
import { language, t, tx } from "../t";

interface Real { ref: string; bank: string; country: string; name: string; iban: string; currency: string; validUntil: string }
interface Computer { name: string; version: string | null; online: boolean; lastSeenAt: string | null; fit: Fit | null }
interface State { there: boolean; computer: Computer | null; started: boolean; ready: boolean; applicationId: string | null; returnTo: string; problem: string | null; found: Real[]; bound: Bound[] }
interface Bank { name: string; country: string; days: number }

const nameOf = (r: { bank: string; iban?: string; number?: string; name?: string }) => [r.bank, r.name, r.iban ?? r.number].filter(Boolean).join(", ");

/** The bank: a key of one's own, an approval at the bank, and which account there belongs to which one here. docs/bank-plugin.md */
export function BankConnection() {
  const state = useQuery({ queryKey: ["bank"], queryFn: () => api.get<State>("/api/bank"), refetchInterval: (q) => (q.state.data?.bound.some((b) => !b.lastSyncAt && b.status === "active") ? 5_000 : !q.state.data?.started || q.state.data.computer ? 15_000 : 60_000) });
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const [open, setOpen] = useState<"approve" | { bind: string } | null>(null);
  const finish = useFinish();
  const close = () => setOpen(null);
  const s = state.data;
  const free = s?.found.filter((r) => !s.bound.some((b) => b.ref === r.ref)) ?? [];
  const chosen = open && open !== "approve" ? free.find((r) => r.ref === open.bind) : undefined;
  const live = !!s && s.started && (s.computer ? s.computer.online : s.there); // whoever has the key can be asked now

  return (
    <main className="page">
      <PageHead title={t("Bank connection")}>{live && s?.ready && <NewButton onClick={() => setOpen("approve")}>{t("Bank")}</NewButton>}</PageHead>
      <Split id={open === "approve" ? "approve" : chosen?.ref ?? ""} onClose={close} panel={open === "approve" ? <Approve onClose={close} /> : chosen && <Bind real={chosen} accounts={accounts.data ?? []} onClose={close} />}>
        {finish.isPending && <Loading what={t("Asking the bank for your accounts")} />}
        <ErrorText error={finish.error ?? state.error} />
        {finish.data && <p className="pos" role="status">{finish.data.renewed ? t("Approved. Your accounts go on where they stopped.") : t("Approved. Now choose which account here each one belongs to.")}</p>}
        {!s ? state.isLoading && <Loading /> : !s.started ? <Where there={s.there} />
        : <>
          {s.computer ? <Computer computer={s.computer} /> : !s.there && <p className="error" role="alert">{t("The bank plugin is not running on this server.")}</p>}
          <ErrorText error={s.problem} />
          {!s.ready && !s.problem && live && <SetUp returnTo={s.returnTo} />}
          {s.ready && <>
            {!!free.length && <Section title={t("Not bound yet")}>
              <div className="cards wide-cards">{free.map((r) => (
                <div key={r.ref} className={`card${chosen === r ? " selected" : ""}`} role="group" aria-label={nameOf(r)}>
                  <h3>{r.bank}</h3><span className="muted">{[r.name, r.iban, r.currency].filter(Boolean).join(" · ")}</span>
                  <div className="row bottom"><button type="button" className="small primary" onClick={() => setOpen({ bind: r.ref })}>{t("Choose the account here")}</button></div>
                </div>
              ))}</div>
            </Section>}
            <Section title={t("Bound accounts")}>
              {s.bound.length ? <div className="cards wide-cards">{s.bound.map((b) => <BoundCard key={b.id} bound={b} account={accounts.data?.find((a) => a.id === b.accountId)} onApprove={() => setOpen("approve")} />)}</div>
                : <Empty>{free.length ? t("Choose above which account here each bank account belongs to.") : t("No bank yet. Press Bank, choose yours and approve it there.")}</Empty>}
            </Section>
          </>}
          <Remove />
        </>}
      </Split>
    </main>
  );
}

const releases = "https://github.com/trihta/ctrack/releases";

/** Where the key is made and stays. It can't be moved later, only made anew. */
function Where({ there }: { there: boolean }) {
  const start = useAction(() => api.post("/api/bank/key"), [["bank"]]);
  const pair = useAction(() => api.post<{ code: string; expiresAt: string }>("/api/bank/computer", {}), []);
  return (
    <Section title={t("Your payments, by themselves")}>
      <p>{t("{app} can read your bank accounts and enter what the bank has booked. It can only read: it has no way to pay.")}</p>
      <p className="muted">{t("The way to the bank is Enable Banking, a licensed company in Finland. For your own accounts it is free, but it sees the payments it passes on.")}</p>
      <h3>{t("Where should the key to your bank be?")}</h3>
      <div className="cards wide-cards">
        <div className="card" role="group" aria-label={t("On my computer")}>
          <h3>{t("On my computer")}</h3>
          <ul className="plain-list small">
            <li>{t("Only you have the key. Nobody who runs the server can get at it.")}</li>
            <li>{t("Your accounts are read while your computer is on.")}</li>
            <li>{t("You install a small program, for Windows or Linux.")}</li>
          </ul>
          {!pair.data ? <div className="row bottom"><button type="button" className="primary" disabled={pair.isPending} onClick={() => pair.mutate(undefined)}>{t("Use my computer")}</button></div> : <>
            <ol className="stack steps small">
              <li>{tx("Download {0} from {1} and unpack it.", <code>ctrack-bank</code>, <a href={releases} target="_blank" rel="noreferrer">{t("the releases page")}</a>)}</li>
              <li>{t("Open a terminal in that folder and run this. This page goes on by itself then.")}</li>
            </ol>
            <PairingCode code={pair.data.code} expiresAt={pair.data.expiresAt} command={`ctrack-bank pair ${window.location.origin} ${pair.data.code}`} />
          </>}
          <ErrorText error={pair.error} />
        </div>
        <div className="card" role="group" aria-label={t("On the server")}>
          <h3>{t("On the server")}</h3>
          <ul className="plain-list small">
            <li>{t("Your accounts are read twice a day, also when your computer is off.")}</li>
            <li>{t("The key is stored encrypted in a closed part of the server. Other people and the admin console can't get at it, but whoever has full control of the server could.")}</li>
            <li>{t("Nothing to install.")}</li>
          </ul>
          <div className="row bottom">{there ? <button type="button" disabled={start.isPending} onClick={() => start.mutate(undefined)}>{start.isPending ? t("Making your key…") : t("Use the server")}</button>
            : <span className="muted small">{t("The bank plugin is not running on this server.")}</span>}</div>
          <ErrorText error={start.error} />
        </div>
      </div>
    </Section>
  );
}

function Computer({ computer: c }: { computer: Computer }) {
  return (
    <div className="stack">
      <span><span className={`dot${c.online ? " on" : ""}`} />{t("The key is on {0}.", c.name)} <span className="muted small">{t("last heard {0}", ago(c.lastSeenAt))}</span></span>
      <BuildLine fit={c.fit} />
      {!c.online && <p className="warn small">{t("Your computer is off, or ctrack-bank isn't running there. Your accounts wait and are read when it is back.")}</p>}
    </div>
  );
}

/** Back from the bank with a code in the address: it is used once, and taken out of the address and the history at once. */
function useFinish() {
  const [query] = useSearchParams();
  const go = useNavigate();
  const done = useRef(false);
  const finish = useAction((b: object) => api.post<{ found: number; renewed: number }>("/api/bank/finish", b), bankKeys);
  const send = finish.mutate;
  useEffect(() => {
    const [code, state] = [query.get("code"), query.get("state")];
    if (!code && !state) return;
    if (!done.current && code && state) { done.current = true; send({ code, state }); }
    go("/settings/bank", { replace: true });
  }, [query, go, send]);
  return finish;
}

function SetUp({ returnTo }: { returnTo: string }) {
  const [id, setId] = useState("");
  const [copied, setCopied] = useState(false);
  const save = useAction((applicationId: string) => api.post("/api/bank/application", { applicationId }), [["bank"]]);
  return (
    <Section title={t("Set it up")}>
      <ol className="stack steps">
        <li>{tx("{0} It is not secret: the key that belongs to it stays where it was made.", <a href="/api/bank/certificate" download="ctrack-bank-certificate.pem">{t("Download your certificate.")}</a>)}</li>
        <li>{tx("Make an account at {0} and add an application under API applications: environment Production, and upload the certificate instead of having a key made there.", <a href="https://enablebanking.com/sign-in/" target="_blank" rel="noreferrer">enablebanking.com</a>)}</li>
        <li>{t("As the redirect address enter:")}
          <div className="row"><code className="wrap">{returnTo}</code><button type="button" className="small" onClick={() => void navigator.clipboard.writeText(returnTo).then(() => setCopied(true), () => { /* not allowed here: it can be marked by hand */ })}>{copied ? t("Copied") : t("Copy")}</button></div></li>
        <li>{t("Then press Activate by linking accounts there, and link the bank accounts you want to see here.")}</li>
        <li>
          <form className="stack" aria-label={t("Application ID")} onSubmit={(e) => { e.preventDefault(); save.mutate(id); }}>
            <Field label={t("Copy the application ID into this field")}><input value={id} maxLength={60} autoComplete="off" spellCheck={false} onChange={(e) => setId(e.target.value)} required placeholder="12345678-1234-1234-1234-123456789abc" /></Field>
            <ErrorText error={save.error} />
            <div className="row"><button className="primary" disabled={save.isPending}>{save.isPending ? t("Checking…") : t("Check and save")}</button></div>
          </form>
        </li>
      </ol>
    </Section>
  );
}

const countries = "AT BE BG HR CY CZ DK EE FI FR DE GR HU IS IE IT LV LI LT LU MT NL NO PL PT RO SK SI ES SE GB".split(" ");

function Approve({ onClose }: { onClose: () => void }) {
  const names = new Intl.DisplayNames([language()], { type: "region" });
  const [country, setCountry] = useState(() => navigator.languages.map((l) => l.split("-")[1] ?? (l === "sl" ? "SI" : "")).find((c) => countries.includes(c)) ?? "SI");
  const [bank, setBank] = useState("");
  const banks = useQuery({ queryKey: ["banks", country], queryFn: () => api.get<Bank[]>(`/api/bank/banks?country=${country}`), staleTime: 3_600_000 });
  const start = useAction((b: object) => api.post<{ url: string }>("/api/bank/start", b), []);
  const chosen = banks.data?.find((b) => b.name === bank);
  return (
    <PanelForm title={t("Bank")} submit={t("Go to the bank")} onClose={onClose} pending={start.isPending || start.isSuccess} error={banks.error ?? start.error}
      onSubmit={() => start.mutate({ bank, country }, { onSuccess: (r) => { if (new URL(r.url).protocol === "https:") window.location.assign(r.url); } })}>
      <p>{t("You approve it at your bank, as for a payment, but only for reading. Choose the same accounts there that you linked in Enable Banking.")}</p>
      <div className="fields">
        <Field label={t("Country")} wide><select value={country} onChange={(e) => { setCountry(e.target.value); setBank(""); }}>{countries.map((c) => ({ c, name: names.of(c) ?? c })).sort((a, b) => a.name.localeCompare(b.name)).map(({ c, name }) => <option key={c} value={c}>{name}</option>)}</select></Field>
        <Field label={t("Your bank")} wide><select value={bank} onChange={(e) => setBank(e.target.value)} required><option value="">{banks.isLoading ? t("Loading") : t("Choose")}</option>{banks.data?.map((b) => <option key={b.name} value={b.name}>{b.name}</option>)}</select></Field>
      </div>
      {chosen && <p className="muted small">{t("Your bank asks again after {0} days. The calendar shows when.", chosen.days)}</p>}
    </PanelForm>
  );
}

function Bind({ real, accounts, onClose }: { real: Real; accounts: Account[]; onClose: () => void }) {
  const fits = accounts.filter((a) => a.kind === "real" && a.type !== "loan" && a.role !== "viewer" && !a.bank && (!real.currency || a.currency === real.currency));
  const [account, setAccount] = useState(fits.length === 1 ? fits[0].id : "");
  const [from, setFrom] = useState(`${thisMonth()}-01`);
  const [match, setMatch] = useState(true);
  const own = account === "new" || fits.find((a) => a.id === account)?.role === "owner";
  const bind = useAction(async () => {
    const accountId = account === "new" ? (await api.post<{ id: string }>("/api/accounts", { name: [real.bank, real.iban.slice(-4)].filter(Boolean).join(" "), type: "checking", currency: real.currency || "EUR", openingMinor: 0 })).id : account;
    await api.post("/api/bank/bindings", { ref: real.ref, accountId, from, matchBalance: match && own });
  }, bankKeys);
  return (
    <PanelForm title={t("Bind {0}", real.bank)} label={t("Choose the account here")} submit={t("Bind")} onClose={onClose} pending={bind.isPending} error={bind.error} onSubmit={() => bind.mutate(undefined, { onSuccess: onClose })}>
      <p className="muted">{nameOf(real)}</p>
      <div className="fields">
        <Field label={t("Account here")} wide><select value={account} onChange={(e) => setAccount(e.target.value)} required>
          <option value="">{t("Choose")}</option><option value="new">{t("Make a new account")}</option>{fits.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
        </select></Field>
        <Field label={t("Enter payments from")} wide><input type="date" value={from} max={today()} onChange={(e) => setFrom(e.target.value)} required /></Field>
      </div>
      {own && <label className="check"><input type="checkbox" checked={match} onChange={(e) => setMatch(e.target.checked)} /> {t("Then set the opening balance so that both have the same balance")}</label>}
      <p className="muted small">{t("Payments that you entered yourself are recognised by day and amount and not entered twice. Whoever sees the account here sees the payments too.")}</p>
    </PanelForm>
  );
}

const problems: Record<string, string> = {
  away: t("Your computer was off. It is read when it is back."),
  busy: t("The bank allows only a few requests a day."), bank: t("The bank didn't answer."), refused: t("The bank refused the request."), unreachable: t("Enable Banking couldn't be reached."), missing: t("The bank plugin wasn't running."),
  application: t("Enable Banking doesn't accept the application any more."), gone: t("The key can't be opened any more. Remove the connection below and set it up again."),
};

function BoundCard({ bound: b, account, onApprove }: { bound: Bound; account?: Account; onApprove: () => void }) {
  const now = useAction(() => api.post(`/api/bank/bindings/${b.id}/update`), bankKeys);
  const remove = useAction(() => api.del(`/api/bank/bindings/${b.id}`), bankKeys);
  const state = bankState(b);
  return (
    <div className="card" role="group" aria-label={nameOf(b)}>
      <div className="row between"><h3>{account?.name ?? t("No account")}</h3><span className={`chip ${state.tone}`}>{state.text}</span></div>
      <span className="muted">{nameOf(b)}</span>
      <span className="muted small">{[b.lastSyncAt ? t("Read {0}", ago(b.lastSyncAt)) : "", untilText(b), b.from ? t("Payments from {0}", date(b.from)) : ""].filter(Boolean).join(" · ")}</span>
      {b.problem && problems[b.problem] && <span className="warn small">{problems[b.problem]}</span>}
      {account && b.balanceMinor !== null && <Difference account={account} bound={b} />}
      <div className="row bottom">
        {b.status === "expired" ? <button type="button" className="small primary" onClick={onApprove}>{t("Approve again")}</button>
          : <button type="button" className="small" disabled={now.isPending} onClick={() => now.mutate(undefined)}>{now.isSuccess ? t("In a moment…") : t("Read now")}</button>}
        <button type="button" className="small danger" disabled={remove.isPending} onClick={() => window.confirm(t("Stop reading {0}? The entries stay. To start again you approve it at the bank once more.", nameOf(b))) && remove.mutate(undefined)}>{t("Unbind")}</button>
      </div>
      <ErrorText error={now.error ?? remove.error} />
    </div>
  );
}

function Remove() {
  const remove = useAction(() => api.del("/api/bank"), bankKeys);
  return (
    <div className="stack">
      <p className="muted small">{t("Removing it deletes your key for good and ends the approvals at the bank. Your entries stay.")}</p>
      <div className="row"><button type="button" className="small danger" disabled={remove.isPending} onClick={() => window.confirm(t("Remove the bank connection with its key? Your entries stay.")) && remove.mutate(undefined)}>{t("Remove the bank connection")}</button></div>
      <ErrorText error={remove.error} />
    </div>
  );
}
