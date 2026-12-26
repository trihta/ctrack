import { Choose } from "./Choose";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Account } from "./api";
import { ago, amountProblem, date, money, parseMoney, thisMonth, today } from "./format";
import { PanelCard, PanelForm } from "./panel";
import { ErrorText, Field, Loading, Section, useAction } from "./ui";
import { t, tx } from "./t";

/** A real account that a plugin can read, and the account here that it is bound to. The same for every plugin that enters payments. */
export interface Source {
  id: string; plugin: string; accountId: string | null; status: "pending" | "active" | "expired" | "error" | "revoked"; problem: string | null; lastSyncAt: string | null; validUntil: string | null;
  from: string | null; name: string; number: string | null; currency: string | null; balanceMinor: number | null; balanceAt: string | null; /** The last day whose payments are in the balance, and what the account had here on that day. */ balanceOn: string | null; hereMinor: number | null;
  /** Payments that need a decision. */ waiting: number;
}
/** A payment that could not be assigned with certainty. */
export interface Waiting {
  id: number; sourceId: string; accountId: string; account: string; accountCurrency: string; reason: "same" | "transfer" | "currency"; occurredOn: string; kind: "expense" | "income"; amountMinor: number; currency: string;
  payee: string | null; note: string | null; entryId: string | null; entryOn: string | null; entryPayee: string | null; entryAccount: string | null;
}
export const sourceKeys = [["sources"], ["accounts"], ["entries"], ["recent"], ["networth"], ["calendar"]];

export const useSources = (enabled = true) => useQuery({
  queryKey: ["sources"], queryFn: () => api.get<Source[]>("/api/sources"), enabled,
  refetchInterval: (q) => (q.state.data?.some((s) => s.accountId && !s.lastSyncAt && !s.problem && s.status === "active") ? 5_000 : 60_000),
});
const useAccounts = () => useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
const nameOf = (s: Source) => [s.name, s.number].filter(Boolean).join(", ");

/** How it is doing, and whether that needs the person. */
function stateOf(s: Source): { text: string; tone: "" | "green" | "amber" | "red" } {
  if (s.status === "expired") return { text: t("approval required"), tone: "red" };
  if (!s.accountId) return { text: t("not connected"), tone: "amber" };
  if (s.status === "error") return { text: t("error"), tone: "red" };
  if (s.waiting) return { text: t("{0} to review", s.waiting), tone: "amber" };
  if (s.problem === "away") return { text: t("waiting for your computer"), tone: "amber" };
  if (s.problem) return { text: t("retrying later"), tone: "amber" };
  if (!s.lastSyncAt) return { text: t("first import"), tone: "amber" };
  return { text: t("working"), tone: "green" };
}

/** On an account that gets its payments by themselves: what the bank says beside what is here. */
export function SourceLine({ account }: { account: Account }) {
  const list = useSources(account.source === "mine");
  const s = list.data?.find((x) => x.accountId === account.id);
  if (account.source === "other") return <span className="muted small">{t("Payments of this account are imported from the bank automatically.")}</span>;
  if (!s) return null;
  const state = stateOf(s);
  return (
    <div className="stack">
      <div className="row between"><span className="muted small">{tx("Connected to {0}", <Link to={`/p/${s.plugin}/main`}>{nameOf(s)}</Link>)}</span><span className={`chip ${state.tone}`}>{state.text}</span></div>
      <Difference account={account} source={s} />
    </div>
  );
}

function Difference({ account, source: s }: { account: Account; source: Source }) {
  const match = useAction(() => api.post(`/api/sources/${s.id}/match`), sourceKeys);
  if (s.balanceMinor === null || s.hereMinor === null || !s.balanceOn) return null;
  const off = s.hereMinor - s.balanceMinor;
  if (off === 0) return <span className="muted small">{t("The balance matches the bank ({0}).", date(s.balanceOn))}</span>;
  return (
    <>
      <span className="small">{t("Booked balance at the bank on {0}: {1}. Difference: {2}. The difference may result from payments that the bank has not booked yet.", date(s.balanceOn), money(s.balanceMinor, account.currency), money(Math.abs(off), account.currency))}</span>
      {account.role === "owner" && !s.waiting && <div className="row"><button type="button" className="small" disabled={match.isPending}
        onClick={() => window.confirm(t("Adjust the opening balance of {0} by {1} to match the bank? Entries are not changed.", account.name, money(-off, account.currency))) && match.mutate(undefined)}>{t("Match the bank balance")}</button></div>}
      <ErrorText error={match.error} />
    </>
  );
}

