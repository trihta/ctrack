import { Choose } from "../Choose";
import { useCostCentres } from "../costs";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { api, type Account, type Category, type Community, type Doc, type Forecast, type Home, type Item, type Location, type Me, type Payee, type Planned, type Product, type Project, type ShoppingList } from "../api";
import { date } from "../format";
import { NewButton, PageHead, PanelCard, PanelForm, PanelHead, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Money, Section, useAction, useCommunities } from "../ui";
import { t, tx } from "../t";
import { word } from "../words";

/** Everything that changes when a community's people or possessions do. */
const everything = [["communities"], ["accounts"], ["items"], ["products"], ["shopping"], ["projects"], ["documents"], ["forecasts"], ["planned"], ["categories"], ["payees"], ["locations"], ["location-types"], ["entries"], ["networth"]];

export function CommunityPage() {
  const { id } = useParams();
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });
  const communities = useCommunities();
  const community = communities.data?.find((c) => c.id === id);
  const [open, setOpen] = useState<"invite" | "pass" | "delete" | null>(null);
  const close = () => setOpen(null);

  if (communities.isLoading) return <main className="page"><Loading /></main>;
  if (!community) return <main className="page"><h1>{t("Community not found")}</h1><p><Link to="/communities">{t("All communities")}</Link></p></main>;
  return (
    <main className="page">
      <p className="small"><Link to="/communities">{t("Communities")}</Link></p>
      <PageHead title={<>{community.name} <span className="chip green">{tx("you: {0}", word(community.myRole))}</span></>}>
        {(community.myRole === "owner" || community.myRole === "admin") && <NewButton onClick={() => setOpen("invite")}>{t("Invite a member")}</NewButton>}
      </PageHead>
      <Split id={`${community.id}:${open}`} onClose={close} panel={
        open === "invite" ? <Invite community={community} onClose={close} />
          : open === "pass" ? <PassOn community={community} meId={me.data?.id} onClose={close} />
          : open === "delete" && <DeleteCommunity community={community} onClose={close} />
      }>
        <div className="grid">
          <Finances community={community} />
          <Things community={community} />
          <People key={community.id} community={community} meId={me.data?.id} />
          <Leaving community={community} meId={me.data?.id} onOpen={setOpen} />
        </div>
      </Split>
    </main>
  );
}

const of = <T extends Home>(rows: T[] | undefined, community: Community) => (rows ?? []).filter((r) => r.communityId === community.id);
const whose = (r: Home, community: Community) => (r.communityOwned ? community.name : r.mine ? t("Yours, shared") : t("A member's, shared"));

function Finances({ community }: { community: Community }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const planned = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const here = of(accounts.data, community);
  const due = of(planned.data, community).slice(0, 5);
  return (
    <Section title={t("Accounts and planned")} actions={<Link to="/accounts">{t("Accounts")}</Link>}>
      {accounts.isLoading ? <Loading /> : here.length ? (
        <div className="list">
          {here.map((a) => (
            <div key={a.id}>
              <span><Link to={`/ledger?account=${a.id}`}><b>{a.name}</b></Link><br /><span className="muted small">{whose(a, community)}</span></span>
              <span className="num"><Money minor={a.balanceMinor} currency={a.currency} /></span>
            </div>
          ))}
        </div>
      ) : <Empty>{tx("No accounts yet. Create one under Accounts and select {0} as the owner.", community.name)}</Empty>}
      {due.length > 0 && (
        <>
          <h3>{t("Coming up")}</h3>
          <div className="list">
            {due.map((p) => (
              <div key={p.id}><span>{p.name} <span className="muted">{date(p.nextDue)}</span></span><span className="num"><Money minor={p.expectedMinor} currency={p.currency} /></span></div>
            ))}
          </div>
        </>
      )}
    </Section>
  );
}

