import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { BuildLine } from "../versions";
import { api, type Backup, type BackupError } from "../api";
import { ago, dateTime } from "../format";
import { NewButton, PageHead, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, Section, useAction } from "../ui";
import { PairingCode } from "./Agents";
import { t, tx } from "../t";

const releases = "https://github.com/trihta/ctrack/releases";
const days = [t("Monday"), t("Tuesday"), t("Wednesday"), t("Thursday"), t("Friday"), t("Saturday"), t("Sunday")];
const reasons: Record<BackupError, string> = {
  folder: t("the folder isn't there, can't be written to, or is on another computer and wasn't confirmed; run ctrack-backup status there"),
  space: t("not enough free space"),
  network: t("the download was interrupted"),
  checksum: t("the file arrived damaged and was discarded"),
  server: t("the server could not make the copy"),
  other: t("see the program's log on that computer"),
};

function size(bytes: number | null): string {
  if (bytes === null) return "";
  return bytes < 1_000_000 ? t("{0} KB", Math.max(1, Math.round(bytes / 1000))) : t("{0} MB", (bytes / 1_000_000).toFixed(1));
}

/** Computers that keep a copy of the person's data. */
export function Backups() {
  const list = useQuery({ queryKey: ["backups"], queryFn: () => api.get<Backup[]>("/api/backups"), refetchInterval: 15_000 });
  const [open, setOpen] = useState<"new" | { settings: string } | null>(null);
  const close = () => setOpen(null);
  const chosen = open && open !== "new" ? list.data?.find((b) => b.id === open.settings && !b.revokedAt) : undefined;

  return (
    <main className="page">
      <PageHead title={t("Agent - Backup")}><NewButton onClick={() => setOpen("new")}>{t("New computer")}</NewButton></PageHead>
      <Split id={open === "new" ? "new" : chosen?.id ?? ""} onClose={close} panel={open === "new" ? <PairForm onClose={close} /> : chosen && <SettingsForm backup={chosen} onClose={close} />}>
        <p className="muted">
          {t("A small program on your computer saves a full copy of your data there, by itself. Each copy holds your lists as tables, everything again with its links, and your receipt photos. It isn't encrypted: keep it in a folder only you can open.")}
        </p>
        <Section title={t("Computers")}>
          {list.isLoading ? <Loading /> : list.data?.length ? (
            <div className="cards wide-cards">{list.data.map((b) => <BackupCard key={b.id} backup={b} selected={b === chosen} onSettings={() => setOpen({ settings: b.id })} />)}</div>
          ) : <Empty>{t("No backups yet. Add a computer with New computer.")}</Empty>}
          <ErrorText error={list.error} />
        </Section>
      </Split>
    </main>
  );
}

function PairForm({ onClose }: { onClose: () => void }) {
  const [name, setName] = useState("");
  const pair = useAction((b: object) => api.post<{ code: string; expiresAt: string }>("/api/backups/pairing", b), []);
  return (
    <PanelForm title={t("New computer")} submit={t("Get pairing code")} onClose={onClose} pending={pair.isPending} error={pair.error} onSubmit={() => pair.mutate({ name: name || null })}
      after={pair.data && <PairingCode code={pair.data.code} expiresAt={pair.data.expiresAt} command={`ctrack-backup pair ${window.location.origin} ${pair.data.code}`} />}>
      <ol className="stack steps">
        <li>{tx("Download {0} for Windows or Linux from {1} and unpack it.", <code>{t("ctrack-backup")}</code>, <a href={releases} target="_blank" rel="noreferrer">{t("the releases page")}</a>)}</li>
        <li>{t("Get a pairing code here (valid 15 minutes) and run the command shown.")}</li>
        <li>{tx("Choose the folder and schedule under Settings of the computer. {0} keeps it running in the background.", <code>{t("ctrack-backup service install")}</code>)}</li>
      </ol>
      <div className="fields"><Field label={t("Name for this computer")} wide><input value={name} maxLength={100} onChange={(e) => setName(e.target.value)} placeholder={t("Home PC")} /></Field></div>
    </PanelForm>
  );
}

const schedule = (b: Backup) =>
  t("{0} at {1}, keeps the newest {2}{3}", b.every === "day" ? t("Every day") : b.every === "week" ? t("Every {0}", days[b.weekday - 1]) : t("Every month on the {0}.", b.monthDay), b.at, b.keepLast, b.keepMonths ? (b.keepMonths === 1 ? t(" and one a month for 1 month") : t(" and one a month for {0} months", b.keepMonths)) : "");

