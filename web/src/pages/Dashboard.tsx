import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, type Account, type Batch, type CashflowMonth, type Networth, type RecentEntry, type ShoppingItem } from "../api";
import { date, money, monthName } from "../format";
import { Empty, Loading, Money, Section, VisibilityChip } from "../ui";

export function Dashboard() {
  const worth = useQuery({ queryKey: ["networth"], queryFn: () => api.get<Networth>("/api/networth") });
  const flow = useQuery({ queryKey: ["cashflow"], queryFn: () => api.get<CashflowMonth[]>("/api/reports/cashflow?months=6") });
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const recent = useQuery({ queryKey: ["recent"], queryFn: () => api.get<RecentEntry[]>("/api/entries/recent?limit=8") });
  const expiring = useQuery({ queryKey: ["expiring"], queryFn: () => api.get<Batch[]>("/api/stock/expiring?days=3") });
  const shopping = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });

  const month = flow.data?.at(-1);
  const rate = month && month.incomeMinor > 0 ? Math.round(((month.incomeMinor - month.expenseMinor) / month.incomeMinor) * 100) : null;
  const max = Math.max(1, ...(flow.data ?? []).flatMap((m) => [m.incomeMinor, m.expenseMinor]));

  return (
    <>
      <div className="band">
        <div className="in">
          <div>
            <small>Net worth · what you can see</small>
            <div className="big">{worth.data ? money(worth.data.netWorthMinor) : "…"}</div>
            {worth.data && worth.data.assetsMinor > 0 && <small>including {money(worth.data.assetsMinor)} in assets</small>}
          </div>
          <div className="kpis">
            <div><small>In this month</small><div className="num">{money(month?.incomeMinor ?? 0)}</div></div>
            <div><small>Out this month</small><div className="num">{money(month?.expenseMinor ?? 0)}</div></div>
            <div><small>Savings rate</small><div className="num">{rate === null ? "—" : `${rate}%`}</div></div>
          </div>
        </div>
      </div>
      <main className="page">
        <div className="grid">
          <Section title="Cash flow">
            {flow.isLoading ? <Loading /> : (
              <>
                <div className="bars" role="img" aria-label="Income and spending for the last six months">
                  {flow.data?.map((m) => (
                    <div className="m" key={m.month}>
                      <div className="pair">
                        <i style={{ height: `${(m.incomeMinor / max) * 100}%`, background: "var(--green)" }} title={`Income ${money(m.incomeMinor)}`} />
                        <i style={{ height: `${(m.expenseMinor / max) * 100}%`, background: "var(--ink)" }} title={`Spending ${money(m.expenseMinor)}`} />
                      </div>
                      <span className="muted small">{monthName(m.month)}</span>
                    </div>
                  ))}
                </div>
                <div className="legend"><span><i style={{ background: "var(--green)" }} />Income</span><span><i style={{ background: "var(--ink)" }} />Spending</span></div>
              </>
            )}
          </Section>
          <Section title="Accounts" actions={<Link to="/accounts">Manage</Link>}>
            {accounts.isLoading ? <Loading /> : accounts.data?.length ? (
              <div className="list">
                {accounts.data.map((a) => (
                  <Link key={a.id} to={`/ledger?account=${a.id}`} style={{ color: "inherit", textDecoration: "none" }}>
                    <span><b>{a.name}</b><br /><span className="muted">{a.type}{a.role !== "owner" ? ` · ${a.role}` : ""}{a.communityId ? " · shared" : ""}</span></span>
                    <span className="num"><Money minor={a.balanceMinor} currency={a.currency} /></span>
                  </Link>
                ))}
              </div>
            ) : <Empty>No accounts yet. <Link to="/accounts">Create your first account</Link>.</Empty>}
          </Section>
        </div>
        <div className="grid">
          <Section title="Recent" actions={<Link to="/ledger">Ledger</Link>}>
            {recent.data?.length ? (
              <div className="list">
                {recent.data.map((e) => (
                  <div key={e.id}>
                    <span>
                      <b>{e.hasDetails ? e.payee || e.category || (e.kind === "transfer" ? "Transfer" : "Entry") : <i className="muted">Private entry</i>}</b><br />
                      <span className="muted">{date(e.occurredOn)} · {e.accountName}{e.hasDetails ? "" : ` · ${e.createdByName}`} </span>
                      {e.visibility !== "account" && <VisibilityChip v={e.visibility} />}
                    </span>
                    <span className="num"><Money minor={e.amountMinor} currency={e.currency} signed kind={e.kind} /></span>
                  </div>
                ))}
              </div>
            ) : <Empty>Nothing recorded yet.</Empty>}
          </Section>
          <Section title="Home">
            <div className="list">
              <Link to="/pantry" style={{ color: "inherit", textDecoration: "none" }}>
                <span><b>Use soon</b><br /><span className="muted">expires within 3 days</span></span>
                <span className={expiring.data?.length ? "chip red" : "chip"}>{expiring.data?.length ?? 0}</span>
              </Link>
              <Link to="/shopping" style={{ color: "inherit", textDecoration: "none" }}>
                <span><b>Shopping list</b><br /><span className="muted">{shopping.data?.filter((s) => s.source === "low_stock").length ?? 0} running low</span></span>
                <span className="chip green">{shopping.data?.length ?? 0}</span>
              </Link>
              <Link to="/receipts" style={{ color: "inherit", textDecoration: "none" }}>
                <span><b>Scan a receipt</b><br /><span className="muted">adds the expense, items and stock</span></span>
                <span aria-hidden>›</span>
              </Link>
            </div>
          </Section>
        </div>
      </main>
    </>
  );
}