/** The part of a plugin's page that Talerino draws itself: which real account belongs to which one here. */
export function Sources({ plugin, selected, onBind, onApprove, onReview }: { plugin: string; selected: string; onBind: (id: string) => void; onApprove?: () => void; onReview: () => void }) {
  const sources = useSources();
  const accounts = useAccounts();
  const mine = sources.data?.filter((s) => s.plugin === plugin) ?? [];
  if (!mine.length) return <ErrorText error={sources.error} />;
  return (
    <Section title={t("Your accounts")}>
      {mine.some((s) => s.waiting > 0) && <div className="row between notice"><span>{t("{0} payments require your review before they are recorded.", mine.reduce((n, s) => n + s.waiting, 0))}</span><button type="button" className="small primary" onClick={onReview}>{t("Review")}</button></div>}
      <div className="cards wide-cards">{[...mine.filter((s) => !s.accountId), ...mine.filter((s) => s.accountId)].map((s) => (
        <SourceCard key={s.id} source={s} account={accounts.data?.find((a) => a.id === s.accountId)} selected={selected === s.id} onBind={() => onBind(s.id)} onApprove={onApprove} />
      ))}</div>
    </Section>
  );
}

const problems: Record<string, string> = {
  away: t("Your computer was switched off. The account is updated when the connection is restored."), busy: t("The bank permits only a few requests per day."), refused: t("The bank rejected the request."), unreachable: t("The bank was not reachable."),
  amounts: t("The bank sent an amount that cannot be recorded exactly, such as one with more than two decimal places. No payments were imported."), missing: t("The plugin was not running."), gone: t("The key is no longer accessible. Remove your data of this plugin and set it up again."),
};

function SourceCard({ source: s, account, selected, onBind, onApprove }: { source: Source; account?: Account; selected: boolean; onBind: () => void; onApprove?: () => void }) {
  const read = useAction(() => api.post(`/api/sources/${s.id}/read`), sourceKeys);
  const unbind = useAction(() => api.del(`/api/sources/${s.id}/account`), sourceKeys);
  const remove = useAction(() => api.del(`/api/sources/${s.id}`), sourceKeys);
  const state = stateOf(s);
  return (
    <div className={`card${selected ? " selected" : ""}`} role="group" aria-label={nameOf(s)}>
      <div className="row between"><h3>{account?.name ?? s.name}</h3><span className={`chip ${state.tone}`}>{state.text}</span></div>
      <span className="muted">{account ? nameOf(s) : [s.number, s.currency].filter(Boolean).join(" · ")}</span>
      <span className="muted small">{[s.lastSyncAt ? t("Read {0}", ago(s.lastSyncAt)) : "", s.validUntil ? t("Allowed until {0}", date(s.validUntil.slice(0, 10))) : "", s.from ? t("Payments from {0}", date(s.from)) : ""].filter(Boolean).join(" · ")}</span>
      {s.accountId && s.problem && problems[s.problem] && <span className="warn small">{problems[s.problem]}</span>}
      {account && <Difference account={account} source={s} />}
      <div className="row bottom">
        {s.status === "expired" ? onApprove && <button type="button" className="small primary" onClick={onApprove}>{t("Approve again")}</button>
          : !s.accountId ? <button type="button" className="small primary" onClick={onBind}>{t("Select account")}</button>
            : <button type="button" className="small" disabled={read.isPending} onClick={() => read.mutate(undefined)}>{read.isSuccess ? t("Requested") : t("Update now")}</button>}
        {s.accountId ? <button type="button" className="small" disabled={unbind.isPending} onClick={() => window.confirm(t("Stop importing payments from {0}? Existing entries are kept. You can connect the account again later.", nameOf(s))) && unbind.mutate(undefined)}>{t("Disconnect")}</button>
          : <button type="button" className="small danger" disabled={remove.isPending} onClick={() => window.confirm(t("Remove {0}? To restore it, you must approve access at the bank again.", nameOf(s))) && remove.mutate(undefined)}>{t("Remove")}</button>}
      </div>
      <ErrorText error={read.error ?? unbind.error ?? remove.error} />
    </div>
  );
}