function Things({ community }: { community: Community }) {
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  const products = useQuery({ queryKey: ["products"], queryFn: () => api.get<Product[]>("/api/products") });
  const shopping = useQuery({ queryKey: ["shopping", "lists"], queryFn: () => api.get<ShoppingList[]>("/api/shopping-lists") });
  const categories = useQuery({ queryKey: ["categories"], queryFn: () => api.get<Category[]>("/api/categories") });
  const payees = useQuery({ queryKey: ["payees"], queryFn: () => api.get<Payee[]>("/api/payees") });
  const locations = useQuery({ queryKey: ["locations"], queryFn: () => api.get<Location[]>("/api/locations") });
  const projects = useQuery({ queryKey: ["projects"], queryFn: () => api.get<Project[]>("/api/projects") });
  const documents = useQuery({ queryKey: ["documents", "all"], queryFn: () => api.get<Doc[]>("/api/documents") });
  const costs = useCostCentres();
  const forecasts = useQuery({ queryKey: ["forecasts"], queryFn: () => api.get<Forecast[]>("/api/forecasts") });
  const rows: [string, string, Home[] | undefined][] = [
    [t("Projects"), "/projects", projects.data], [t("Documents"), `/documents?whose=${community.id}`, documents.data],
    [t("Forecasts"), "/forecasts", forecasts.data], [t("Cost centres"), "/cost-centres", costs.data],
    [t("Assets"), "/inventory", items.data], [t("Items"), "/consumables", products.data], [t("Purchase lists"), "/shopping", shopping.data],
    [t("Categories"), "/settings/lists?list=categories", categories.data], [t("Contacts"), "/settings/lists?list=payees", payees.data],
    [t("Locations"), "/settings/lists?list=locations", locations.data],
  ];
  return (
    <Section title={t("Assets and lists")}>
      <table>
        <thead><tr><th>{t("What")}</th><th className="num">{tx("{0}'s own", community.name)}</th><th className="num">{t("Shared by members")}</th></tr></thead>
        <tbody>
          {rows.map(([name, to, all]) => {
            const here = of(all, community);
            const owned = here.filter((r) => r.communityOwned).length;
            return <tr key={name}><td><Link to={to}>{name}</Link></td><td className="num">{all ? owned : "—"}</td><td className="num">{all ? here.length - owned : "—"}</td></tr>;
          })}
        </tbody>
      </table>
      <p className="muted small">{tx("Records owned by {0} are kept when a member leaves. Records shared by a member are removed with the member.", community.name)}</p>
    </Section>
  );
}

function People({ community, meId }: { community: Community; meId?: string }) {
  const admin = community.myRole === "owner" || community.myRole === "admin";
  const remove = useAction((userId: string) => api.del(`/api/communities/${community.id}/members/${userId}`), everything);
  const setMemberRole = useAction((b: { userId: string; role: string }) => api.put(`/api/communities/${community.id}/members/${b.userId}`, { role: b.role }), [["communities"]]);
  const invites = useQuery({
    queryKey: ["invites", community.id],
    queryFn: () => api.get<{ id: string; email: string; role: string; acceptedAt: string | null; declinedAt: string | null; expiresAt: string }[]>(`/api/communities/${community.id}/invites`),
    enabled: admin,
  });
  const links = useQuery({
    queryKey: ["community-links", community.id], queryFn: () => api.get<{ id: string; role: string; madeBy: string; expiresAt: string; openedAt: string | null }[]>(`/api/communities/${community.id}/links`), enabled: admin,
  });
  const withdraw = useAction((id: string) => api.del(`/api/community-links/${id}`), [["community-links", community.id]]);
  const pending = invites.data?.filter((i) => !i.acceptedAt && !i.declinedAt) ?? [];

  return (
    <Section title={t("People")}>
      <div className="list">
        {community.members.map((m) => (
          <div key={m.userId}>
            <span><b>{m.name || m.email}</b><br /><span className="muted">{m.email}</span></span>
            <span className="row">
              {admin && m.role !== "owner" && m.userId !== meId ? (
                <>
                  <select className="fit" value={m.role} aria-label={t("Role of {0}", m.email)} onChange={(e) => setMemberRole.mutate({ userId: m.userId, role: e.target.value })}>
                    <option value="admin">{t("admin")}</option><option value="member">{t("member")}</option><option value="viewer">{t("viewer")}</option>
                  </select>
                  <button className="small danger" onClick={() => window.confirm(t("Remove {0} from {1}? Records shared by this member will no longer be available to the community.", m.name || m.email, community.name)) && remove.mutate(m.userId)}>{t("Remove")}</button>
                </>
              ) : <span className="muted">{word(m.role)}</span>}
            </span>
          </div>
        ))}
      </div>
      {pending.length > 0 && <p className="muted">{tx("Pending: {0}. The invitation is displayed after they sign in with that email address.", pending.map((i) => `${i.email} (${word(i.role)})`).join(", "))}</p>}
      {!!links.data?.length && (
        <div className="list">
          {links.data.map((l) => (
            <div key={l.id}>
              <span><b>{tx("Open link ({0})", l.role)}</b><br /><span className="muted">{tx("Created by {0}, {1}", l.madeBy, l.openedAt ? t("opened, valid for one hour from opening") : t("valid until {0}", date(l.expiresAt.slice(0, 10))))}</span></span>
              <button type="button" className="small" disabled={withdraw.isPending} onClick={() => withdraw.mutate(l.id)}>{t("Withdraw")}</button>
            </div>
          ))}
        </div>
      )}
      <p className="muted small">{tx("The owner and administrators manage {0} and can view all details of accounts it owns, from the date of ownership. Members can add and edit records. Viewers have read-only access.", community.name)}</p>
      <ErrorText error={remove.error ?? setMemberRole.error ?? withdraw.error} />
    </Section>
  );
}

