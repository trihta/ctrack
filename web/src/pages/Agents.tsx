import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { BuildLine } from "../versions";
import { api, type Agent, type AgentSettings, type Preferences } from "../api";
import { ago, dateTime } from "../format";
import { Empty, ErrorText, Field, Loading, Section, useAction, useCommunities } from "../ui";

const releases = "https://github.com/trihta/ctrack/releases";

export function Agents() {
  const agents = useQuery({ queryKey: ["agents"], queryFn: () => api.get<Agent[]>("/api/agents"), refetchInterval: 15_000 });
  const prefs = useQuery({ queryKey: ["preferences"], queryFn: () => api.get<Preferences>("/api/preferences") });
  const [pairing, setPairing] = useState<{ code: string; expiresAt: string } | null>(null);
  const [name, setName] = useState("");
  const pair = useAction((b: object) => api.post<{ code: string; expiresAt: string }>("/api/agents/pairing", b), []);
  const setPrefs = useAction((b: object) => api.put("/api/preferences", b), [["preferences"]]);
  const usable = agents.data?.filter((a) => !a.revokedAt && !a.settings.paused) ?? [];
  const server = window.location.origin;

  return (
    <main className="page">
      <h1>Receipt reading</h1>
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
          <div className="grid">{agents.data.map((a) => <AgentCard key={a.id} agent={a} />)}</div>
        ) : <Empty>No agents yet. Pair one below.</Empty>}
      </Section>

      <Section title="Pair a new agent">
        <ol className="stack" style={{ paddingLeft: 20, margin: 0 }}>
          <li>Download the bundle for your computer from <a href={releases} target="_blank" rel="noreferrer">the releases page</a> and unpack it.</li>
          <li>Get a pairing code here (valid 15 minutes).</li>
          <li>Start <code>ctrack-agent-gui</code>, enter this site's address and the code, and click Pair, then Start. Without a screen: run the command shown with the code, then <code>ctrack-agent run</code>.</li>
        </ol>
        <form className="fields" onSubmit={(e) => { e.preventDefault(); pair.mutate({ name: name || null }, { onSuccess: (r) => setPairing(r) }); }}>
          <Field label="Name for this computer" wide><input value={name} onChange={(e) => setName(e.target.value)} placeholder="Home PC" /></Field>
          <button className="primary" disabled={pair.isPending}>Get pairing code</button>
        </form>
        <ErrorText error={pair.error} />
        {pairing && (
          <div className="card">
            <span className="muted">Pairing code, valid until {dateTime(pairing.expiresAt)}</span>
            <div className="code">{pairing.code}</div>
            <pre className="cmd">{`ctrack-agent pair ${server} ${pairing.code}${name ? ` --name "${name}"` : ""}`}</pre>
          </div>
        )}
      </Section>
    </main>
  );
}

function AgentCard({ agent }: { agent: Agent }) {
  const s = agent.status;
  const communities = useCommunities();
  const [open, setOpen] = useState(false);
  const revoke = useAction(() => api.post(`/api/agents/${agent.id}/revoke`), [["agents"], ["preferences"]]);
  const share = useAction((communityId: string) => api.put(`/api/agents/${agent.id}`, { name: agent.name, communityId: communityId || null }), [["agents"]]);
  const state = agent.revokedAt ? "revoked" : !agent.online ? "offline" : agent.settings.paused ? "paused" : s?.state ?? "unknown";

  return (
    <div className="card">
      <div className="row" style={{ justifyContent: "space-between" }}>
        <h3><span className={`dot${agent.online && !agent.revokedAt ? " on" : ""}`} />{agent.name}</h3>
        <span className={state === "reading" || state === "idle" ? "chip green" : state === "revoked" || state === "offline" ? "chip red" : "chip amber"}>{state}</span>
      </div>
      <span className="muted">
        {agent.mine ? "Yours" : `Shared by ${agent.owner}`} · last heard {ago(agent.lastHeartbeatAt ?? agent.lastSeenAt)}
        {agent.communityId ? ` · shared with ${communities.data?.find((c) => c.id === agent.communityId)?.name ?? "a community"}` : ""}
      </span>
      <div className="metrics">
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
      {agent.mine && !agent.revokedAt && (
        <>
          <div className="fields">
            <Field label="Share with">
              <select value={agent.communityId ?? ""} onChange={(e) => share.mutate(e.target.value)}>
                <option value="">Nobody (only me)</option>
                {communities.data?.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
              </select>
            </Field>
            <button type="button" onClick={() => setOpen(!open)} aria-expanded={open}>Settings</button>
            <button type="button" className="danger" onClick={() => { if (window.confirm(`Revoke ${agent.name}? It stops working at once.`)) revoke.mutate(undefined); }}>Revoke</button>
          </div>
          {agent.communityId && <p className="muted small">Members of that community can send their receipt photos to this computer.</p>}
          {open && <SettingsForm agent={agent} />}
        </>
      )}
      <ErrorText error={revoke.error ?? share.error} />
    </div>
  );
}

function SettingsForm({ agent }: { agent: Agent }) {
  const v = agent.settings;
  const [poll, setPoll] = useState(String(v.pollSeconds ?? ""));
  const [side, setSide] = useState(String(v.maxImageSide ?? ""));
  const [threads, setThreads] = useState(String(v.threads ?? ""));
  const [ctx, setCtx] = useState(String(v.contextSize ?? ""));
  const [paused, setPaused] = useState(!!v.paused);
  const save = useAction((b: AgentSettings) => api.put(`/api/agents/${agent.id}/settings`, b), [["agents"], ["preferences"]]);
  const num = (s: string) => (s.trim() === "" ? null : parseInt(s, 10));
  return (
    <form
      className="stack"
      onSubmit={(e) => {
        e.preventDefault();
        save.mutate({ pollSeconds: num(poll), maxImageSide: num(side), threads: num(threads), contextSize: num(ctx), paused });
      }}
    >
      <p className="muted small">The agent picks these up within a minute. Empty = the agent's own default. Threads and context size restart the local model.</p>
      <div className="fields">
        <Field label="Check every (s)"><input inputMode="numeric" value={poll} onChange={(e) => setPoll(e.target.value)} placeholder="10" /></Field>
        <Field label="Image size (px)"><input inputMode="numeric" value={side} onChange={(e) => setSide(e.target.value)} placeholder="1280" /></Field>
        <Field label="CPU threads"><input inputMode="numeric" value={threads} onChange={(e) => setThreads(e.target.value)} placeholder="auto" /></Field>
        <Field label="Context size"><input inputMode="numeric" value={ctx} onChange={(e) => setCtx(e.target.value)} placeholder="8192" /></Field>
        <label className="check"><input type="checkbox" checked={paused} onChange={(e) => setPaused(e.target.checked)} /> Paused (new receipts wait)</label>
        <button className="primary" disabled={save.isPending}>Save</button>
      </div>
      {save.isSuccess && <p className="muted">Saved. Version {agent.settingsVersion + 1} will be picked up at the next heartbeat.</p>}
      <ErrorText error={save.error} />
    </form>
  );
}
