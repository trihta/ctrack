import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Community, type Invitation, type Me } from "../api";
import { date } from "../format";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";

export function Communities() {
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });
  const communities = useCommunities();
  const invitations = useQuery({ queryKey: ["invitations"], queryFn: () => api.get<Invitation[]>("/api/invitations") });
  const [name, setName] = useState("");
  const create = useAction((b: object) => api.post("/api/communities", b), [["communities"]]);
  const accept = useAction((id: string) => api.post(`/api/invitations/${id}/accept`), [["invitations"], ["communities"], ["accounts"], ["products"], ["shopping"], ["items"]]);
  const decline = useAction((id: string) => api.post(`/api/invitations/${id}/decline`), [["invitations"]]);

  return (
    <main className="page">
      <h1>Communities</h1>
      <p className="muted">A community is a household, family or flat-share. Accounts, the pantry, the shopping list, inventory and a receipt agent can be shared with it. Private entries stay private.</p>
      {invitations.data && invitations.data.length > 0 && (
        <Section title="Invitations for you">
          <div className="list">
            {invitations.data.map((i) => (
              <div key={i.id}>
                <span><b>{i.communityName}</b> <span className="muted">as {i.role} · from {i.invitedBy} · until {date(i.expiresAt)}</span></span>
                <span className="row">
                  <button className="primary small" onClick={() => accept.mutate(i.id)}>Join</button>
                  <button className="small" onClick={() => decline.mutate(i.id)}>Decline</button>
                </span>
              </div>
            ))}
          </div>
          <ErrorText error={accept.error ?? decline.error} />
        </Section>
      )}
      <div className="grid">
        {communities.isLoading ? <Loading /> : communities.data?.length ? (
          communities.data.map((c) => <CommunityCard key={c.id} community={c} meId={me.data?.id} />)
        ) : <Empty>You are not in a community yet. Create one, or ask someone to invite your email.</Empty>}
      </div>
      <Section title="New community">
        <form className="fields" onSubmit={(e) => { e.preventDefault(); create.mutate({ name }, { onSuccess: () => setName("") }); }}>
          <Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required placeholder="Home" /></Field>
          <button className="primary" disabled={create.isPending}>Create</button>
        </form>
        <ErrorText error={create.error} />
      </Section>
    </main>
  );
}

function CommunityCard({ community, meId }: { community: Community; meId?: string }) {
  const admin = community.myRole === "owner" || community.myRole === "admin";
  const [email, setEmail] = useState("");
  const [role, setRole] = useState("member");
  const keys = [["communities"], ["accounts"], ["products"], ["shopping"], ["items"]];
  const invite = useAction((b: object) => api.post(`/api/communities/${community.id}/invites`, b), [["invites", community.id]]);
  const remove = useAction((userId: string) => api.del(`/api/communities/${community.id}/members/${userId}`), keys);
  const setMemberRole = useAction((b: { userId: string; role: string }) => api.put(`/api/communities/${community.id}/members/${b.userId}`, { role: b.role }), [["communities"]]);
  const invites = useQuery({
    queryKey: ["invites", community.id],
    queryFn: () => api.get<{ id: string; email: string; role: string; acceptedAt: string | null; declinedAt: string | null; expiresAt: string }[]>(`/api/communities/${community.id}/invites`),
    enabled: admin,
  });
  const pending = invites.data?.filter((i) => !i.acceptedAt && !i.declinedAt) ?? [];

  return (
    <Section title={community.name} actions={<span className="chip green">you: {community.myRole}</span>}>
      <div className="list">
        {community.members.map((m) => (
          <div key={m.userId}>
            <span><b>{m.name || m.email}</b><br /><span className="muted">{m.email}</span></span>
            <span className="row">
              {admin && m.role !== "owner" && m.userId !== meId ? (
                <select value={m.role} aria-label={`Role of ${m.email}`} style={{ width: "auto" }} onChange={(e) => setMemberRole.mutate({ userId: m.userId, role: e.target.value })}>
                  <option value="admin">admin</option><option value="member">member</option><option value="viewer">viewer</option>
                </select>
              ) : <span className="muted">{m.role}</span>}
              {m.role !== "owner" && (admin || m.userId === meId) && (
                <button className="small danger" onClick={() => remove.mutate(m.userId)}>{m.userId === meId ? "Leave" : "Remove"}</button>
              )}
            </span>
          </div>
        ))}
      </div>
      {admin && (
        <>
          <form className="fields" onSubmit={(e) => { e.preventDefault(); invite.mutate({ email, role }, { onSuccess: () => setEmail("") }); }}>
            <Field label="Invite by email" wide><input type="email" value={email} onChange={(e) => setEmail(e.target.value)} required /></Field>
            <Field label="As">
              <select value={role} onChange={(e) => setRole(e.target.value)}><option value="member">member</option><option value="admin">admin</option><option value="viewer">viewer</option></select>
            </Field>
            <button disabled={invite.isPending}>Invite</button>
          </form>
          {pending.length > 0 && <p className="muted">Waiting: {pending.map((i) => `${i.email} (${i.role})`).join(", ")}. They see the invitation after signing in with that email.</p>}
        </>
      )}
      <ErrorText error={invite.error ?? remove.error ?? setMemberRole.error} />
    </Section>
  );
}