function Invite({ community, onClose }: { community: Community; onClose: () => void }) {
  const [how, setHow] = useState<"address" | "link">("address");
  const [email, setEmail] = useState("");
  const [role, setRole] = useState("member");
  const [link, setLink] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  const invite = useAction((b: object) => api.post(`/api/communities/${community.id}/invites`, b), [["invites", community.id]]);
  const make = useAction((b: object) => api.post<{ token: string }>(`/api/communities/${community.id}/links`, b), [["community-links", community.id]]);
  if (link) return (
    <PanelCard title={t("The link")} label={t("The link")} onClose={onClose}>
      <p>{tx("This link is displayed only once. Send it through a secure channel: anyone who opens it can join {0} as {1}.", community.name, role)}</p>
      <Field label={t("Link")}><input readOnly value={link} onFocus={(e) => e.target.select()} /></Field>
      <div className="row">
        <button type="button" className="primary" onClick={() => void navigator.clipboard.writeText(link).then(() => setCopied(true), () => { /* not allowed here: it can be marked by hand */ })}>{copied ? t("Copied") : t("Copy")}</button>
        <button type="button" onClick={onClose}>{t("Done")}</button>
      </div>
    </PanelCard>
  );
  return (
    <PanelForm title={t("Invite a member")} submit={how === "address" ? t("Invite") : t("Create link")} onClose={onClose} pending={invite.isPending || make.isPending} error={invite.error ?? make.error}
      onSubmit={() => how === "address" ? invite.mutate({ email, role }, { onSuccess: onClose }) : make.mutate({ role }, { onSuccess: (r) => setLink(`${window.location.origin}/join#${r.token}`) })}>
      <div className="fields">
        <Field label={t("How")} wide>
          <select value={how} onChange={(e) => setHow(e.target.value as "address" | "link")}><option value="address">{t("By email address")}</option><option value="link">{t("With a link that you send yourself")}</option></select>
        </Field>
        {how === "address" && <Field label={t("Email")} wide><input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required /></Field>}
        <Field label={t("As")} wide>
          <select value={role} onChange={(e) => setRole(e.target.value)}><option value="member">{t("member")}</option><option value="admin">{t("admin")}</option><option value="viewer">{t("viewer")}</option></select>
        </Field>
      </div>
      {how === "address" ? <p className="muted small">{t("The invitation is displayed after signing in with Google or Microsoft using that address. For other sign-in methods, use a link.")}</p>
        : <p className="muted small">{t("The link can be used once within 7 days, and expires one hour after it is first opened. The recipient needs an account on this server. If they do not have one, the server administrator must invite them first.")}</p>}
    </PanelForm>
  );
}

const words: Record<string, (n: number) => string> = {
  accounts: (n) => (n === 1 ? t("1 account with its entries") : t("{0} accounts with all their entries", n)), planned: (n) => (n === 1 ? t("1 planned cost") : t("{0} planned costs", n)),
  assets: (n) => (n === 1 ? t("1 asset") : t("{0} assets", n)), items: (n) => (n === 1 ? t("1 item") : t("{0} items", n)), projects: (n) => (n === 1 ? t("1 project") : t("{0} projects", n)),
  documents: (n) => (n === 1 ? t("1 document") : t("{0} documents", n)), forecasts: (n) => (n === 1 ? t("1 forecast") : t("{0} forecasts", n)), costCentres: (n) => (n === 1 ? t("1 cost centre") : t("{0} cost centres", n)), lists: (n) => (n === 1 ? t("1 list entry") : t("{0} list entries", n)),
};

