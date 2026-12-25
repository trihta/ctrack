import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Account } from "./api";
import { ago, date, money, thisMonth, today } from "./format";
import { PanelForm } from "./panel";
import { ErrorText, Field, Section, useAction } from "./ui";
import { t, tx } from "./t";

/** A real account that a plugin can read, and the account here that it is bound to. The same for every plugin that enters payments. */
export interface Source {
  id: string; plugin: string; accountId: string | null; status: "pending" | "active" | "expired" | "error" | "revoked"; problem: string | null; lastSyncAt: string | null; validUntil: string | null;
  from: string | null; name: string; number: string | null; currency: string | null; balanceMinor: number | null; balanceAt: string | null;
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
  if (s.status === "expired") return { text: t("approve again"), tone: "red" };
  if (!s.accountId) return { text: t("not bound yet"), tone: "amber" };
  if (s.status === "error") return { text: t("not working"), tone: "red" };
  if (s.problem === "away") return { text: t("waits for your computer"), tone: "amber" };
  if (s.problem) return { text: t("tries again later"), tone: "amber" };
  if (!s.lastSyncAt) return { text: t("reading for the first time"), tone: "amber" };
  return { text: t("working"), tone: "green" };
}

/** On an account that gets its payments by themselves: what the bank says beside what is here. */
export function SourceLine({ account }: { account: Account }) {
  const list = useSources(account.source === "mine");
  const s = list.data?.find((x) => x.accountId === account.id);
  if (account.source === "other") return <span className="muted small">{t("Its payments come from the bank by themselves.")}</span>;
  if (!s) return null;
  const state = stateOf(s);
  return (
    <div className="stack">
      <div className="row between"><span className="muted small">{tx("Bound to {0}", <Link to={`/p/${s.plugin}/main`}>{nameOf(s)}</Link>)}</span><span className={`chip ${state.tone}`}>{state.text}</span></div>
      <Difference account={account} source={s} />
    </div>
  );
}

function Difference({ account, source: s }: { account: Account; source: Source }) {
  const match = useAction(() => api.post(`/api/sources/${s.id}/match`), sourceKeys);
  if (s.balanceMinor === null || !s.balanceAt) return null;
  const off = account.balanceMinor - s.balanceMinor;
  if (off === 0) return <span className="muted small">{t("The bank has the same balance ({0}).", ago(s.balanceAt))}</span>;
  return (
    <>
      <span className="small">{t("The bank says {0} ({1}), which is {2} away from here. Payments the bank hasn't booked yet can explain it.", money(s.balanceMinor, account.currency), ago(s.balanceAt), money(Math.abs(off), account.currency))}</span>
      {account.role === "owner" && <div className="row"><button type="button" className="small" disabled={match.isPending}
        onClick={() => window.confirm(t("Take the bank's balance? The opening balance of {0} changes by {1}; no entry does.", account.name, money(-off, account.currency))) && match.mutate(undefined)}>{t("Take the bank's balance")}</button></div>}
      <ErrorText error={match.error} />
    </>
  );
}

/** The part of a plugin's page that cTrack draws itself: which real account belongs to which one here. */
export function Sources({ plugin, selected, onBind, onApprove }: { plugin: string; selected: string; onBind: (id: string) => void; onApprove?: () => void }) {
  const sources = useSources();
  const accounts = useAccounts();
  const mine = sources.data?.filter((s) => s.plugin === plugin) ?? [];
  if (!mine.length) return <ErrorText error={sources.error} />;
  return (
    <Section title={t("Your accounts")}>
      <div className="cards wide-cards">{[...mine.filter((s) => !s.accountId), ...mine.filter((s) => s.accountId)].map((s) => (
        <SourceCard key={s.id} source={s} account={accounts.data?.find((a) => a.id === s.accountId)} selected={selected === s.id} onBind={() => onBind(s.id)} onApprove={onApprove} />
      ))}</div>
    </Section>
  );
}

const problems: Record<string, string> = {
  away: t("Your computer was off. It is read when it is back."), busy: t("The bank allows only a few requests a day."), refused: t("The bank refused the request."), unreachable: t("The bank couldn't be reached."),
  missing: t("The plugin wasn't running."), gone: t("The key can't be opened any more. Remove your data of this plugin and set it up again."),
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
          : !s.accountId ? <button type="button" className="small primary" onClick={onBind}>{t("Choose the account here")}</button>
            : <button type="button" className="small" disabled={read.isPending} onClick={() => read.mutate(undefined)}>{read.isSuccess ? t("In a moment…") : t("Read now")}</button>}
        {s.accountId ? <button type="button" className="small" disabled={unbind.isPending} onClick={() => window.confirm(t("Stop entering payments from {0}? The entries stay, and you can bind it again.", nameOf(s))) && unbind.mutate(undefined)}>{t("Unbind")}</button>
          : <button type="button" className="small danger" disabled={remove.isPending} onClick={() => window.confirm(t("Remove {0}? To have it back you approve it at the bank once more.", nameOf(s))) && remove.mutate(undefined)}>{t("Remove")}</button>}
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
    <PanelForm title={t("Bind {0}", source.name)} label={t("Choose the account here")} submit={t("Bind")} onClose={onClose} pending={bind.isPending} error={bind.error} onSubmit={() => bind.mutate(undefined, { onSuccess: onClose })}>
      <p className="muted">{nameOf(source)}</p>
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
