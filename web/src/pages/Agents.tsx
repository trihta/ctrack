import { Choose } from "../Choose";
import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { BuildLine } from "../versions";
import { api, type Agent, type AgentSettings, type Preferences } from "../api";
import { ago, dateTime } from "../format";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";
import { t, tx } from "../t";

const stateNames: Record<string, string> = {
  revoked: t("revoked"), "update needed": t("update needed"), offline: t("offline"), paused: t("paused"), unknown: t("unknown"), idle: t("idle"), reading: t("reading"), starting: t("starting"),
};

const releases = "https://github.com/talerino/talerino-server/releases";

type Open = "new" | { settings: string } | null;

/** Programs on people's own computers that read receipt photos, and who reads mine. */
export function Agents() {
  const agents = useQuery({ queryKey: ["agents"], queryFn: () => api.get<Agent[]>("/api/agents"), refetchInterval: 15_000 });
  const prefs = useQuery({ queryKey: ["preferences"], queryFn: () => api.get<Preferences>("/api/preferences") });
  const [open, setOpen] = useState<Open>(null);
  const setPrefs = useAction((b: object) => api.put("/api/preferences", b), [["preferences"]]);
  const usable = agents.data?.filter((a) => !a.revokedAt && !a.settings.paused) ?? [];
  const close = () => setOpen(null);
  const chosen = open && open !== "new" ? agents.data?.find((a) => a.id === open.settings && !a.revokedAt) : undefined;

  return (
    <main className="page">
      <PageHead title={t("Agent - OCR")}><NewButton onClick={() => setOpen("new")}>{t("New agent")}</NewButton></PageHead>
      <Split id={open === "new" ? "new" : chosen?.id ?? ""} onClose={close} panel={open === "new" ? <PairForm onClose={close} /> : chosen && <SettingsForm agent={chosen} onClose={close} />}>
        <p className="muted">{t("A receipt agent reads receipt photos on your own computer using a local model. Photos are not sent to a cloud service.")}</p>
        <Section title={t("Receipt reader")}>
          {prefs.data && (
            <div className="fields">
              <Field label={t("Reader")} wide>
                <Choose
                  value={prefs.data.receiptReader === "agent" ? prefs.data.receiptAgentId ?? "" : "server"}
                  onChange={(e) => setPrefs.mutate(e.target.value === "server" ? { receiptReader: "server" } : { receiptReader: "agent", receiptAgentId: e.target.value })}
                >
                  {prefs.data.receiptReader === "agent" && !usable.some((a) => a.id === prefs.data.receiptAgentId) && <option value={prefs.data.receiptAgentId ?? ""} disabled>{prefs.data.receiptAgentId ? t("Paused agent") : t("Select a reader")}</option>}
                  <option value="server">{t("The server (if configured)")}</option>
                  {usable.map((a) => <option key={a.id} value={a.id}>{t("Agent: {0}{1}", a.name, a.mine ? "" : ` (${a.owner})`)}</option>)}
                </Choose>
              </Field>
            </div>
          )}
          {prefs.data?.receiptReader === "agent" && !prefs.data.receiptAgentId && <p className="warn">{t("The selected agent is no longer connected. Select a reader; receipts are not processed until then.")}</p>}
          <ErrorText error={setPrefs.error} />
        </Section>

        <Section title={t("Agents")}>
          {agents.isLoading ? <Loading /> : agents.data?.length ? (
            <div className="cards wide-cards">{agents.data.map((a) => <AgentCard key={a.id} agent={a} selected={a === chosen} onSettings={() => setOpen({ settings: a.id })} />)}</div>
          ) : <Empty>{t("No agents yet. Add one with New agent.")}</Empty>}
          <ErrorText error={agents.error} />
        </Section>
      </Split>
    </main>
  );
}

