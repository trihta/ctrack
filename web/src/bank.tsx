import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, type Account } from "./api";
import { ago, date, money } from "./format";
import { ErrorText, useAction } from "./ui";
import { t, tx } from "./t";

/** A real account at the bank and the account here that it is bound to. */
export interface Bound {
  id: string; accountId: string | null; status: "pending" | "active" | "expired" | "error" | "revoked"; problem: string | null; lastSyncAt: string | null; nextSyncAt: string | null; validUntil: string | null;
  from: string | null; ref: string; bank: string; number: string; balanceMinor: number | null; balanceAt: string | null;
}
export const bankKeys = [["bank"], ["bank-bound"], ["accounts"], ["entries"], ["recent"], ["networth"], ["calendar"]];

/** How a connection is doing, and whether that needs the person. */
export function bankState(b: Bound): { text: string; tone: "green" | "amber" | "red" } {
  if (b.status === "expired") return { text: t("approve again"), tone: "red" };
  if (b.status === "error" || !b.accountId) return { text: t("not working"), tone: "red" };
  if (b.problem === "away") return { text: t("waits for your computer"), tone: "amber" };
  if (b.problem) return { text: t("tries again later"), tone: "amber" };
  if (!b.lastSyncAt) return { text: t("reading for the first time"), tone: "amber" };
  return { text: t("working"), tone: "green" };
}

/** On an account that gets its payments from a bank: what the bank says beside what is here. */
export function BankLine({ account }: { account: Account }) {
  const list = useQuery({ queryKey: ["bank-bound"], queryFn: () => api.get<Bound[]>("/api/bank/bindings"), enabled: account.bank === "mine" });
  const b = list.data?.find((x) => x.accountId === account.id);
  if (account.bank === "other") return <span className="muted small">{t("Its payments come from the bank by themselves.")}</span>;
  if (!b) return null;
  const state = bankState(b);
  return (
    <div className="stack">
      <div className="row between"><span className="muted small">{tx("Bound to {0}", <Link to="/settings/bank">{[b.bank, b.number].filter(Boolean).join(", ")}</Link>)}</span><span className={`chip ${state.tone}`}>{state.text}</span></div>
      {b.balanceMinor !== null && b.balanceAt && <Difference account={account} bound={b} />}
    </div>
  );
}

export function Difference({ account, bound }: { account: Account; bound: Bound }) {
  const match = useAction(() => api.post(`/api/bank/bindings/${bound.id}/match`), bankKeys);
  const off = account.balanceMinor - bound.balanceMinor!;
  if (off === 0) return <span className="muted small">{t("The bank has the same balance ({0}).", ago(bound.balanceAt))}</span>;
  return (
    <>
      <span className="small">{t("The bank says {0} ({1}), which is {2} away from here. Payments the bank hasn't booked yet can explain it.", money(bound.balanceMinor, account.currency), ago(bound.balanceAt), money(Math.abs(off), account.currency))}</span>
      {account.role === "owner" && <div className="row"><button type="button" className="small" disabled={match.isPending}
        onClick={() => window.confirm(t("Take the bank's balance? The opening balance of {0} changes by {1}; no entry does.", account.name, money(-off, account.currency))) && match.mutate(undefined)}>{t("Take the bank's balance")}</button></div>}
      <ErrorText error={match.error} />
    </>
  );
}

export const untilText = (b: Bound) => (b.validUntil ? t("Allowed until {0}", date(b.validUntil.slice(0, 10))) : "");
