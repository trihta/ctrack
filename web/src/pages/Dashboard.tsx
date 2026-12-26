import { standing, useDocuments } from "../documents";
import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, type Account, type Backup, type Batch, type CashflowMonth, type Networth, type Planned, type RecentEntry, type ShoppingItem } from "../api";
import { CommunityCards } from "../CommunityCards";
import { PageHead } from "../panel";
import { addDays, date, money, monthName, shiftMonth, thisMonth, today } from "../format";
import { dueUntil, in30Days, sumDue, sumOwn } from "../planned";
import { Empty, Loading, Money, Section, useCommunities, VisibilityChip, useDefaults } from "../ui";
import { t, tx } from "../t";
import { word } from "../words";

/** Backups fail in silence on a computer nobody looks at, so the first page says it. */
function BackupNotice() {
  const backups = useQuery({ queryKey: ["backups"], queryFn: () => api.get<Backup[]>("/api/backups") });
  const bad = backups.data?.filter((b) => !b.revokedAt && !b.paused && (b.late || b.runs[0]?.error || b.missingFiles > 0)) ?? [];
  return bad.length === 0 ? null : (
    <p className="card neg" role="status">
      {bad.map((b) => b.name).join(", ")}: {bad.some((b) => b.late) ? t("the latest backup is outdated") : bad.some((b) => b.runs[0]?.error) ? t("the last backup failed") : t("the latest backup is missing some documents")}. <Link to="/settings/backups">{t("Show")}</Link>
    </p>
  );
}