function Leaving({ community, meId, onOpen }: { community: Community; meId?: string; onOpen: (what: "pass" | "delete") => void }) {
  const navigate = useNavigate();
  const leave = useAction(() => api.del(`/api/communities/${community.id}/members/${meId}`), everything);

  if (community.myRole !== "owner") return (
    <Section title={t("Leave {0}", community.name)}>
      <p className="muted">{tx("Records you shared are removed from the community. Records owned by {0} and your entries on its accounts are kept.", community.name)}</p>
      <div className="row"><button className="danger" disabled={!meId || leave.isPending} onClick={() => window.confirm(t("Leave {0}?", community.name)) && leave.mutate(undefined, { onSuccess: () => navigate("/communities") })}>{t("Leave")}</button></div>
      <ErrorText error={leave.error} />
    </Section>
  );
  const others = community.members.some((m) => m.userId !== meId);
  return (
    <Section title={t("Transfer or delete")}>
      <p className="muted">{others ? t("Before you can leave, transfer ownership to another member or delete the community.") : t("Before you can leave, invite a member who can take over ownership, or delete the community.")}</p>
      <div className="row">
        {others && <button type="button" onClick={() => onOpen("pass")}>{t("Transfer ownership")}</button>}
        <button type="button" className="danger" onClick={() => onOpen("delete")}>{tx("Delete {0}", community.name)}</button>
      </div>
    </Section>
  );
}

function PassOn({ community, meId, onClose }: { community: Community; meId?: string; onClose: () => void }) {
  const [heir, setHeir] = useState("");
  const others = community.members.filter((m) => m.userId !== meId);
  const passOn = useAction((userId: string) => api.put(`/api/communities/${community.id}/owner`, { userId }), [["communities"]]);
  return (
    <PanelForm title={t("Transfer {0}", community.name)} submit={t("Transfer ownership")} onClose={onClose} pending={passOn.isPending} error={passOn.error} onSubmit={() => {
      const m = others.find((o) => o.userId === heir);
      if (m && window.confirm(t("Make {0} the owner of {1}? You will become an administrator.", m.name || m.email, community.name))) passOn.mutate(heir, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label={t("New owner")} wide>
          <Choose value={heir} onChange={(e) => setHeir(e.target.value)} required>
            <option value="">{t("Select…")}</option>
            {others.map((m) => <option key={m.userId} value={m.userId}>{m.name || m.email}</option>)}
          </Choose>
        </Field>
      </div>
      <p className="muted small">{t("You remain an administrator and can leave the community afterwards.")}</p>
    </PanelForm>
  );
}

function DeleteCommunity({ community, onClose }: { community: Community; onClose: () => void }) {
  const navigate = useNavigate();
  const [typed, setTyped] = useState("");
  const owned = useQuery({ queryKey: ["owned", community.id], queryFn: () => api.get<Record<string, number>>(`/api/communities/${community.id}/owned`), staleTime: 0 });
  const remove = useAction(() => api.del(`/api/communities/${community.id}?withEverything=true`), everything);
  const goes = Object.entries(owned.data ?? {}).filter(([, n]) => n > 0).map(([k, n]) => words[k]?.(n) ?? `${n} ${k}`);
  return (
    <form className="card" aria-label={t("Delete {0}", community.name)} onSubmit={(e) => { e.preventDefault(); remove.mutate(undefined, { onSuccess: () => navigate("/communities") }); }}>
      <PanelHead title={t("Delete {0}", community.name)} onClose={onClose} />
      <p>{tx("{0}Records shared by members are kept, including their own planned costs, list lines and forecasts that refer to deleted data. This action cannot be undone.", owned.isSuccess ? (goes.length ? <>{tx("The following records owned by the community are also deleted: {0}.", <b>{goes.join(", ")}</b>)}{" "}</> : t("The community does not own any records. ")) : "")}</p>
      <div className="fields"><Field label={t("Type {0} to confirm", community.name)} wide><input value={typed} onChange={(e) => setTyped(e.target.value)} autoComplete="off" /></Field></div>
      <ErrorText error={owned.error ?? remove.error} />
      <div className="row">
        <button className="danger" disabled={typed.trim() !== community.name.trim() || !owned.isSuccess || remove.isPending}>{t("Delete permanently")}</button>
        <button type="button" onClick={onClose}>{t("Cancel")}</button>
      </div>
    </form>
  );
}