function PairForm({ onClose }: { onClose: () => void }) {
  const [name, setName] = useState("");
  const pair = useAction((b: object) => api.post<{ code: string; expiresAt: string }>("/api/agents/pairing", b), []);
  return (
    <PanelForm title={t("New agent")} submit={t("Create pairing code")} onClose={onClose} pending={pair.isPending} error={pair.error} onSubmit={() => pair.mutate({ name: name || null })}
      after={pair.data && <PairingCode code={pair.data.code} expiresAt={pair.data.expiresAt} command={`ctrack-agent pair ${window.location.origin} ${pair.data.code}${name ? ` --name "${name}"` : ""}`} />}>
      <ol className="stack steps">
        <li>{tx("Download the package for your computer from {0} and extract it.", <a href={releases} target="_blank" rel="noreferrer">{t("the releases page")}</a>)}</li>
        <li>{t("Create a pairing code here (valid for 15 minutes).")}</li>
        <li>{tx("Start {0}, enter the address of this site and the code, select Pair, then Start. On a computer without a display, run the command shown with the code, then {1}.", <code>{t("ctrack-agent-gui")}</code>, <code>{t("ctrack-agent run")}</code>)}</li>
      </ol>
      <div className="fields"><Field label={t("Name for this computer")} wide><input value={name} maxLength={100} onChange={(e) => setName(e.target.value)} placeholder={t("Home PC")} /></Field></div>
    </PanelForm>
  );
}

/** The code to type into a program, and the command that does it. */
export function PairingCode({ code, expiresAt, command }: { code: string; expiresAt: string; command: string }) {
  return (
    <div className="stack" role="status">
      <span className="muted">{tx("Pairing code, valid until {0}", dateTime(expiresAt))}</span>
      <div className="code">{code}</div>
      <pre className="cmd">{command}</pre>
    </div>
  );
}

function AgentCard({ agent, selected, onSettings }: { agent: Agent; selected: boolean; onSettings: () => void }) {
  const s = agent.status;
  const communities = useCommunities();
  const revoke = useAction(() => api.post(`/api/agents/${agent.id}/revoke`), [["agents"], ["preferences"]]);
  const remove = useAction(() => api.del(`/api/agents/${agent.id}`), [["agents"], ["preferences"]]);
  const state = agent.revokedAt ? "revoked" : agent.fit?.state === "needed" ? "update needed" : !agent.online ? "offline" : agent.settings.paused ? "paused" : s?.state ?? "unknown";

  return (
    <div className={`card${selected ? " selected" : ""}`} role="group" aria-label={agent.name}>
      <div className="row between">
        <h3><span className={`dot${agent.online && !agent.revokedAt ? " on" : ""}`} />{agent.name}</h3>
        <span className={state === "reading" || state === "idle" ? "chip green" : state === "revoked" || state === "offline" || state === "update needed" ? "chip red" : "chip amber"}>{stateNames[state] ?? state}</span>
      </div>
      <span className="muted">
        {tx("{0} · last contact {1}", agent.mine ? t("Yours") : t("Shared by {0}", agent.owner), ago(agent.lastHeartbeatAt ?? agent.lastSeenAt))}
        {agent.communityId ? t(" · shared with {0}", communities.data?.find((c) => c.id === agent.communityId)?.name ?? t("a community")) : ""}
      </span>
      <div className="metrics two">
        <div><span className="muted small">{t("Waiting")}</span><div className="num">{agent.stats.pending + agent.stats.reading}</div></div>
        <div><span className="muted small">{t("Read, 24 h")}</span><div className="num">{agent.stats.read24h}</div></div>
        <div><span className="muted small">{t("Failed, 24 h")}</span><div className={`num${agent.stats.failed24h ? " neg" : ""}`}>{agent.stats.failed24h}</div></div>
        <div><span className="muted small">{t("Avg. time, 7 d")}</span><div className="num">{agent.stats.avgSeconds7d !== null ? `${Math.round(agent.stats.avgSeconds7d)} s` : "—"}</div></div>
      </div>
      {!agent.revokedAt && <BuildLine fit={agent.fit} />}
      {s && (
        <div className="muted small">
          {tx("{0} · {1} CPUs, {2} GB RAM · {3}", s.model, s.cpuCount, Math.round(s.memoryTotalMb / 1024), s.os)}
          {s.lastError && <div className="neg">{tx("Last error: {0}", s.lastError)}</div>}
        </div>
      )}
      {agent.mine && (
        <div className="row bottom">
          {agent.revokedAt
            ? <button type="button" className="small danger" disabled={remove.isPending} onClick={() => { if (window.confirm(t("Delete {0}? The agent and its statistics are removed from this list. Your receipts are kept.", agent.name))) remove.mutate(undefined); }}>{t("Delete")}</button>
            : <>
              <button type="button" className="small" onClick={onSettings}>{t("Settings")}</button>
              <button type="button" className="small danger" disabled={revoke.isPending} onClick={() => { if (window.confirm(t("Revoke {0}? The agent stops working immediately.", agent.name))) revoke.mutate(undefined); }}>{t("Revoke")}</button>
            </>}
        </div>
      )}
      <ErrorText error={revoke.error ?? remove.error} />
    </div>
  );
}

