import { useQuery } from "@tanstack/react-query";
import type { ReactNode } from "react";
import { Link } from "react-router";
import { api, type Account, type Community, type Item, type Planned } from "./api";
import { addDays, money, today } from "./format";
import { Icon } from "./icons";
import { dueUntil, sumDue } from "./planned";

/** One tile per community with what matters at a glance; the whole tile opens it. */
export function CommunityCards({ communities, children }: { communities: Community[]; children?: ReactNode }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const planned = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  const soon = addDays(today(), 30);
  return (
    <div className="cards tiles">
      {communities.map((c) => {
        const its = (accounts.data ?? []).filter((a) => a.communityId === c.id);
        const balance = its.reduce<Record<string, number>>((t, a) => ({ ...t, [a.currency]: (t[a.currency] ?? 0) + a.balanceMinor }), {});
        const people = c.members.map((m) => m.name || m.email);
        const rows: [string, string][] = [
          ["Balance", Object.entries(balance).map(([cur, m]) => money(m, cur)).join(" + ") || "—"],
          ["Accounts", accounts.data ? String(its.length) : "…"],
          ["Due in 30 days", planned.data ? sumDue(dueUntil(planned.data.filter((p) => p.communityId === c.id), soon)) : "…"],
          ["Assets", items.data ? String(items.data.filter((i) => i.communityId === c.id).length) : "…"],
        ];
        return (
          <Link key={c.id} to={`/communities/${c.id}`} className="card" aria-label={`Open ${c.name}`}>
            <span className="head"><b><Icon name="communities" />{c.name}</b><span className="chip green">{c.myRole}</span></span>
            <span className="muted small">{people.length === 1 ? "1 member" : `${people.length} members`}: {people.slice(0, 3).join(", ")}{people.length > 3 ? ` and ${people.length - 3} more` : ""}</span>
            <span className="facts">{rows.map(([k, v]) => <span key={k}><span className="muted">{k}</span><b className="num">{v}</b></span>)}</span>
          </Link>
        );
      })}
      {children}
    </div>
  );
}