export function Dashboard() {
  const worth = useQuery({ queryKey: ["networth"], queryFn: () => api.get<Networth>("/api/networth") });
  const flow = useQuery({ queryKey: ["cashflow"], queryFn: () => api.get<CashflowMonth[]>("/api/reports/cashflow?months=6") });
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const recent = useQuery({ queryKey: ["recent"], queryFn: () => api.get<RecentEntry[]>("/api/entries/recent?limit=8") });
  const expiring = useQuery({ queryKey: ["expiring"], queryFn: () => api.get<Batch[]>("/api/stock/expiring?days=3") });
  const shopping = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });
  const plans = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });

  const own = useDefaults().defaultCurrency;

  const month = flow.data?.at(-1);
  const due = plans.data && dueUntil(plans.data, addDays(`${shiftMonth(thisMonth(), 1)}-01`, -1));
  const rest = due && sumOwn(due.filter((d) => !d.plan.toAccountId), own);
  // Paying off a loan is no expense: it moves money, and the debt gets smaller.
  const loans = due?.some((d) => d.plan.toAccountId) ? sumOwn(due.filter((d) => d.plan.toAccountId), own) : null;
  const both = [rest, loans].filter((x) => !!x);
  const names = (of: "converted" | "old" | "leftOut") => [...new Set(both.flatMap((x) => x[of]))].join(", ");
  const unpriced = both.reduce((t, x) => t + x.unpriced, 0);
  const rate = month && month.incomeMinor > 0 ? Math.round(((month.incomeMinor - month.expenseMinor) / month.incomeMinor) * 100) : null;
  // A month in which more came back than was spent goes below the line.
  const amounts = (flow.data ?? []).flatMap((m) => [m.incomeMinor, m.expenseMinor]);
  const [max, min] = [Math.max(1, ...amounts), Math.min(0, ...amounts)];

  return (
    <main className="page">
      <PageHead title={t("Overview")} />
      <BackupNotice />
      <DocumentNotice />
      <div className="stats">
        <Stat label={t("Total assets, net of debts")} value={worth.data ? money(worth.data.netWorthMinor, worth.data.currency) : "…"} />
        <Stat label={t("Of which property and possessions")} value={worth.data ? money(worth.data.assetsMinor, worth.data.currency) : "…"} />
        <Stat label={t("Available liquid assets")} value={worth.data ? money(worth.data.liquidMinor, worth.data.currency) : "…"} />
        <Stat label={t("Income (this month)")} value={money(month?.incomeMinor ?? 0)} good />
        <Stat label={t("Actual expenses (this month)")} value={money(month?.expenseMinor ?? 0)} />
        <Stat label={t("Planned expenses (rest of month)")} value={rest ? money(rest.minor) : "…"} />
        {loans && <Stat label={t("Loan payments (rest of month)")} value={money(loans.minor)} />}
        <Stat label={t("Savings rate")} value={rate === null ? "—" : `${rate} %`} />
      </div>
      {worth.data && worth.data.others.length > 0 && (
        <p className="muted small">{tx("Not included because no exchange rate is available: {0}.", worth.data.others.map((o) => (o.netWorthMinor ? money(o.netWorthMinor, o.currency) : t("{0} and an equal debt", money(o.assetsMinor || o.liquidMinor, o.currency)))).join(", "))}</p>
      )}
      {names("converted") && <p className="muted small">{tx("Planned payments in {0} are converted at the latest rate.", names("converted"))}</p>}
      {names("old") && <p className="muted small">{tx("{0} is converted at an older rate because no newer rate has been published.", names("old"))}</p>}
      {(unpriced > 0 || names("leftOut")) && (
        <p className="muted small">{tx("Not in the planned payments: {0}.", [unpriced > 0 && t("{0} without an amount", unpriced), names("leftOut") && t("amounts in {0}, for which no exchange rate is available", names("leftOut"))].filter(Boolean).join(", "))}</p>
      )}
      {worth.data && worth.data.converted.length > 0 && (
        <p className="muted small">
          {tx("Converted at reference rates: {0}.", worth.data.converted.map((o) => t("{0} (rate of {1}{2})", money(o.netWorthMinor, o.currency), date(o.rateOn), o.old ? t(", no newer rate available") : "")).join(", "))}
        </p>
      )}
      <ComingUp />
      <MyCommunities />
        <div className="grid">
          <Section title={t("Cash flow")}>
            {flow.isLoading ? <Loading /> : (
              <>
                <div className="bars" aria-hidden="true">
                  {flow.data?.map((m) => (
                    <div className="m" key={m.month}>
                      <div className="pair">
                        <Bar minor={m.incomeMinor} max={max} min={min} color="var(--green)" title={t("Income {0}", money(m.incomeMinor))} />
                        <Bar minor={m.expenseMinor} max={max} min={min} color="var(--ink)" title={t("Spending {0}", money(m.expenseMinor))} />
                      </div>
                      <span className="muted small">{monthName(m.month)}</span>
                    </div>
                  ))}
                </div>
                <table className="unseen">
                  <caption>{t("Income and spending for the last six months")}</caption>
                  <thead><tr><th>{t("Month")}</th><th>{t("Income")}</th><th>{t("Spending")}</th></tr></thead>
                  <tbody>{flow.data?.map((m) => <tr key={m.month}><th scope="row">{monthName(m.month)}</th><td>{money(m.incomeMinor)}</td><td>{money(m.expenseMinor)}</td></tr>)}</tbody>
                </table>
                <div className="legend"><span><i style={{ background: "var(--green)" }} />{t("Income")}</span><span><i style={{ background: "var(--ink)" }} />{t("Spending")}</span></div>
                {flow.data?.some((m) => m.leftOut.length > 0) && <p className="muted small">{tx("Excluding {0}: no exchange rate is available.", [...new Set(flow.data.flatMap((m) => m.leftOut))].join(", "))}</p>}
                {flow.data?.some((m) => m.oldRates.length > 0) && <p className="muted small">{tx("{0} is converted at an older rate because no newer rate has been published.", [...new Set(flow.data.flatMap((m) => m.oldRates))].join(", "))}</p>}
              </>
            )}
          </Section>
          <Section title={t("Accounts")} actions={<Link to="/accounts">{t("Manage")}</Link>}>
            {accounts.isLoading ? <Loading /> : accounts.data?.length ? (
              <div className="list">
                {accounts.data.map((a) => (
                  <Link className="plainlink" key={a.id} to={`/ledger?account=${a.id}`}>
                    <span><b>{a.name}</b><br /><span className="muted">{word(a.type)}{a.role !== "owner" ? ` · ${word(a.role)}` : ""}{a.communityId ? t(" · shared") : ""}</span></span>
                    <span className="num"><Money minor={a.balanceMinor} currency={a.currency} /></span>
                  </Link>
                ))}
              </div>
            ) : <Empty>{tx("No accounts yet. {0}.", <Link to="/accounts">{t("Create your first account")}</Link>)}</Empty>}
          </Section>
        </div>
        <div className="grid">
          <Section title={t("Recent")} actions={<Link to="/ledger">{t("Ledger")}</Link>}>
            {recent.data?.length ? (
              <div className="list">
                {recent.data.map((e) => (
                  <div key={e.id}>
                    <span>
                      <b>{e.hasDetails ? e.payee || e.category || (e.kind === "transfer" ? t("Transfer") : t("Entry")) : <i className="muted">{t("Private entry")}</i>}</b><br />
                      <span className="muted">{date(e.occurredOn)}{e.occurredOn > today() && t(" (dated ahead)")} · {e.accountName}{e.hasDetails ? "" : ` · ${e.createdByName}`} </span>
                      {e.visibility !== "account" && <VisibilityChip v={e.visibility} />}
                    </span>
                    <span className="num"><Money minor={e.amountMinor} currency={e.currency} signed kind={e.kind} /></span>
                  </div>
                ))}
              </div>
            ) : <Empty>{t("No entries yet.")}</Empty>}
          </Section>
          <Section title={t("Inventory")}>
            <div className="list">
              <Link className="plainlink" to="/consumables">
                <span><b>{t("Expiring soon")}</b><br /><span className="muted">{t("expires within 3 days")}</span></span>
                <span className={expiring.data?.length ? "chip red" : "chip"}>{expiring.data?.length ?? 0}</span>
              </Link>
              <Link className="plainlink" to="/shopping">
                <span><b>{t("Purchase lists")}</b><br /><span className="muted">{tx("{0} running low", shopping.data?.filter((s) => !s.done && s.source === "low_stock").length ?? 0)}</span></span>
                <span className="chip green">{shopping.data?.filter((s) => !s.done).length ?? 0}</span>
              </Link>
              <Link className="plainlink" to="/receipts">
                <span><b>{t("Scan a receipt")}</b><br /><span className="muted">{t("adds the expense, items and stock")}</span></span>
                <span aria-hidden>›</span>
              </Link>
            </div>
          </Section>
        </div>
    </main>
  );
}