function SettingsForm({ agent, onClose }: { agent: Agent; onClose: () => void }) {
  const v = agent.settings;
  const communities = useCommunities();
  const [community, setCommunity] = useState(agent.communityId ?? "");
  const [poll, setPoll] = useState(String(v.pollSeconds ?? ""));
  const [side, setSide] = useState(String(v.maxImageSide ?? ""));
  const [threads, setThreads] = useState(String(v.threads ?? ""));
  const [ctx, setCtx] = useState(String(v.contextSize ?? ""));
  const [paused, setPaused] = useState(!!v.paused);
  const save = useAction(async (b: AgentSettings) => {
    // The settings first: they can be refused, and then nothing is shared yet.
    await api.put(`/api/agents/${agent.id}/settings`, b);
    if (community !== (agent.communityId ?? "")) await api.put(`/api/agents/${agent.id}`, { name: agent.name, communityId: community || null });
  }, [["agents"], ["preferences"]]);
  const num = (s: string) => (s.trim() === "" ? null : parseInt(s, 10));
  return (
    <PanelForm title={t("Settings, {0}", agent.name)} onClose={onClose} pending={save.isPending} error={save.error}
      onSubmit={() => save.mutate({ pollSeconds: num(poll), maxImageSide: num(side), threads: num(threads), contextSize: num(ctx), paused }, { onSuccess: onClose })}>
      <div className="fields">
        <Field label={t("Share with")} wide>
          <Choose value={community} onChange={(e) => setCommunity(e.target.value)}>
            <option value="">{t("Not shared")}</option>
            {communities.data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
          </Choose>
        </Field>
        {community && <p className="muted small">{t("Members of that community can send their receipt photos to this computer.")}</p>}
        <Field label={t("Check every (s)")}><input inputMode="numeric" value={poll} onChange={(e) => setPoll(e.target.value)} placeholder="10" /></Field>
        <Field label={t("Image size (px)")}><input inputMode="numeric" value={side} onChange={(e) => setSide(e.target.value)} placeholder="1280" /></Field>
        <Field label={t("CPU threads")}><input inputMode="numeric" value={threads} onChange={(e) => setThreads(e.target.value)} placeholder={t("auto")} /></Field>
        <Field label={t("Context size")}><input inputMode="numeric" value={ctx} onChange={(e) => setCtx(e.target.value)} placeholder="8192" /></Field>
        <label className="check"><input type="checkbox" checked={paused} onChange={(e) => setPaused(e.target.checked)} />{" "}{t("Paused (new receipts are queued)")}</label>
      </div>
      <p className="muted small">{t("The agent applies changes within one minute. Empty fields use the agent's default values. Changing threads or context size restarts the local model.")}</p>
    </PanelForm>
  );
}
