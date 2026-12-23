import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { BuildLine } from "../versions";
import { api, type Agent, type AgentSettings, type Preferences } from "../api";
import { ago, dateTime } from "../format";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";

const releases = "https://github.com/trihta/ctrack/releases";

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
      <PageHead title="Agent - OCR"><NewButton onClick={() => setOpen("new")}>New agent</NewButton></PageHead>
      <Split id={open === "new" ? "new" : chosen?.id ?? ""} onClose={close} panel={open === "new" ? <PairForm onClose={close} /> : chosen && <SettingsForm agent={chosen} onClose={close} />}>
        <p className="muted">A receipt agent reads your receipt photos on your own computer, with a local model. Photos never go to a cloud service.</p>
        <Section title="Who reads my receipts">
          {prefs.data && (
            <div className="fields">
              <Field label="Reader" wide>
                <select
                  value={prefs.data.receiptReader === "agent" ? prefs.data.receiptAgentId ?? "" : "server"}
                  onChange={(e) => setPrefs.mutate(e.target.value === "server" ? { receiptReader: "server" } : { receiptReader: "agent", receiptAgentId: e.target.value })}
                >
                  {prefs.data.receiptReader === "agent" && !usable.some((a) => a.id === prefs.data.receiptAgentId) && <option value={prefs.data.receiptAgentId ?? ""} disabled>{prefs.data.receiptAgentId ? "An agent that is paused" : "Choose a reader"}</option>}
                  <option value="server">The server (if configured)</option>
                  {usable.map((a) => <option key={a.id} value={a.id}>Agent: {a.name}{a.mine ? "" : ` (${a.owner})`}</option>)}
                </select>
              </Field>
            </div>
          )}
          {prefs.data?.receiptReader === "agent" && !prefs.data.receiptAgentId && <p className="warn">The agent you had chosen is not connected any more. Choose who reads your receipts; until then nobody does.</p>}
          <ErrorText error={setPrefs.error} />
        </Section>

        <Section title="Agents">
          {agents.isLoading ? <Loading /> : agents.data?.length ? (
            <div className="cards wide-cards">{agents.data.map((a) => <AgentCard key={a.id} agent={a} selected={a === chosen} onSettings={() => setOpen({ settings: a.id })} />)}</div>
          ) : <Empty>No agents yet. Add one with New agent.</Empty>}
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
    <PanelForm title="New agent" submit="Get pairing code" onClose={onClose} pending={pair.isPending} error={pair.error} onSubmit={() => pair.mutate({ name: name || null })}
      after={pair.data && <PairingCode code={pair.data.code} expiresAt={pair.data.expiresAt} command={`ctrack-agent pair ${window.location.origin} ${pair.data.code}${name ? ` --name "${name}"` : ""}`} />}>
      <ol className="stack steps">
        <li>Download the bundle for your computer from <a href={releases} target="_blank" rel="noreferrer">the releases page</a> and unpack it.</li>
        <li>Get a pairing code here (valid 15 minutes).</li>
        <li>Start <code>ctrack-agent-gui</code>, enter this site's address and the code, and click Pair, then Start. Without a screen: run the command shown with the code, then <code>ctrack-agent run</code>.</li>
      </ol>
      <div className="fields"><Field label="Name for this computer" wide><input value={name} maxLength={100} onChange={(e) => setName(e.target.value)} placeholder="Home PC" /></Field></div>
    </PanelForm>
  );
}

/** The code to type into a program, and the command that does it. */
export function PairingCode({ code, expiresAt, command }: { code: string; expiresAt: string; command: string }) {
  return (
    <div className="stack" role="status">
      <span className="muted">Pairing code, valid until {dateTime(expiresAt)}</span>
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
        <span className={state === "reading" || state === "idle" ? "chip green" : state === "revoked" || state === "offline" || state === "update needed" ? "chip red" : "chip amber"}>{state}</span>
      </div>
      <span className="muted">
        {agent.mine ? "Yours" : `Shared by ${agent.owner}`} · last heard {ago(agent.lastHeartbeatAt ?? agent.lastSeenAt)}
        {agent.communityId ? ` · shared with ${communities.data?.find((c) => c.id === agent.communityId)?.name ?? "a community"}` : ""}
      </span>
      <div className="metrics two">
        <div><span className="muted small">Waiting</span><div className="num">{agent.stats.pending + agent.stats.reading}</div></div>
        <div><span className="muted small">Read, 24 h</span><div className="num">{agent.stats.read24h}</div></div>
        <div><span className="muted small">Failed, 24 h</span><div className={`num${agent.stats.failed24h ? " neg" : ""}`}>{agent.stats.failed24h}</div></div>
        <div><span className="muted small">Avg. time, 7 d</span><div className="num">{agent.stats.avgSeconds7d !== null ? `${Math.round(agent.stats.avgSeconds7d)} s` : "—"}</div></div>
      </div>
      {!agent.revokedAt && <BuildLine fit={agent.fit} />}
      {s && (
        <div className="muted small">
          {s.model} · {s.cpuCount} CPUs, {Math.round(s.memoryTotalMb / 1024)} GB RAM · {s.os}
          {s.lastError && <div className="neg">Last error: {s.lastError}</div>}
        </div>
      )}
      {agent.mine && (
        <div className="row bottom">
          {agent.revokedAt
            ? <button type="button" className="small danger" disabled={remove.isPending} onClick={() => { if (window.confirm(`Delete ${agent.name}? It disappears from this list with its statistics. Your receipts stay.`)) remove.mutate(undefined); }}>Delete</button>
            : <>
              <button type="button" className="small" onClick={onSettings}>Settings</button>
              <button type="button" className="small danger" disabled={revoke.isPending} onClick={() => { if (window.confirm(`Revoke ${agent.name}? It stops working at once.`)) revoke.mutate(undefined); }}>Revoke</button>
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
    <PanelForm title={`Settings, ${agent.name}`} onClose={onClose} pending={save.isPending} error={save.error}
      onSubmit={() => save.mutate({ pollSeconds: num(poll), maxImageSide: num(side), threads: num(threads), contextSize: num(ctx), paused }, { onSuccess: onClose })}>
      <div className="fields">
        <Field label="Share with" wide>
          <select value={community} onChange={(e) => setCommunity(e.target.value)}>
            <option value="">Nobody (only me)</option>
            {communities.data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
          </select>
        </Field>
        {community && <p className="muted small">Members of that community can send their receipt photos to this computer.</p>}
        <Field label="Check every (s)"><input inputMode="numeric" value={poll} onChange={(e) => setPoll(e.target.value)} placeholder="10" /></Field>
        <Field label="Image size (px)"><input inputMode="numeric" value={side} onChange={(e) => setSide(e.target.value)} placeholder="1280" /></Field>
        <Field label="CPU threads"><input inputMode="numeric" value={threads} onChange={(e) => setThreads(e.target.value)} placeholder="auto" /></Field>
        <Field label="Context size"><input inputMode="numeric" value={ctx} onChange={(e) => setCtx(e.target.value)} placeholder="8192" /></Field>
        <label className="check"><input type="checkbox" checked={paused} onChange={(e) => setPaused(e.target.checked)} /> Paused (new receipts wait)</label>
      </div>
      <p className="muted small">The agent picks these up within a minute. Empty = the agent's own default. Threads and context size restart the local model.</p>
    </PanelForm>
  );
}
