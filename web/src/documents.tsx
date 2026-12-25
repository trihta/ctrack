import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Doc, type DocStatus, type RecordLink } from "./api";
import { date, today } from "./format";
import { canPreview, OpenFile } from "./Preview";
import { useCommunities } from "./ui";
import { Icon } from "./icons";
import { t } from "./t";

export const useDocuments = (bin = false) =>
  useQuery({ queryKey: ["documents", bin ? "bin" : "all"], queryFn: () => api.get<Doc[]>(`/api/documents${bin ? "?bin=true" : ""}`) });
export const useDocStatus = () => useQuery({ queryKey: ["documents", "status"], queryFn: () => api.get<DocStatus>("/api/documents/status") });

export const fileUrl = (versionId: string, show = false) => `/api/document-versions/${versionId}/file${show ? "?show=true" : ""}`;

/** Takes the words out of a PDF and stores them for searching. Quietly: without them the document is only harder to find. */
export async function indexText(versionId: string, data: ArrayBuffer) {
  try { await api.put(`/api/document-versions/${versionId}/text`, { text: await (await import("./pdf")).textOf(data) }); } catch { /* another time */ }
}

export const size = (bytes: number) =>
  bytes < 1048576 ? t("{0} kB", Math.max(1, Math.round(bytes / 1024))) : t("{0} MB", (bytes / 1048576).toLocaleString(undefined, { maximumFractionDigits: 1 }));

export const closedText = {
  key: t("File storage is not available: the server has no encryption key for files. The server administrator can set it (docs/documents.md)."),
  backup: t("File storage is not available yet because server backups do not include files. It becomes available once a backup includes them or an administrator allows it."),
};

/** Where a document stands today: ended, something has to be done by now, or neither. */
export function standing(d: Pick<Doc, "validUntil" | "actBy" | "noticeDays">): { text: string; chip: string } | null {
  if (!d.validUntil) return null;
  if (d.validUntil < today()) return { text: t("Ended"), chip: "chip red" };
  if (d.noticeDays && d.actBy && d.actBy <= today()) return { text: t("Notice was due {0}", date(d.actBy)), chip: "chip amber" };
  return null;
}

/**
 * Sends files one after the other. A file that is refused doesn't stop the others; what went wrong is told per file.
 */
export function useUpload(target: { community?: string | null; kind?: RecordLink; record?: string } = {}) {
  const qc = useQueryClient();
  const [state, setState] = useState<{ done: number; of: number } | null>(null);
  const [errors, setErrors] = useState<string[]>([]);
  const send = async (files: File[]): Promise<string[]> => {
    if (state || files.length === 0) return [];
    const [ids, wrong]: [string[], string[]] = [[], []];
    const query = new URLSearchParams();
    if (target.community) query.set("community", target.community);
    if (target.kind && target.record) { query.set("kind", target.kind); query.set("record", target.record); }
    setErrors([]);
    for (const [i, file] of files.entries()) {
      setState({ done: i, of: files.length });
      try {
        const made = await api.upload<{ id: string; versionId: string }>(`/api/documents?${query}`, file);
        ids.push(made.id);
        if (/\.pdf$/i.test(file.name)) await indexText(made.versionId, await file.arrayBuffer());
      }
      catch (e) { wrong.push(`${file.name}: ${e instanceof Error ? e.message : t("could not be stored")}`); }
    }
    setState(null);
    setErrors(wrong);
    await qc.invalidateQueries({ queryKey: ["documents"] });
    return ids;
  };
  return { send, sending: state && t("Storing {0} of {1}…", state.done + 1, state.of), errors };
}

export function UploadErrors({ errors }: { errors: string[] }) {
  return errors.length === 0 ? null : <div className="error" role="alert">{errors.map((e) => <p key={e}>{e}</p>)}</div>;
}

/** Any kind of file, unlike the button for receipts. */
export function AddFiles({ label, onFiles, disabled, primary, multiple = true, className = "" }: { label: string; onFiles: (files: File[]) => void; disabled?: boolean; primary?: boolean; multiple?: boolean; className?: string }) {
  return (
    <label className={`btn filebtn${primary ? " primary" : ""}${disabled ? " disabled" : ""} ${className}`}>
      {label}
      <input type="file" multiple={multiple} disabled={disabled} onChange={(e) => { const files = Array.from(e.target.files ?? []); e.target.value = ""; onFiles(files); }} />
    </label>
  );
}

/** The documents of one record, with a button to add more. Has no form of its own, so it can stand inside one. */
export function Attached({ kind, id, community, brief }: { kind: RecordLink; id: string; community?: string | null; /** In a row of a list: a line of small text. */ brief?: boolean }) {
  const documents = useDocuments();
  const status = useDocStatus();
  const { data: communities } = useCommunities();
  const theirs = communities?.find((c) => c.id === community);
  // A viewer can't add anything to the community, so the file stays their own. The button says who will see it.
  const shared = theirs && theirs.myRole !== "viewer" ? theirs : null;
  const upload = useUpload({ kind, record: id, community: shared?.id });
  const here = (documents.data ?? []).filter((d) => d.links.some((l) => l.kind === kind && l.recordId === id));
  if (here.length === 0 && status.data?.closed !== null) return null;
  if (brief) return (
    <span className="files small" role="group" aria-label={t("Files")}>
      {here.map((d) => canPreview(d.contentType) ? <OpenFile key={d.id} className="btn linklike" label={d.title} file={{ versionId: d.versionId, contentType: d.contentType, title: d.title }} />
        : <a key={d.id} href={fileUrl(d.versionId)}>{d.title}</a>)}
      {status.data?.closed === null && <AddFiles label={upload.sending || (shared ? t("Add file, shared with {0}", shared.name) : t("Add file, only for me"))} disabled={!!upload.sending} onFiles={(f) => void upload.send(f)} className="linklike" />}
      <UploadErrors errors={upload.errors} />
    </span>
  );
  return (
    <div className="attached" role="group" aria-label={t("Documents")}>
      <div className="row between">
        <b><Icon name="documents" size={18} />{t("Documents")}{here.length > 0 && <span className="chip">{here.length}</span>}</b>
        {status.data?.closed === null && <AddFiles label={upload.sending || t("Add file")} disabled={!!upload.sending} onFiles={(f) => void upload.send(f)} className="small" />}
      </div>
      {status.data?.closed === null && <span className="muted small">{shared ? t("New files are shared with {0}.", shared.name) : t("New files are visible only to you.")}</span>}
      {here.map((d) => (
        <span key={d.id} className="row between file"><Link to={`/documents?open=${d.id}`}>{d.title}</Link><OpenFile className="btn small" label={t("Show")} file={{ versionId: d.versionId, contentType: d.contentType, title: d.title }} /></span>
      ))}
      <UploadErrors errors={upload.errors} />
    </div>
  );
}
