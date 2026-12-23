import { useQuery } from "@tanstack/react-query";
import { useEffect, useMemo, useRef, useState } from "react";
import { useSearchParams } from "react-router";
import { api, type Account, type Doc, type DocVersion, type Item, type Planned, type Project, type RecordLink } from "../api";
import { AddFiles, canShow, closedText, fileUrl, size, standing, UploadErrors, useDocStatus, useDocuments, useUpload } from "../documents";
import { addDays, date, dateTime } from "../format";
import { saveIn, startHome } from "../home";
import { Icon } from "../icons";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useCommunities, useDefaults, useHomeName } from "../ui";

type View = "all" | "expiring" | "bin";
const suggestedTypes = ["Contract", "Invoice", "Warranty", "Insurance", "Instructions", "Certificate", "Minutes"];
const kinds: Record<RecordLink, string> = { account: "Accounts", entry: "Entries", planned: "Planned costs", item: "Assets", project: "Projects" };
const keys = [["documents"]];

/** Contracts, invoices, warranties: files with what they are about and how long they hold. */
export function Documents({ view }: { view: View }) {
  const [params, setParams] = useSearchParams();
  const documents = useDocuments(view === "bin");
  const status = useDocStatus();
  const defaults = useDefaults();
  const communities = useCommunities();
  const home = useHomeName();
  const [text, setText] = useState("");
  const [type, setType] = useState("");
  const [over, setOver] = useState(false);
  const whose = params.get("whose") ?? "";
  const about = params.get("about") ?? "";
  const open = params.get("open");
  const set = (key: string, value: string | null) => setParams((p) => { if (value) p.set(key, value); else p.delete(key); return p; }, { replace: true });
  // New documents go where the filter looks, or to the user's default.
  const goesTo = communities.data?.find((c) => c.id === (whose === "me" ? null : whose || defaults.defaultCommunityId) && c.myRole !== "viewer");
  const upload = useUpload({ community: goesTo?.id });
  const here = useRef(true);
  useEffect(() => { here.current = true; return () => { here.current = false; }; }, []);
  // Whoever has gone elsewhere meanwhile is not called back.
  const add = async (files: File[]) => { const ids = await upload.send(files); if (ids.length === 1 && here.current) set("open", ids[0]); };

  const all = documents.data ?? [];
  const types = useMemo(() => [...new Set(all.map((d) => d.type).filter((t): t is string => !!t))].sort((a, b) => a.localeCompare(b)), [all]);
  const words = text.toLowerCase().split(/\s+/).filter(Boolean);
  const shown = all
    .filter((d) => (view !== "expiring" || d.validUntil !== null)
      && (!type || d.type === type) && (!whose || (whose === "me" ? !d.communityId : d.communityId === whose))
      && (!about || (about === "none" ? d.links.length === 0 : d.links.some((l) => l.kind === about)))
      && words.every((w) => [d.title, d.type, d.party, d.note, d.fileName, ...d.tags, ...d.links.map((l) => l.name)].some((x) => x?.toLowerCase().includes(w))))
    .sort((a, b) => (view === "expiring" ? (a.actBy ?? "").localeCompare(b.actBy ?? "") : 0));
  const filtered = !!(text || type || whose || about);
  const selected = all.find((d) => d.id === open);
  const canAdd = view === "all" && status.data?.closed === null;

  return (
    <main className="page">
      <div className="head">
        <h1>{view === "expiring" ? "Expiring documents" : view === "bin" ? "Bin" : "Documents"}</h1>
        {canAdd && <AddFiles label={upload.sending || "Add files"} primary disabled={!!upload.sending} onFiles={(f) => void add(f)} />}
      </div>
      {view === "all" && status.data?.closed && <p className="empty">{closedText[status.data.closed]}</p>}
      {view === "bin" && <p className="muted">Deleted documents stay here for 30 days. After that they are gone for good.</p>}
      <UploadErrors errors={upload.errors} />
      <ErrorText error={documents.error} />
      <div className="fields" role="search">
        <Field label="Search" wide><input type="search" value={text} onChange={(e) => setText(e.target.value)} placeholder="Title, other party, note, tag, file name" /></Field>
        {types.length > 0 && <Field label="Type"><select value={type} onChange={(e) => setType(e.target.value)}><option value="">All</option>{types.map((t) => <option key={t}>{t}</option>)}</select></Field>}
        {!!communities.data?.length && (
          <Field label="Belongs to"><select value={whose} onChange={(e) => set("whose", e.target.value)}><option value="">Everyone</option><option value="me">Only me</option>{communities.data.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}</select></Field>
        )}
        <Field label="About"><select value={about} onChange={(e) => set("about", e.target.value)}><option value="">Anything</option>{Object.entries(kinds).map(([k, v]) => <option key={k} value={k}>{v}</option>)}<option value="none">Nothing yet</option></select></Field>
      </div>
      <div className="split">
        <div className={`main${over ? " drop" : ""}`}
          onDragOver={(e) => { if (canAdd && e.dataTransfer.types.includes("Files")) { e.preventDefault(); setOver(true); } }}
          onDragLeave={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOver(false); }}
          onDrop={(e) => { setOver(false); if (canAdd) { e.preventDefault(); void add(Array.from(e.dataTransfer.files)); } }}>
          {documents.isLoading ? <Loading /> : shown.length ? (
            <div className="scroll">
              <table>
                <thead><tr><th>Title</th><th className="hide-sm">Type</th><th className="hide-sm">Belongs to</th><th className="hide-sm">About</th><th>Valid until</th><th className="hide-sm">{view === "bin" ? "Deleted" : "Changed"}</th></tr></thead>
                <tbody>
                  {shown.map((d) => {
                    const now = standing(d);
                    return (
                      <tr key={d.id} className={open === d.id ? "selected" : undefined}>
                        <td><button type="button" className="linklike" onClick={() => set("open", d.id)}><b>{d.title}</b></button>{d.party && <div className="muted small">{d.party}</div>}{d.tags.length > 0 && <div className="muted small">{d.tags.join(", ")}</div>}</td>
                        <td className="hide-sm muted">{d.type ?? "—"}</td>
                        <td className="hide-sm muted">{home(d)}</td>
                        <td className="hide-sm muted">{d.links.map((l) => l.name).join(", ") || "—"}</td>
                        <td>{date(d.validUntil)}{now && <span className={now.chip}>{now.text}</span>}{!now && d.noticeDays && d.actBy ? <div className="muted small">notice by {date(d.actBy)}</div> : null}</td>
                        <td className="hide-sm muted nowrap">{date(view === "bin" ? d.deletedAt : d.changedAt)}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          ) : <Empty>{filtered ? "No document matches these filters."
            : view === "bin" ? "The bin is empty."
            : view === "expiring" ? "No document has an end date. Give a contract, an insurance or a warranty one, and it appears here."
            : canAdd ? "No documents yet. Drop files here, or choose Add files." : "No documents yet."}</Empty>}
          {canAdd && <p className="muted small">New files are {goesTo ? <>shared with <b>{goesTo.name}</b></> : <><b>only for you</b></>}. You can change that for each document{(communities.data?.length ?? 0) > 0 && ", or choose under Belongs to before you add them"}.</p>}
          {view === "all" && status.data && <p className="muted small">You use {size(status.data.usedBytes)} of {size(status.data.quotaBytes)}. A file can have up to {size(status.data.maxFileBytes)}.</p>}
        </div>
        {selected && (view === "bin" ? <Binned key={selected.id} doc={selected} onClose={() => set("open", null)} /> : <DocumentPanel key={selected.id} doc={selected} types={types} onClose={() => set("open", null)} />)}
      </div>
    </main>
  );
}

function PanelHead({ title, onClose }: { title: string; onClose: () => void }) {
  return <div className="head"><h3>{title}</h3><button type="button" className="icon" aria-label="Close" onClick={onClose}><Icon name="close" size={18} /></button></div>;
}

function Binned({ doc, onClose }: { doc: Doc; onClose: () => void }) {
  const restore = useAction(() => api.post(`/api/documents/${doc.id}/restore`), keys);
  const remove = useAction(() => api.del(`/api/documents/${doc.id}?forGood=true`), keys);
  return (
    <div className="card panel" role="group" aria-label={doc.title}>
      <PanelHead title={doc.title} onClose={onClose} />
      <p className="muted">Deleted {date(doc.deletedAt)}. Gone for good on {date(addDays(doc.deletedAt!.slice(0, 10), 30))}.</p>
      <div className="row">
        <button className="primary" disabled={restore.isPending} onClick={() => restore.mutate(undefined, { onSuccess: onClose })}>Put back</button>
        <button className="danger" disabled={remove.isPending} onClick={() => window.confirm(`Delete ${doc.title} with all its versions? This can't be undone.`) && remove.mutate(undefined, { onSuccess: onClose })}>Delete for good</button>
      </div>
      <ErrorText error={restore.error ?? remove.error} />
    </div>
  );
}

function DocumentPanel({ doc, types, onClose }: { doc: Doc; types: string[]; onClose: () => void }) {
  const detail = useQuery({ queryKey: ["documents", "one", doc.id], queryFn: () => api.get<{ versions: DocVersion[] }>(`/api/documents/${doc.id}`) });
  const status = useDocStatus();
  const [title, setTitle] = useState(doc.title);
  const [type, setType] = useState(doc.type ?? "");
  const [party, setParty] = useState(doc.party ?? "");
  const [from, setFrom] = useState(doc.validFrom ?? "");
  const [until, setUntil] = useState(doc.validUntil ?? "");
  const [notice, setNotice] = useState(doc.noticeDays?.toString() ?? "");
  const [tags, setTags] = useState(doc.tags.join(", "));
  const [note, setNote] = useState(doc.note ?? "");
  const [community, setCommunity] = useState(startHome(doc, null));
  const [wrong, setWrong] = useState("");
  const save = useAction((b: object) => saveIn("document", `/api/documents/${doc.id}`, doc.id, b, community, doc), keys);
  const bin = useAction(() => api.del(`/api/documents/${doc.id}`), keys);
  const version = useAction((f: File) => api.upload(`/api/documents/${doc.id}/versions`, f), keys);
  const unlink = useAction((link: string) => api.del(`/api/documents/${doc.id}/links/${link}`), keys);
  const readOnly = !doc.canEdit;

  return (
    <form className="card panel" aria-label={doc.title} onSubmit={(e) => {
      e.preventDefault();
      const noticeDays = notice.trim() ? Number(notice) : null;
      if (noticeDays !== null && !(Number.isInteger(noticeDays) && noticeDays >= 0 && noticeDays <= 3650)) return setWrong("The notice is a number of days, like 30");
      if (from && until && until < from) return setWrong("The end is before the start");
      setWrong("");
      save.mutate({ title, type: type || null, party: party || null, note: note || null, tags: tags.split(","), validFrom: from || null, validUntil: until || null, noticeDays }, { onSuccess: onClose });
    }}>
      <PanelHead title={doc.title} onClose={onClose} />
      {doc.contentType.startsWith("image/") && canShow(doc.contentType) && <img className="receipt-img" src={fileUrl(doc.versionId, true)} alt={`Preview of ${doc.title}`} />}
      <div className="row">
        {canShow(doc.contentType) && <a className="btn small" href={fileUrl(doc.versionId, true)} target="_blank" rel="noopener">Open</a>}
        <a className="btn small" href={fileUrl(doc.versionId)}>Download</a>
        {doc.canEdit && status.data?.closed === null && <AddFiles label={version.isPending ? "Storing…" : "New version"} multiple={false} className="small" disabled={version.isPending} onFiles={([f]) => f && version.mutate(f)} />}
      </div>
      <ErrorText error={version.error} />
      <fieldset className="plain" disabled={readOnly}>
        <div className="fields">
          <Field label="Title" wide><input value={title} onChange={(e) => setTitle(e.target.value)} maxLength={200} required /></Field>
          <Field label="Type"><input list="document-types" value={type} onChange={(e) => setType(e.target.value)} maxLength={60} placeholder="Contract, invoice…" /></Field>
          <Field label="Other party"><input value={party} onChange={(e) => setParty(e.target.value)} maxLength={200} placeholder="Insurance company" /></Field>
          <Field label="Valid from"><input type="date" value={from} onChange={(e) => setFrom(e.target.value)} /></Field>
          <Field label="Valid until"><input type="date" value={until} onChange={(e) => setUntil(e.target.value)} /></Field>
          {until && <Field label="Notice, days before the end"><input inputMode="numeric" value={notice} onChange={(e) => setNotice(e.target.value)} placeholder="None" /></Field>}
          <Field label="Tags, separated by commas" wide><input value={tags} onChange={(e) => setTags(e.target.value)} /></Field>
          <ShareSelect value={community} onChange={setCommunity} record={doc} />
          <Field label="Note" wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} maxLength={5000} /></Field>
        </div>
      </fieldset>
      <datalist id="document-types">{[...new Set([...types, ...suggestedTypes])].map((t) => <option key={t} value={t} />)}</datalist>
      <div className="row">
        {!readOnly && <button className="primary" disabled={save.isPending}>Save</button>}
        {doc.canDelete && <button type="button" className="danger" disabled={bin.isPending} onClick={() => bin.mutate(undefined, { onSuccess: onClose })}>Move to bin</button>}
      </div>
      {wrong && <p className="error">{wrong}</p>}
      <ErrorText error={save.error ?? bin.error} />

      <h3>About</h3>
      {doc.links.map((l) => (
        <div key={l.id} className="row"><span>{l.name} <span className="muted small">{kinds[l.kind]}{l.on ? `, ${date(l.on)}` : ""}</span></span>
          {doc.canEdit && <button type="button" className="icon" aria-label={`Detach from ${l.name}`} disabled={unlink.isPending} onClick={() => unlink.mutate(l.id)}><Icon name="close" size={16} /></button>}</div>
      ))}
      {doc.canEdit && <LinkTo doc={doc} />}
      <ErrorText error={unlink.error} />

      {(detail.data?.versions.length ?? 0) > 1 && (
        <>
          <h3>Versions</h3>
          <div className="list">
            {detail.data!.versions.map((v) => (
              <div key={v.id}><span>{v.no}. {v.fileName}<br /><span className="muted small">{dateTime(v.createdAt)}{v.addedBy ? `, ${v.addedBy}` : ""}, {size(v.bytes)}</span></span><a href={fileUrl(v.id, canShow(v.contentType))} target="_blank" rel="noopener">{canShow(v.contentType) ? "Open" : "Download"}</a></div>
            ))}
          </div>
        </>
      )}
      <p className="muted small">Added {date(doc.createdAt)} as {doc.fileName}, {size(doc.bytes)}</p>
    </form>
  );
}

/** Attaches the document to a record. Entries are attached from the ledger, where they can be found. */
function LinkTo({ doc }: { doc: Doc }) {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  const planned = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  const projects = useQuery({ queryKey: ["projects"], queryFn: () => api.get<Project[]>("/api/projects") });
  const link = useAction(([kind, recordId]: string[]) => api.post(`/api/documents/${doc.id}/links`, { kind, recordId }), keys);
  const groups: [RecordLink, { id: string; name: string }[] | undefined][] = [["account", accounts.data], ["item", items.data], ["planned", planned.data], ["project", projects.data]];
  return (
    <>
      <Field label="Attach to">
        <select value="" disabled={link.isPending} onChange={(e) => e.target.value && link.mutate(e.target.value.split(":"))}>
          <option value="">Choose…</option>
          {groups.map(([kind, rows]) => {
            const free = (rows ?? []).filter((r) => !doc.links.some((l) => l.recordId === r.id));
            return free.length > 0 && <optgroup key={kind} label={kinds[kind]}>{free.map((r) => <option key={r.id} value={`${kind}:${r.id}`}>{r.name}</option>)}</optgroup>;
          })}
        </select>
      </Field>
      <ErrorText error={link.error} />
    </>
  );
}
