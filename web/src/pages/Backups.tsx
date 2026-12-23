import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { BuildLine } from "../versions";
import { api, type Backup, type BackupError } from "../api";
import { ago, dateTime } from "../format";
import { Empty, ErrorText, Field, Loading, Section, useAction } from "../ui";

const releases = "https://github.com/trihta/ctrack/releases";
const days = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
const reasons: Record<BackupError, string> = {
  folder: "the folder isn't there, can't be written to, or is on another computer and wasn't confirmed; run ctrack-backup status there",
  space: "not enough free space",
  network: "the download was interrupted",
  checksum: "the file arrived damaged and was discarded",
  server: "the server could not make the copy",
  other: "see the program's log on that computer",
};

function size(bytes: number | null): string {
  if (bytes === null) return "";
  return bytes < 1_000_000 ? `${Math.max(1, Math.round(bytes / 1000))} KB` : `${(bytes / 1_000_000).toFixed(1)} MB`;
}

export function Backups() {
  const list = useQuery({ queryKey: ["backups"], queryFn: () => api.get<Backup[]>("/api/backups"), refetchInterval: 15_000 });
  const [name, setName] = useState("");
  const [pairing, setPairing] = useState<{ code: string; expiresAt: string } | null>(null);
  const pair = useAction((b: object) => api.post<{ code: string; expiresAt: string }>("/api/backups/pairing", b), []);

  return (
    <main className="page">
      <h1>Backups</h1>
      <p className="muted">
        A small program on your computer saves a full copy of your data there, by itself. Each copy holds your lists as tables, everything again with its links, and your receipt
        photos. It isn't encrypted: keep it in a folder only you can open.
      </p>

      <Section title="Computers">
        {list.isLoading ? <Loading /> : list.data?.length ? (
          <div className="stack">{list.data.map((b) => <BackupCard key={b.id} backup={b} />)}</div>
        ) : <Empty>No backups yet. Connect a computer below.</Empty>}
        <ErrorText error={list.error} />
      </Section>

      <Section title="Connect a computer">
        <ol className="stack" style={{ paddingLeft: 20, margin: 0 }}>
          <li>Download <code>ctrack-backup</code> for Windows or Linux from <a href={releases} target="_blank" rel="noreferrer">the releases page</a> and unpack it.</li>
          <li>Get a pairing code here (valid 15 minutes) and run the command shown.</li>
          <li>Choose the folder and schedule above. <code>ctrack-backup service install</code> keeps it running in the background.</li>
        </ol>
        <form className="fields" onSubmit={(e) => { e.preventDefault(); pair.mutate({ name: name || null }, { onSuccess: (r) => setPairing(r) }); }}>
          <Field label="Name for this computer" wide><input value={name} maxLength={100} onChange={(e) => setName(e.target.value)} placeholder="Home PC" /></Field>
          <button className="primary" disabled={pair.isPending}>Get pairing code</button>
        </form>
        <ErrorText error={pair.error} />
        {pairing && (
          <div className="card">
            <span className="muted">Pairing code, valid until {dateTime(pairing.expiresAt)}</span>
            <div className="code">{pairing.code}</div>
            <pre className="cmd">{`ctrack-backup pair ${window.location.origin} ${pairing.code}`}</pre>
          </div>
        )}
      </Section>
    </main>
  );
}

