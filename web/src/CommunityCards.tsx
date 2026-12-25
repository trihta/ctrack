import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, type Account, type Community, type Item, type Planned } from "./api";
import { money } from "./format";
import { Icon } from "./icons";
import { dueUntil, in30Days, sumDue } from "./planned";
import { t } from "./t";
import { word } from "./words";

/** One tile per community with what matters at a glance; the whole tile opens it. */
export function CommunityCards({ communities }: { communities: Community[] }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const planned = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  const soon = in30Days();
  return (
    <div className="cards tiles">
      {communities.map((c) => {
        const its = (accounts.data ?? []).filter((a) => a.communityId === c.id);
        const balance = its.reduce<Record<string, number>>((t, a) => ({ ...t, [a.currency]: (t[a.currency] ?? 0) + a.balanceMinor }), {});
        const people = c.members.map((m) => m.name || m.email);
        const rows: [string, string][] = [
          [t("Balance"), Object.entries(balance).map(([cur, m]) => money(m, cur)).join(" + ") || "—"],
          [t("Accounts"), accounts.data ? String(its.length) : "…"],
          [t("Due in 30 days"), planned.data ? sumDue(dueUntil(planned.data.filter((p) => p.communityId === c.id), soon)) : "…"],
          [t("Assets"), items.data ? String(items.data.filter((i) => i.communityId === c.id).length) : "…"],
        ];
        return (
          <Link key={c.id} to={`/communities/${c.id}`} className="card" aria-label={t("Open {0}", c.name)}>
            <span className="head"><b><Icon name="communities" />{c.name}</b><span className="chip green">{word(c.myRole)}</span></span>
            <span className="muted small">{people.length === 1 ? t("1 member") : t("{0} members", people.length)}: {people.slice(0, 3).join(", ")}{people.length > 3 ? t(" and {0} more", people.length - 3) : ""}</span>
            <span className="facts">{rows.map(([k, v]) => <span key={k}><span className="muted">{k}</span><b className="num">{v}</b></span>)}</span>
          </Link>
        );
      })}
    </div>
  );
}
