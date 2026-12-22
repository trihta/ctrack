import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Invitation } from "../api";
import { date } from "../format";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";

export function Communities() {
  const communities = useCommunities();
  const invitations = useQuery({ queryKey: ["invitations"], queryFn: () => api.get<Invitation[]>("/api/invitations") });
  const [name, setName] = useState("");
  const create = useAction((b: object) => api.post("/api/communities", b), [["communities"]]);
  const accept = useAction((id: string) => api.post(`/api/invitations/${id}/accept`), [["invitations"], ["communities"], ["accounts"], ["products"], ["shopping"], ["items"]]);
  const decline = useAction((id: string) => api.post(`/api/invitations/${id}/decline`), [["invitations"]]);

  return (
    <main className="page">
      <h1>Communities</h1>
      <p className="muted">A community is any group that keeps something together: a household, a family, a building, a club. It can own accounts, assets and lists itself, and its members can share their own with it.</p>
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
          communities.data.map((c) => (
            <Section key={c.id} title={c.name} actions={<span className="chip green">you: {c.myRole}</span>}>
              <p className="muted">{c.members.length === 1 ? "1 person" : `${c.members.length} people`}: {c.members.map((m) => m.name || m.email).join(", ")}</p>
              <div className="row"><Link className="btn" to={`/communities/${c.id}`}>Open {c.name}</Link></div>
            </Section>
          ))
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
