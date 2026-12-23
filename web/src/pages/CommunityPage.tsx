import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { api, type Account, type Category, type Community, type Doc, type Forecast, type Home, type Item, type Location, type Me, type Payee, type Planned, type Product, type Project, type ShoppingList } from "../api";
import { date } from "../format";
import { NewButton, PageHead, PanelCard, PanelForm, PanelHead, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Money, Section, useAction, useCommunities } from "../ui";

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
  if (!community) return <main className="page"><h1>Community not found</h1><p><Link to="/communities">All communities</Link></p></main>;
  return (
    <main className="page">
      <p className="small"><Link to="/communities">Communities</Link></p>
      <PageHead title={<>{community.name} <span className="chip green">you: {community.myRole}</span></>}>
        {(community.myRole === "owner" || community.myRole === "admin") && <NewButton onClick={() => setOpen("invite")}>Invite someone</NewButton>}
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
const whose = (r: Home, community: Community) => (r.communityOwned ? community.name : r.mine ? "Yours, shared" : "A member's, shared");

function Finances({ community }: { community: Community }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const planned = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const here = of(accounts.data, community);
  const due = of(planned.data, community).slice(0, 5);
  return (
    <Section title="Accounts and planned" actions={<Link to="/accounts">Accounts</Link>}>
      {accounts.isLoading ? <Loading /> : here.length ? (
        <div className="list">
          {here.map((a) => (
            <div key={a.id}>
              <span><Link to={`/ledger?account=${a.id}`}><b>{a.name}</b></Link><br /><span className="muted small">{whose(a, community)}</span></span>
              <span className="num"><Money minor={a.balanceMinor} currency={a.currency} /></span>
            </div>
          ))}
        </div>
      ) : <Empty>No accounts yet. Create one under Accounts and choose {community.name} as whose it is.</Empty>}
      {due.length > 0 && (
        <>
          <h3>Coming up</h3>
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
  const forecasts = useQuery({ queryKey: ["forecasts"], queryFn: () => api.get<Forecast[]>("/api/forecasts") });
  const rows: [string, string, Home[] | undefined][] = [
    ["Projects", "/projects", projects.data], ["Documents", `/documents?whose=${community.id}`, documents.data],
    ["Forecasts", "/forecasts", forecasts.data],
    ["Assets", "/inventory", items.data], ["Items", "/consumables", products.data], ["Purchase lists", "/shopping", shopping.data],
    ["Categories", "/settings/lists?list=categories", categories.data], ["Contacts", "/settings/lists?list=payees", payees.data],
    ["Locations", "/settings/lists?list=locations", locations.data],
  ];
  return (
    <Section title="Things and lists">
      <table>
        <thead><tr><th>What</th><th className="num">{community.name}'s own</th><th className="num">Shared by members</th></tr></thead>
        <tbody>
          {rows.map(([name, to, all]) => {
            const here = of(all, community);
            const owned = here.filter((r) => r.communityOwned).length;
            return <tr key={name}><td><Link to={to}>{name}</Link></td><td className="num">{all ? owned : "—"}</td><td className="num">{all ? here.length - owned : "—"}</td></tr>;
          })}
        </tbody>
      </table>
      <p className="muted small">What {community.name} owns stays when someone leaves. What a member shares leaves with them.</p>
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
    <Section title="People">
      <div className="list">
        {community.members.map((m) => (
          <div key={m.userId}>
            <span><b>{m.name || m.email}</b><br /><span className="muted">{m.email}</span></span>
            <span className="row">
              {admin && m.role !== "owner" && m.userId !== meId ? (
                <>
                  <select value={m.role} aria-label={`Role of ${m.email}`} style={{ width: "auto" }} onChange={(e) => setMemberRole.mutate({ userId: m.userId, role: e.target.value })}>
                    <option value="admin">admin</option><option value="member">member</option><option value="viewer">viewer</option>
                  </select>
                  <button className="small danger" onClick={() => window.confirm(`Remove ${m.name || m.email} from ${community.name}? What they shared leaves with them.`) && remove.mutate(m.userId)}>Remove</button>
                </>
              ) : <span className="muted">{m.role}</span>}
            </span>
          </div>
        ))}
      </div>
      {pending.length > 0 && <p className="muted">Waiting: {pending.map((i) => `${i.email} (${i.role})`).join(", ")}. They see the invitation after signing in with that email.</p>}
      {!!links.data?.length && (
        <div className="list">
          {links.data.map((l) => (
            <div key={l.id}>
              <span><b>Open link ({l.role})</b><br /><span className="muted">Made by {l.madeBy}, {l.openedAt ? "opened, valid for an hour from then" : `valid until ${date(l.expiresAt.slice(0, 10))}`}</span></span>
              <button type="button" className="small" disabled={withdraw.isPending} onClick={() => withdraw.mutate(l.id)}>Withdraw</button>
            </div>
          ))}
        </div>
      )}
      <p className="muted small">The owner and admins run {community.name} and see every detail on accounts it owns, from the day it owns them. Members add and edit. Viewers only look.</p>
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
    <PanelCard title="The link" label="The link" onClose={onClose}>
      <p>It is shown only now. Send it in a way only this person can read: whoever opens it can join {community.name} as {role}.</p>
      <Field label="Link"><input readOnly value={link} onFocus={(e) => e.target.select()} /></Field>
      <div className="row">
        <button type="button" className="primary" onClick={() => void navigator.clipboard.writeText(link).then(() => setCopied(true), () => { /* not allowed here: it can be marked by hand */ })}>{copied ? "Copied" : "Copy"}</button>
        <button type="button" onClick={onClose}>Done</button>
      </div>
    </PanelCard>
  );
  return (
    <PanelForm title="Invite someone" submit={how === "address" ? "Invite" : "Make a link"} onClose={onClose} pending={invite.isPending || make.isPending} error={invite.error ?? make.error}
      onSubmit={() => how === "address" ? invite.mutate({ email, role }, { onSuccess: onClose }) : make.mutate({ role }, { onSuccess: (r) => setLink(`${window.location.origin}/join#${r.token}`) })}>
      <div className="fields">
        <Field label="How" wide>
          <select value={how} onChange={(e) => setHow(e.target.value as "address" | "link")}><option value="address">By e-mail address</option><option value="link">With a link that I send myself</option></select>
        </Field>
        {how === "address" && <Field label="Email" wide><input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required /></Field>}
        <Field label="As" wide>
          <select value={role} onChange={(e) => setRole(e.target.value)}><option value="member">member</option><option value="admin">admin</option><option value="viewer">viewer</option></select>
        </Field>
      </div>
      {how === "address" ? <p className="muted small">They see the invitation after signing in with Google or Microsoft and that address. Somebody who signs in another way needs a link.</p>
        : <p className="muted small">It works once, for 7 days, and for an hour after it was first opened. They need an account on this server: the link doesn't make one. If they have none, whoever runs the server invites them first.</p>}
    </PanelForm>
  );
}

const words: Record<string, [string, string]> = {
  accounts: ["account with its entries", "accounts with all their entries"], planned: ["planned cost", "planned costs"],
  assets: ["asset", "assets"], items: ["item", "items"], projects: ["project", "projects"], documents: ["document", "documents"], forecasts: ["forecast", "forecasts"], lists: ["list entry", "list entries"],
};

function Leaving({ community, meId, onOpen }: { community: Community; meId?: string; onOpen: (what: "pass" | "delete") => void }) {
  const navigate = useNavigate();
  const leave = useAction(() => api.del(`/api/communities/${community.id}/members/${meId}`), everything);

  if (community.myRole !== "owner") return (
    <Section title={`Leave ${community.name}`}>
      <p className="muted">What you shared leaves with you. What {community.name} owns stays, and so do the entries you made on its accounts.</p>
      <div className="row"><button className="danger" disabled={!meId || leave.isPending} onClick={() => window.confirm(`Leave ${community.name}?`) && leave.mutate(undefined, { onSuccess: () => navigate("/communities") })}>Leave</button></div>
      <ErrorText error={leave.error} />
    </Section>
  );
  const others = community.members.some((m) => m.userId !== meId);
  return (
    <Section title="Pass on or delete">
      <p className="muted">{others ? "To leave, first pass it on to another member, or delete it." : "To leave, first invite someone who can take over, or delete it."}</p>
      <div className="row">
        {others && <button type="button" onClick={() => onOpen("pass")}>Pass on</button>}
        <button type="button" className="danger" onClick={() => onOpen("delete")}>Delete {community.name}</button>
      </div>
    </Section>
  );
}

function PassOn({ community, meId, onClose }: { community: Community; meId?: string; onClose: () => void }) {
  const [heir, setHeir] = useState("");
  const others = community.members.filter((m) => m.userId !== meId);
  const passOn = useAction((userId: string) => api.put(`/api/communities/${community.id}/owner`, { userId }), [["communities"]]);
  return (
    <PanelForm title={`Pass on ${community.name}`} submit="Pass on" onClose={onClose} pending={passOn.isPending} error={passOn.error} onSubmit={() => {
      const m = others.find((o) => o.userId === heir);
      if (m && window.confirm(`Make ${m.name || m.email} the owner of ${community.name}? You become an admin.`)) passOn.mutate(heir, { onSuccess: onClose });
    }}>
      <div className="fields">
        <Field label="New owner" wide>
          <select value={heir} onChange={(e) => setHeir(e.target.value)} required>
            <option value="">Choose…</option>
            {others.map((m) => <option key={m.userId} value={m.userId}>{m.name || m.email}</option>)}
          </select>
        </Field>
      </div>
      <p className="muted small">You stay as an admin, and can leave afterwards.</p>
    </PanelForm>
  );
}

function DeleteCommunity({ community, onClose }: { community: Community; onClose: () => void }) {
  const navigate = useNavigate();
  const [typed, setTyped] = useState("");
  const owned = useQuery({ queryKey: ["owned", community.id], queryFn: () => api.get<Record<string, number>>(`/api/communities/${community.id}/owned`), staleTime: 0 });
  const remove = useAction(() => api.del(`/api/communities/${community.id}?withEverything=true`), everything);
  const goes = Object.entries(owned.data ?? {}).filter(([, n]) => n > 0).map(([k, n]) => `${n} ${words[k]?.[n === 1 ? 0 : 1] ?? k}`);
  return (
    <form className="card" aria-label={`Delete ${community.name}`} onSubmit={(e) => { e.preventDefault(); remove.mutate(undefined, { onSuccess: () => navigate("/communities") }); }}>
      <PanelHead title={`Delete ${community.name}`} onClose={onClose} />
      <p>{owned.isSuccess ? (goes.length ? <>This also deletes what it owns: <b>{goes.join(", ")}</b>. </> : "It owns nothing itself. ") : ""}What members shared stays with them, and so do their own planned costs, list lines and forecasts, also those about something that is deleted. This can't be undone.</p>
      <div className="fields"><Field label={`Type ${community.name} to confirm`} wide><input value={typed} onChange={(e) => setTyped(e.target.value)} autoComplete="off" /></Field></div>
      <ErrorText error={owned.error ?? remove.error} />
      <div className="row">
        <button className="danger" disabled={typed.trim() !== community.name.trim() || !owned.isSuccess || remove.isPending}>Delete for good</button>
        <button type="button" onClick={onClose}>Cancel</button>
      </div>
    </form>
  );
}
