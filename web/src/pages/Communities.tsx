import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api, type Invitation } from "../api";
import { CommunityCards } from "../CommunityCards";
import { date } from "../format";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";
import { t, tx } from "../t";

export function Communities() {
  const communities = useCommunities();
  const invitations = useQuery({ queryKey: ["invitations"], queryFn: () => api.get<Invitation[]>("/api/invitations") });
  const accept = useAction((id: string) => api.post(`/api/invitations/${id}/accept`), [["invitations"], ["communities"], ["accounts"], ["products"], ["shopping"], ["items"]]);
  const decline = useAction((id: string) => api.post(`/api/invitations/${id}/decline`), [["invitations"]]);

  const [adding, setAdding] = useState(false);
  const close = () => setAdding(false);
  return (
    <main className="page">
      <PageHead title={t("Communities")}><NewButton onClick={() => setAdding(true)}>{t("New community")}</NewButton></PageHead>
      <Split id="new" onClose={close} panel={adding && <NewCommunity onClose={close} />}>
        <p className="muted">{t("A community is a group that manages shared finances and records, such as a household, a residents' association or a club. It can own accounts, assets and lists, and its members can share their own with it.")}</p>
        {invitations.data && invitations.data.length > 0 && (
          <Section title={t("Invitations for you")}>
            <div className="list">
              {invitations.data.map((i) => (
                <div key={i.id}>
                  <span><b>{i.communityName}</b> <span className="muted">{tx("as {0} · from {1} · until {2}", i.role, i.invitedBy, date(i.expiresAt))}</span></span>
                  <span className="row">
                    <button className="primary small" onClick={() => accept.mutate(i.id)}>{t("Join")}</button>
                    <button className="small" onClick={() => decline.mutate(i.id)}>{t("Decline")}</button>
                  </span>
                </div>
              ))}
            </div>
            <ErrorText error={accept.error ?? decline.error} />
          </Section>
        )}
        {communities.isLoading ? <Loading /> : communities.data?.length ? <CommunityCards communities={communities.data} />
          : <Empty>{t("You are not a member of any community. Create one, or ask to be invited by email address.")}</Empty>}
      </Split>
    </main>
  );
}

function NewCommunity({ onClose }: { onClose: () => void }) {
  const [name, setName] = useState("");
  const create = useAction((b: object) => api.post("/api/communities", b), [["communities"]]);
  return (
    <PanelForm title={t("New community")} onClose={onClose} pending={create.isPending} error={create.error} onSubmit={() => create.mutate({ name }, { onSuccess: onClose })}>
      <div className="fields"><Field label={t("Name")} wide><input value={name} onChange={(e) => setName(e.target.value)} required maxLength={200} placeholder={t("Home")} /></Field></div>
    </PanelForm>
  );
}
