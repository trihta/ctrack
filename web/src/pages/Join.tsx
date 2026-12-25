import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useNavigate } from "react-router";
import { api } from "../api";
import { forgetJoinSecret, joinSecret } from "../join";
import { PageHead } from "../panel";
import { ErrorText, Loading, Section, useAction } from "../ui";
import { t, tx } from "../t";
import { word } from "../words";

interface Found { communityId: string; community: string; invitedBy: string; role: "admin" | "member" | "viewer"; member: boolean }
const may = { admin: t("You can add and change things, and invite and remove people."), member: t("You can add and change what is shared there."), viewer: t("You can look at what is shared there, not change it.") };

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
      <PageHead title={t("Invitation")} />
      {!secret ? <p>{tx("Open the whole link you were sent, or {0}.", <Link to="/communities">{t("go to your communities")}</Link>)}</p> : link.error ? <ErrorText error={link.error} /> : !f ? <Loading /> : f.member ? (
        <Section title={t("You are in {0} already", f.community)}><div className="row"><button type="button" onClick={() => open(f.communityId)}>{tx("Open {0}", f.community)}</button></div></Section>
      ) : (
        <Section title={t("Join {0}?", f.community)}>
          <p>{tx("{0} invites you to {1} as {2}.", <b>{f.invitedBy}</b>, <b>{f.community}</b>, <b>{word(f.role)}</b>)}</p>
          <ul className="plain-list">
            <li>{tx("You see the accounts, lists and things that are shared there. {0}", may[f.role])}</li>
            <li>{t("The others see your name and address, and what you share there yourself. Your own accounts stay yours alone.")}</li>
            <li>{t("You can leave at any time.")}</li>
          </ul>
          <ErrorText error={join.error} />
          <div className="row">
            <button type="button" className="primary" disabled={join.isPending} onClick={() => join.mutate(undefined, { onSuccess: (r) => open(r.communityId) })}>{t("Join")}</button>
            <button type="button" onClick={() => { forgetJoinSecret(); go("/", { replace: true }); }}>{t("Not now")}</button>
          </div>
        </Section>
      )}
    </main>
  );
}
