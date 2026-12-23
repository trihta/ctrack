import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Invitation } from "../api";
import { CommunityCards } from "../CommunityCards";
import { date } from "../format";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";

export function Communities() {
  const communities = useCommunities();
  const invitations = useQuery({ queryKey: ["invitations"], queryFn: () => api.get<Invitation[]>("/api/invitations") });
  const accept = useAction((id: string) => api.post(`/api/invitations/${id}/accept`), [["invitations"], ["communities"], ["accounts"], ["products"], ["shopping"], ["items"]]);
  const decline = useAction((id: string) => api.post(`/api/invitations/${id}/decline`), [["invitations"]]);

  const [adding, setAdding] = useState(false);
  const close = () => setAdding(false);
  return (
    <main className="page">
      <PageHead title="Communities"><NewButton onClick={() => setAdding(true)}>New community</NewButton></PageHead>
      <Split id="new" onClose={close} panel={adding && <NewCommunity onClose={close} />}>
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
        {communities.isLoading ? <Loading /> : communities.data?.length ? <CommunityCards communities={communities.data} />
          : <Empty>You are not in a community yet. Create one, or ask someone to invite your email.</Empty>}
      </Split>
    </main>
  );
}

function NewCommunity({ onClose }: { onClose: () => void }) {
  const [name, setName] = useState("");
  const create = useAction((b: object) => api.post("/api/communities", b), [["communities"]]);
  return (
    <PanelForm title="New community" onClose={onClose} pending={create.isPending} error={create.error} onSubmit={() => create.mutate({ name }, { onSuccess: onClose })}>
      <div className="fields"><Field label="Name" wide><input value={name} onChange={(e) => setName(e.target.value)} required maxLength={200} placeholder="Home" /></Field></div>
    </PanelForm>
  );
}
