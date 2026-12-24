import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate } from "react-router";
import { api } from "../api";
import { forgetJoinSecret, joinSecret } from "../join";
import { PageHead } from "../panel";
import { ErrorText, Loading, Section, useAction } from "../ui";

interface Found { communityId: string; community: string; invitedBy: string; role: "admin" | "member" | "viewer"; member: boolean }
const may = { admin: "You can add and change things, and invite and remove people.", member: "You can add and change what is shared there.", viewer: "You can look at what is shared there, not change it." };

/** Where a link to a community leads, once one is signed in. Opening it changes nothing; only Join does. */
export function Join() {
  const [secret] = useState(joinSecret);
  const go = useNavigate();
  const link = useQuery({ queryKey: ["join"], queryFn: () => api.post<Found>("/api/community-links/look", { token: secret }), enabled: secret !== "", retry: false, gcTime: 0, refetchOnWindowFocus: false });
  const join = useAction(() => api.post<{ communityId: string }>("/api/community-links/join", { token: secret }), [["communities"], ["accounts"]]);
  const f = link.data;
  const open = (id: string) => { forgetJoinSecret(); go(`/communities/${id}`, { replace: true }); };
  return (
    <main className="page narrow">
      <PageHead title="Invitation" />
      {!secret ? <p>Open the whole link you were sent, or <Link to="/communities">go to your communities</Link>.</p> : link.error ? <ErrorText error={link.error} /> : !f ? <Loading /> : f.member ? (
        <Section title={`You are in ${f.community} already`}><div className="row"><button type="button" onClick={() => open(f.communityId)}>Open {f.community}</button></div></Section>
      ) : (
        <Section title={`Join ${f.community}?`}>
          <p><b>{f.invitedBy}</b> invites you to <b>{f.community}</b> as <b>{f.role}</b>.</p>
          <ul className="plain-list">
            <li>You see the accounts, lists and things that are shared there. {may[f.role]}</li>
            <li>The others see your name and address, and what you share there yourself. Your own accounts stay yours alone.</li>
            <li>You can leave at any time.</li>
          </ul>
          <ErrorText error={join.error} />
          <div className="row">
            <button type="button" className="primary" disabled={join.isPending} onClick={() => join.mutate(undefined, { onSuccess: (r) => open(r.communityId) })}>Join</button>
            <button type="button" onClick={() => { forgetJoinSecret(); go("/", { replace: true }); }}>Not now</button>
          </div>
        </Section>
      )}
    </main>
  );
}