function BackupCard({ backup: b, selected, onSettings }: { backup: Backup; selected: boolean; onSettings: () => void }) {
  const now = useAction(() => api.post(`/api/backups/${b.id}/now`, {}), [["backups"]]);
  const revoke = useAction(() => api.post(`/api/backups/${b.id}/revoke`, {}), [["backups"]]);
  const remove = useAction(() => api.del(`/api/backups/${b.id}`), [["backups"]]);
  const failed = b.revokedAt ? undefined : b.runs[0]?.error;
  const waiting = b.requestedAt !== null && (b.runs[0] === undefined || b.runs[0].at < b.requestedAt);
  const [state, tone] = b.revokedAt ? [t("revoked"), "red"] : b.fit?.state === "needed" ? [t("update needed"), "red"] : b.paused ? [t("paused"), "amber"] : !b.folder ? [t("choose a folder"), "amber"] : failed ? [t("last backup failed"), "red"] : b.late ? [t("too old"), "red"]
    : !b.online ? [t("computer is off"), "amber"] : [t("working"), "green"];

  return (
    <div className={`card${selected ? " selected" : ""}`} role="group" aria-label={b.name}>
      <div className="row between">
        <h3><span className={`dot${b.online && !b.revokedAt ? " on" : ""}`} />{b.name}</h3>
        <span className={`chip ${tone}`}>{state}</span>
      </div>
      <span className="muted">
        {tx("{0} · last heard {1}", b.lastGoodAt ? t("Last copy {0}, {1}{2}", dateTime(b.lastGoodAt), size(b.lastGoodBytes), b.copies ? t(" · {0} copies kept", b.copies) : "") : t("No copy yet"), ago(b.lastHeartbeatAt))}
      </span>
      {!b.revokedAt && b.folder && <span className="muted small">{b.folder}<br />{schedule(b)}</span>}
      {!b.revokedAt && <BuildLine fit={b.fit} />}
      {failed && <p className="neg">{tx("The backup of {0} failed: {1}.", dateTime(b.runs[0].at), reasons[failed])}</p>}
      {!b.revokedAt && b.missingFiles > 0 && <p className="neg">{tx("The newest copy lacks {0} of your documents, because the server could not read them. Older copies are kept. Tell whoever runs the server.", b.missingFiles === 1 ? t("one file") : t("{0} files", b.missingFiles))}</p>}
      {b.late && !failed && b.fit?.state !== "needed" && <p className="neg">{t("The newest copy is older than your schedule allows. Is the computer on, and the program running?")}</p>}
      <div className="row bottom">
        {b.revokedAt
          ? <button type="button" className="small danger" disabled={remove.isPending} onClick={() => { if (window.confirm(t("Delete {0}? It disappears from this list with its history. The copies on that computer stay.", b.name))) remove.mutate(undefined); }}>{t("Delete")}</button>
          : <>
            <button type="button" className="small" onClick={onSettings}>{t("Settings")}</button>
            <button type="button" className="small" disabled={!b.folder || waiting || now.isPending} onClick={() => now.mutate(undefined)}>{waiting ? t("Waiting for the computer") : t("Back up now")}</button>
            <button type="button" className="small danger" disabled={revoke.isPending} onClick={() => { if (window.confirm(t("Revoke {0}? No more copies are made. Those already there stay.", b.name))) revoke.mutate(undefined); }}>{t("Revoke")}</button>
          </>}
      </div>
      <ErrorText error={now.error ?? revoke.error ?? remove.error} />
    </div>
  );
}

function SettingsForm({ backup: b, onClose }: { backup: Backup; onClose: () => void }) {
  const [form, setForm] = useState({
    name: b.name, folder: b.folder ?? "", every: b.every, weekday: b.weekday, monthDay: b.monthDay, at: b.at,
    keepLast: String(b.keepLast), keepMonths: String(b.keepMonths), paused: b.paused,
  });
  const set = (change: Partial<typeof form>) => setForm({ ...form, ...change });
  const save = useAction(() => api.put(`/api/backups/${b.id}`, { ...form, folder: form.folder || null, keepLast: Number(form.keepLast), keepMonths: Number(form.keepMonths) }), [["backups"]]);
  return (
    <PanelForm title={t("Settings, {0}", b.name)} onClose={onClose} pending={save.isPending} error={save.error} onSubmit={() => save.mutate(undefined, { onSuccess: onClose })}>
      <div className="fields">
        <Field label={t("Name")} wide><input value={form.name} maxLength={100} onChange={(e) => set({ name: e.target.value })} required /></Field>
        <Field label={t("Folder on that computer")} wide><input value={form.folder} maxLength={400} onChange={(e) => set({ folder: e.target.value })} placeholder={t("C:\\Backups or /home/ana/backups")} /></Field>
        <Field label={t("How often")}>
          <select value={form.every} onChange={(e) => set({ every: e.target.value as Backup["every"] })}>
            <option value="day">{t("Every day")}</option><option value="week">{t("Every week")}</option><option value="month">{t("Every month")}</option>
          </select>
        </Field>
        {form.every === "week" && (
          <Field label={t("On")}><select value={form.weekday} onChange={(e) => set({ weekday: Number(e.target.value) })}>{days.map((d, i) => <option key={d} value={i + 1}>{d}</option>)}</select></Field>
        )}
        {form.every === "month" && (
          <Field label={t("Day of the month")}><input type="number" min={1} max={28} value={form.monthDay} onChange={(e) => set({ monthDay: Number(e.target.value) })} required /></Field>
        )}
        <Field label={t("At")}><input type="time" value={form.at} onChange={(e) => set({ at: e.target.value })} required /></Field>
        <Field label={t("Newest copies to keep")}><input type="number" min={3} max={365} value={form.keepLast} onChange={(e) => set({ keepLast: e.target.value })} required /></Field>
        <Field label={t("Also one per month, for months")}><input type="number" min={0} max={120} value={form.keepMonths} onChange={(e) => set({ keepMonths: e.target.value })} required /></Field>
        <label className="check"><input type="checkbox" checked={form.paused} onChange={(e) => set({ paused: e.target.checked })} />{" "}{t("Paused")}</label>
      </div>
      <p className="muted small">
        {t("The copies go into a folder of their own there, \"{app} backups\". The program deletes only its own older copies, and always keeps the last week and one a month for three months. If the computer is off at that time, the backup is made when it is on again. The program picks up changes within a minute.")}
      </p>
    </PanelForm>
  );
}