function BackupCard({ backup: b }: { backup: Backup }) {
  const [form, setForm] = useState({
    name: b.name, folder: b.folder ?? "", every: b.every, weekday: b.weekday, monthDay: b.monthDay, at: b.at,
    keepLast: String(b.keepLast), keepMonths: String(b.keepMonths), paused: b.paused,
  });
  const set = (change: Partial<typeof form>) => setForm({ ...form, ...change });
  const save = useAction(() => api.put(`/api/backups/${b.id}`, { ...form, folder: form.folder || null, keepLast: Number(form.keepLast), keepMonths: Number(form.keepMonths) }), [["backups"]]);
  const now = useAction(() => api.post(`/api/backups/${b.id}/now`, {}), [["backups"]]);
  const revoke = useAction(() => api.post(`/api/backups/${b.id}/revoke`, {}), [["backups"]]);
  const failed = b.runs[0]?.error;
  const waiting = b.requestedAt !== null && (b.runs[0] === undefined || b.runs[0].at < b.requestedAt);
  const [state, tone] = b.paused ? ["paused", "amber"] : !b.folder ? ["choose a folder", "amber"] : failed ? ["last backup failed", "red"] : b.late ? ["too old", "red"]
    : !b.online ? ["computer is off", "amber"] : ["working", "green"];

  return (
    <div className="card">
      <div className="row" style={{ justifyContent: "space-between" }}>
        <h3><span className={`dot${b.online ? " on" : ""}`} />{b.name}</h3>
        <span className={`chip ${tone}`}>{state}</span>
      </div>
      <span className="muted">
        {b.lastGoodAt ? `Last copy ${dateTime(b.lastGoodAt)}, ${size(b.lastGoodBytes)}${b.copies ? ` · ${b.copies} copies kept` : ""}` : "No copy yet"} · last heard {ago(b.lastHeartbeatAt)}
      </span>
      <BuildLine fit={b.fit} />
      {failed && <p className="neg">The backup of {dateTime(b.runs[0].at)} failed: {reasons[failed]}.</p>}
      {b.missingFiles > 0 && <p className="neg">The newest copy lacks {b.missingFiles === 1 ? "one file" : `${b.missingFiles} files`} of your documents, because the server could not read them. Older copies are kept. Tell whoever runs the server.</p>}
      {b.late && !failed && <p className="neg">The newest copy is older than your schedule allows. Is the computer on, and the program running?</p>}
      <form className="stack" aria-label={`Settings of ${b.name}`} onSubmit={(e) => { e.preventDefault(); save.mutate(undefined); }}>
        <div className="fields">
          <Field label="Name"><input value={form.name} maxLength={100} onChange={(e) => set({ name: e.target.value })} required /></Field>
          <Field label="Folder on that computer" wide><input value={form.folder} maxLength={400} onChange={(e) => set({ folder: e.target.value })} placeholder="C:\Backups or /home/ana/backups" /></Field>
        </div>
        <div className="fields">
          <Field label="How often">
            <select value={form.every} onChange={(e) => set({ every: e.target.value as Backup["every"] })}>
              <option value="day">Every day</option><option value="week">Every week</option><option value="month">Every month</option>
            </select>
          </Field>
          {form.every === "week" && (
            <Field label="On"><select value={form.weekday} onChange={(e) => set({ weekday: Number(e.target.value) })}>{days.map((d, i) => <option key={d} value={i + 1}>{d}</option>)}</select></Field>
          )}
          {form.every === "month" && (
            <Field label="Day of the month"><input type="number" min={1} max={28} value={form.monthDay} onChange={(e) => set({ monthDay: Number(e.target.value) })} required /></Field>
          )}
          <Field label="At"><input type="time" value={form.at} onChange={(e) => set({ at: e.target.value })} required /></Field>
          <Field label="Newest copies to keep"><input type="number" min={3} max={365} value={form.keepLast} onChange={(e) => set({ keepLast: e.target.value })} required /></Field>
          <Field label="Also one per month, for months"><input type="number" min={0} max={120} value={form.keepMonths} onChange={(e) => set({ keepMonths: e.target.value })} required /></Field>
        </div>
        <label className="check"><input type="checkbox" checked={form.paused} onChange={(e) => set({ paused: e.target.checked })} /> Paused</label>
        <p className="muted small">
          The copies go into a folder of their own there, "cTrack backups". The program deletes only its own older copies, and always keeps the last week and one a month for three months. If the computer is off at that time, the backup is made
          when it is on again.
        </p>
        <div className="row">
          <button className="primary" disabled={save.isPending}>Save</button>
          <button type="button" disabled={!b.folder || waiting || now.isPending} onClick={() => now.mutate(undefined)}>{waiting ? "Waiting for the computer" : "Back up now"}</button>
          <button type="button" className="danger" onClick={() => { if (window.confirm(`Disconnect ${b.name}? No more copies are made. Those already there stay.`)) revoke.mutate(undefined); }}>Disconnect</button>
        </div>
        {save.isSuccess && <p className="muted">Saved. The program picks it up within a minute.</p>}
        <ErrorText error={save.error ?? now.error ?? revoke.error} />
      </form>
    </div>
  );
}