/** One bar, up from the zero line or down. */
function Bar({ minor, max, min, color, title }: { minor: number; max: number; min: number; color: string; title: string }) {
  const part = (x: number) => `${(x / (max - min)) * 100}%`;
  return <span className="slot" title={title}><i className={minor < 0 ? "below" : undefined} style={{ height: part(Math.abs(minor)), bottom: part(minor < 0 ? -min + minor : -min), background: color }} />{min < 0 && <u style={{ bottom: part(-min) }} />}</span>;
}

/** The next payments, overdue ones first. */
function ComingUp() {
  const plans = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const due = dueUntil(plans.data ?? [], in30Days());
  if (!due.length) return null;
  return (
    <Section title={t("Coming up")} actions={<Link to="/planned">{t("All planned")}</Link>}>
      <div className="scroll">
        <table>
          <tbody>
            {due.slice(0, 5).map(({ plan, on, minor }) => (
              <tr key={plan.id + on}><td className="nowrap">{date(on)}{on < today() && <span className="neg small">{" "}{t("late")}</span>}</td><td><b>{plan.name}</b></td><td className="num">{money(minor, plan.currency)}</td></tr>
            ))}
          </tbody>
          <tfoot><tr><th scope="row" colSpan={2}>{tx("Due in 30 days{0}", due.length > 5 ? t(", {0} payments", due.length) : "")}</th><td className="num">{sumDue(due)}</td></tr></tfoot>
        </table>
      </div>
    </Section>
  );
}

function MyCommunities() {
  const { data } = useCommunities();
  if (!data?.length) return null;
  return <Section title={t("My communities")} actions={<Link to="/communities">{t("Manage")}</Link>}><CommunityCards communities={data} /></Section>;
}

function Stat({ label, value, good }: { label: string; value: string; good?: boolean }) {
  return <div><span>{label}</span><b className={good ? "pos" : undefined}>{value}</b></div>;
}

/** Contracts, insurance and warranties that end soon, or whose notice is due. */
function DocumentNotice() {
  const { data } = useDocuments();
  const soon = addDays(today(), 30);
  const due = (data ?? []).filter((d) => d.validUntil && d.validUntil >= today() && (d.actBy ?? d.validUntil) <= soon);
  if (due.length === 0) return null;
  return (
    <p className="card" role="status"><span>
      {due.length === 1 ? <>{t(standing(due[0]) ? "Notice for {0} is due now. Valid until {1}." : due[0].noticeDays ? "Notice for {0} is due soon. Valid until {1}." : "{0} expires soon. Valid until {1}.", due[0].title, date(due[0].validUntil))}{" "}</> : t("{0} documents end or need notice within 30 days. ", due.length)}
      <Link to="/documents/expiring">{due.length === 1 ? t("Show") : t("Show")}</Link>
    </span></p>
  );
}