export function BindSource({ id, onClose }: { id: string; onClose: () => void }) {
  const source = useSources().data?.find((s) => s.id === id);
  const accounts = useAccounts().data ?? [];
  const fits = accounts.filter((a) => a.kind === "real" && a.type !== "loan" && a.role !== "viewer" && !a.source && (!source?.currency || a.currency === source.currency));
  const [account, setAccount] = useState(fits.length === 1 ? fits[0].id : "");
  const [from, setFrom] = useState(`${thisMonth()}-01`);
  const [match, setMatch] = useState(true);
  const own = account === "new" || fits.find((a) => a.id === account)?.role === "owner";
  const bind = useAction(async () => {
    const accountId = account === "new" ? (await api.post<{ id: string }>("/api/accounts", { name: [source!.name, source!.number?.slice(-4)].filter(Boolean).join(" "), type: "checking", currency: source!.currency ?? "EUR", openingMinor: 0 })).id : account;
    await api.put(`/api/sources/${id}/account`, { accountId, from, matchBalance: match && own });
  }, sourceKeys);
  if (!source) return null;
  return (
    <PanelForm title={t("Connect {0}", source.name)} label={t("Select account")} submit={t("Connect")} onClose={onClose} pending={bind.isPending} error={bind.error} onSubmit={() => bind.mutate(undefined, { onSuccess: onClose })}>
      <p className="muted">{nameOf(source)}</p>
      <div className="fields">
        <Field label={t("Account in {app}")} wide><Choose value={account} onChange={(e) => setAccount(e.target.value)} required>
          <option value="">{t("Select")}</option><option value="new">{t("Create a new account")}</option>{fits.map((a) => <option key={a.id} value={a.id}>{a.name}</option>)}
        </Choose></Field>
        <Field label={t("Import payments from")} wide><input type="date" value={from} max={today()} onChange={(e) => setFrom(e.target.value)} required /></Field>
      </div>
      {own && <label className="check"><input type="checkbox" checked={match} onChange={(e) => setMatch(e.target.checked)} /> {t("Adjust the opening balance after the first import so that both balances match")}</label>}
      <p className="muted small">{t("If another person has connected the same bank account, connect it only once in accounts that you both see. Otherwise its payments are counted twice.")}</p>
      <p className="muted small">{t("Payments you have already recorded are matched by date and amount and are not recorded twice. Everyone with access to the account can view the payments.")}</p>
    </PanelForm>
  );
}

/** Payments the bank reported that may already be recorded, or that are in another currency. Nothing is recorded until the person decides. */
export function ReviewPayments({ onClose }: { onClose: () => void }) {
  const list = useQuery({ queryKey: ["sources", "lines"], queryFn: () => api.get<Waiting[]>("/api/sources/lines") });
  return (
    <PanelCard title={t("Payments to review")} label={t("Payments to review")} onClose={onClose}>
      <p className="muted small">{t("These payments could not be assigned with certainty. They are not included in your balance until you decide.")}</p>
      <ErrorText error={list.error} />
      {list.isLoading ? <Loading /> : list.data?.length ? <ul className="caldates review">{list.data.map((w) => <Decision key={w.id} line={w} />)}</ul> : !list.error && <p className="pos" role="status">{t("All payments have been reviewed.")}</p>}
    </PanelCard>
  );
}

function Decision({ line: w }: { line: Waiting }) {
  const [amount, setAmount] = useState("");
  const [wrong, setWrong] = useState("");
  const decide = useAction((b: object) => api.post(`/api/sources/lines/${w.id}`, b), [...sourceKeys, ["cost-centres"]]);
  const name = w.payee ?? w.note ?? t("Without a name");
  const entry = w.entryId && [w.entryPayee, date(w.entryOn!), w.entryAccount !== w.account && w.entryAccount].filter(Boolean).join(", ");
  const record = () => {
    if (w.reason !== "currency") return decide.mutate({ action: "new" });
    const minor = parseMoney(amount);
    if (!minor || minor <= 0) return setWrong(amountProblem(amount));
    setWrong("");
    decide.mutate({ action: "new", amountMinor: minor });
  };
  const busy = decide.isPending || decide.isSuccess;
  return (
    <li className="stack" aria-label={name}>
      <div className="row between"><b>{name}</b><b className={`num${w.kind === "income" ? " pos" : ""}`}>{money(w.kind === "income" ? w.amountMinor : -w.amountMinor, w.currency)}</b></div>
      <span className="muted small">{[date(w.occurredOn), w.account, w.payee && w.note].filter(Boolean).join(" · ")}</span>
      {w.reason === "currency" ? <Field label={t("Amount in {0}", w.accountCurrency)}><input inputMode="decimal" placeholder="0,00" value={amount} onChange={(e) => setAmount(e.target.value)} /></Field>
        : entry && <span className="small">{w.reason === "same" ? t("Possibly already recorded: {0}", entry) : t("Possibly a transfer between your accounts: {0}", entry)}</span>}
      <div className="row">
        {w.entryId && w.reason === "same" && <button type="button" className="small primary" disabled={busy} onClick={() => decide.mutate({ action: "same", entryId: w.entryId })}>{t("Same payment")}</button>}
        {w.entryId && w.reason === "transfer" && <button type="button" className="small primary" disabled={busy} onClick={() => decide.mutate({ action: "transfer", entryId: w.entryId })}>{t("Transfer")}</button>}
        <button type="button" className={`small${w.entryId ? "" : " primary"}`} disabled={busy} onClick={record}>{t("Record as new")}</button>
        <button type="button" className="small" disabled={busy} onClick={() => decide.mutate({ action: "leave" })}>{t("Do not record")}</button>
      </div>
      {wrong && <p className="error" role="alert">{wrong}</p>}
      <ErrorText error={decide.error} />
    </li>
  );
}
