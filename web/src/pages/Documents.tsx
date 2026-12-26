import { Choose } from "../Choose";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useMemo, useRef, useState } from "react";
import { Link, useSearchParams } from "react-router";
import { api, type Account, type Doc, type DocVersion, type Item, type Planned, type Project, type RecordLink } from "../api";
import { AddFiles, closedText, indexText, fileUrl, size, standing, UploadErrors, useDocStatus, useDocuments, useUpload } from "../documents";
import { addDays, date, dateTime } from "../format";
import { saveIn, startHome } from "../home";
import { Icon } from "../icons";
import { Pager, usePages } from "../paging";
import { PageHead, PanelCard, PanelForm, Split } from "../panel";
import { canPreview, isPage, OpenFile, Preview } from "../Preview";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useCommunities, useDefaults, useHomeName } from "../ui";
import { t, tx } from "../t";

type View = "all" | "expiring" | "receipts" | "bin";
const heads: Record<View, string> = { all: t("Documents"), expiring: t("Expiring documents"), receipts: t("Receipts"), bin: t("Bin") };
const none: Doc[] = [];
const suggestedTypes = [t("Contract"), t("Invoice"), t("Warranty"), t("Insurance"), t("Instructions"), t("Certificate"), t("Minutes")];
const kinds: Record<RecordLink, string> = { account: t("Accounts"), entry: t("Entries"), planned: t("Planned costs"), item: t("Assets"), project: t("Projects"), "project-line": t("Project lines"), offer: t("Offers") };
/** What a line or an offer is about is its project. */
const subject = (kind: RecordLink) => (kind === "project-line" || kind === "offer" ? "project" : kind);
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

  const every = documents.data ?? none;
  // Receipts have their own list. One with an end date, like a warranty, still shows among what expires.
  const all = useMemo(() => every.filter((d) => view === "bin" || view === "expiring" || (view === "receipts") === (d.source === "receipt")), [every, view]);
  const { inside, complete } = useInside(text, view !== "bin");
  useIndex(every, status.data?.closed === null);
  const types = useMemo(() => [...new Set(all.map((d) => d.type).filter((t): t is string => !!t))].sort((a, b) => a.localeCompare(b)), [all]);
  const words = text.toLowerCase().split(/\s+/).filter(Boolean);
  const matches = (d: Doc) => inside.has(d.id) || words.every((w) => [d.title, d.type, d.party, d.note, d.fileName, ...d.tags, ...d.links.map((l) => l.name)].some((x) => x?.toLowerCase().includes(w)));
  const alsoReceipts = view === "all" && words.length > 0 ? every.filter((d) => d.source === "receipt" && matches(d)).length : 0;
  const shown = all
    .filter((d) => (view !== "expiring" || d.validUntil !== null)
      && (!type || d.type === type) && (!whose || (whose === "me" ? !d.communityId : d.communityId === whose))
      && (!about || (about === "none" ? d.links.length === 0 : d.links.some((l) => subject(l.kind) === about)))
      && matches(d))
    .sort((a, b) => (view === "expiring" ? (a.actBy ?? "").localeCompare(b.actBy ?? "") : 0));
  const filtered = !!(text || type || whose || about);
  const selected = every.find((d) => d.id === open);
  const close = () => set("open", null);
  const { shown: page, pages } = usePages(shown, [view, text, type, whose, about].join("|"));
  const canAdd = view === "all" && status.data?.closed === null;

  return (
    <main className="page">
      <PageHead title={heads[view]}>
        {canAdd && <>
          <Link className="btn" to={`/documents/page/new${goesTo ? `?community=${goesTo.id}` : ""}`}><Icon name="page" size={18} />{t("New page")}</Link>
          <AddFiles label={upload.sending || t("Add files")} primary disabled={!!upload.sending} onFiles={(f) => void add(f)} />
        </>}
      </PageHead>
      <Split id={selected?.id ?? ""} onClose={close} panel={selected && (view === "bin" ? <Binned key={selected.id} doc={selected} onClose={close} /> : <DocumentPanel key={selected.id} doc={selected} types={types} onClose={close} />)}>
      {view === "all" && status.data?.closed && <p className="empty">{closedText[status.data.closed]}</p>}
      {view === "receipts" && <p className="muted">{t("Receipt photos you have selected to keep. They are not included in the main list, but a search there indicates matching receipts.")}</p>}
      {view === "bin" && <p className="muted">{t("Deleted documents are kept here for 30 days and are then permanently deleted.")}</p>}
      <UploadErrors errors={upload.errors} />
      <ErrorText error={documents.error} />
      <div className="fields" role="search">
        <Field label={t("Search")} wide><input type="search" value={text} onChange={(e) => setText(e.target.value)} placeholder={t("Title, other party, tag, or words in the file")} /></Field>
        {types.length > 0 && <Field label={t("Type")}><select value={type} onChange={(e) => setType(e.target.value)}><option value="">{t("All")}</option>{types.map((t) => <option key={t}>{t}</option>)}</select></Field>}
        {!!communities.data?.length && (
          <Field label={t("Belongs to")}><select value={whose} onChange={(e) => set("whose", e.target.value)}><option value="">{t("Everyone")}</option><option value="me">{t("Only me")}</option>{communities.data.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}</select></Field>
        )}
        <Field label={t("About")}><select value={about} onChange={(e) => set("about", e.target.value)}><option value="">{t("Anything")}</option>{Object.entries(kinds).filter(([k]) => subject(k as RecordLink) === k).map(([k, v]) => <option key={k} value={k}>{v}</option>)}<option value="none">{t("Not assigned")}</option></select></Field>
      </div>
        <div className={`section${over ? " drop" : ""}`}
          onDragOver={(e) => { if (canAdd && e.dataTransfer.types.includes("Files")) { e.preventDefault(); setOver(true); } }}
          onDragLeave={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOver(false); }}
          onDrop={(e) => { setOver(false); if (canAdd) { e.preventDefault(); void add(Array.from(e.dataTransfer.files)); } }}>
          {documents.isLoading ? <Loading /> : shown.length ? (<>
            <div className="scroll">
              <table>
                <thead><tr><th>{t("Title")}</th><th className="hide-sm">{t("Type")}</th><th className="hide-sm">{t("Belongs to")}</th><th className="hide-sm">{t("About")}</th><th>{t("Valid until")}</th><th className="hide-sm">{view === "bin" ? t("Deleted") : t("Changed")}</th></tr></thead>
                <tbody>
                  {page.map((d) => {
                    const now = standing(d);
                    return (
                      <tr key={d.id} className={open === d.id ? "selected" : undefined}>
                        <td><button type="button" className="linklike" onClick={() => set("open", d.id)}><b>{d.title}</b></button>{inside.get(d.id) && <div className="muted small">{inside.get(d.id)}</div>}{d.party && <div className="muted small">{d.party}</div>}{d.tags.length > 0 && <div className="muted small">{d.tags.join(", ")}</div>}</td>
                        <td className="hide-sm muted">{d.type ?? "—"}</td>
                        <td className="hide-sm muted">{home(d)}</td>
                        <td className="hide-sm muted">{d.links.map((l) => l.name).join(", ") || "—"}</td>
                        <td>{date(d.validUntil)}{now && <span className={now.chip}>{now.text}</span>}{!now && d.noticeDays && d.actBy ? <div className="muted small">{tx("notice by {0}", date(d.actBy))}</div> : null}</td>
                        <td className="hide-sm muted nowrap">{date(view === "bin" ? d.deletedAt : d.changedAt)}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
            <Pager pages={pages} of="documents" />
          </>) : <Empty>{filtered ? t("No document matches these filters.")
            : view === "bin" ? t("The bin is empty.")
            : view === "receipts" ? t("No receipts kept yet. When you add a scanned receipt to the ledger, you can choose to keep its photo.")
            : view === "expiring" ? t("No documents with an end date. Set an end date for a contract, an insurance policy or a warranty to display it here.")
            : canAdd ? t("No documents yet. Drag files here or select Add files.") : t("No documents yet.")}</Empty>}
          {!complete && <p className="muted small">{t("The contents of some files were not searched because the volume of text is too large. The newest files were searched first. Titles, tags and the other party were searched completely.")}</p>}
          {alsoReceipts > 0 && <p><Link to="/documents/receipts">{alsoReceipts === 1 ? t("One receipt also matches") : t("{0} receipts also match", alsoReceipts)}</Link></p>}
          {canAdd && <p className="muted small">{tx("New files are {0}. You can change this for each document{1}.", goesTo ? <>{tx("shared with {0}", <b>{goesTo.name}</b>)}</> : <><b>{t("only for you")}</b></>, (communities.data?.length ?? 0) > 0 && t(", or select an owner under Belongs to before adding them"))}</p>}
          {view === "all" && status.data && <p className="muted small">{tx("Storage used: {0} of {1}. Maximum file size: {2}.", size(status.data.usedBytes), size(status.data.quotaBytes), size(status.data.maxFileBytes))}</p>}
        </div>
      </Split>
    </main>
  );
}

/** Which documents have the words inside, with the words around them. Asked when typing pauses. */
function useInside(text: string, on: boolean): { inside: Map<string, string>; complete: boolean } {
  const [asked, setAsked] = useState("");
  useEffect(() => { const wait = setTimeout(() => setAsked(text.trim()), 350); return () => clearTimeout(wait); }, [text]);
  const { data } = useQuery({
    queryKey: ["documents", "inside", asked], enabled: on && asked.length >= 2, gcTime: 60_000,
    queryFn: () => api.searchDocuments(asked),
  });
  const now = asked.length >= 2 && asked === text.trim() ? data : undefined;
  const inside = useMemo(() => new Map(now?.found.map((x) => [x.id, x.around])), [now]);
  return { inside, complete: now?.complete ?? true };
}

/** PDFs stored before, or from elsewhere, get their words read while this page is open: one after the other, each once. */
function useIndex(documents: Doc[], on: boolean) {
  const qc = useQueryClient();
  const tried = useRef(new Set<string>());
  useEffect(() => {
    if (!on) return;
    let gone = false;
    void (async () => {
      let done = 0;
      for (const d of documents) {
        if (gone) return;
        if (!d.textMissing || !d.canEdit || d.contentType !== "application/pdf" || tried.current.has(d.versionId)) continue;
        tried.current.add(d.versionId);
        const r = await fetch(fileUrl(d.versionId), { credentials: "same-origin" }).catch(() => null);
        if (r?.ok) { await indexText(d.versionId, await r.arrayBuffer()); done++; }
      }
      if (done > 0) void qc.invalidateQueries({ queryKey: ["documents", "inside"] });
    })();
    return () => { gone = true; };
  }, [documents, on, qc]);
}

function Binned({ doc, onClose }: { doc: Doc; onClose: () => void }) {
  const restore = useAction(() => api.post(`/api/documents/${doc.id}/restore`), keys);
  const remove = useAction(() => api.del(`/api/documents/${doc.id}?forGood=true`), keys);
  return (
    <PanelCard title={doc.title} label={doc.title} onClose={onClose}>
      <p className="muted">{tx("Deleted {0}. Permanent deletion on {1}.", date(doc.deletedAt), date(addDays(doc.deletedAt!.slice(0, 10), 30)))}</p>
      <div className="row">
        <button className="primary" disabled={restore.isPending} onClick={() => restore.mutate(undefined, { onSuccess: onClose })}>{t("Restore")}</button>
        <button className="danger" disabled={remove.isPending} onClick={() => window.confirm(t("Permanently delete {0} and all its versions? This action cannot be undone.", doc.title)) && remove.mutate(undefined, { onSuccess: onClose })}>{t("Delete permanently")}</button>
      </div>
      <ErrorText error={restore.error ?? remove.error} />
    </PanelCard>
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
  const version = useAction(async (f: File) => {
    const made = await api.upload<{ versionId: string }>(`/api/documents/${doc.id}/versions`, f);
    if (/\.pdf$/i.test(f.name)) await indexText(made.versionId, await f.arrayBuffer());
  }, keys);
  const file = { versionId: doc.versionId, contentType: doc.contentType, title: doc.title };
  const unlink = useAction((link: string) => api.del(`/api/documents/${doc.id}/links/${link}`), keys);
  const readOnly = !doc.canEdit;
  const versions = usePages(detail.data?.versions ?? []);
  const after = (
    <>
      <h3>{t("About")}</h3>
      {doc.links.map((l) => (
        <div key={l.id} className="row"><span>{l.name} <span className="muted small">{kinds[l.kind]}{l.on ? `, ${date(l.on)}` : ""}</span></span>
          {doc.canEdit && <button type="button" className="icon" aria-label={t("Detach from {0}", l.name)} disabled={unlink.isPending} onClick={() => unlink.mutate(l.id)}><Icon name="close" size={16} /></button>}</div>
      ))}
      {doc.canEdit && <LinkTo doc={doc} />}
      <ErrorText error={unlink.error} />

      {(detail.data?.versions.length ?? 0) > 1 && (
        <>
          <h3>{t("Versions")}</h3>
          <div className="list">
            {versions.shown.map((v) => (
              <div key={v.id}><span>{v.no}. {v.fileName}<br /><span className="muted small">{dateTime(v.createdAt)}{v.addedBy ? `, ${v.addedBy}` : ""}, {size(v.bytes)}</span></span><OpenFile file={{ versionId: v.id, contentType: v.contentType, title: t("{0}, version {1}", doc.title, v.no) }} /></div>
            ))}
          </div>
          <Pager pages={versions.pages} of="versions" />
        </>
      )}
      <p className="muted small">{tx("Added {0} as {1}, {2}", date(doc.createdAt), doc.fileName, size(doc.bytes))}</p>
    </>
  );

  return (
    <PanelForm title={doc.title} submit={readOnly ? null : t("Save")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error ?? bin.error} deleting={bin.isPending} deleteLabel={t("Move to bin")}
      onDelete={doc.canDelete ? () => bin.mutate(undefined, { onSuccess: onClose }) : undefined} after={after} onSubmit={() => {
      const noticeDays = notice.trim() ? Number(notice) : null;
      if (noticeDays !== null && !(Number.isInteger(noticeDays) && noticeDays >= 0 && noticeDays <= 3650)) return setWrong(t("Enter the notice period in days, e.g. 30"));
      if (from && until && until < from) return setWrong(t("The end is before the start"));
      setWrong("");
      save.mutate({ title, type: type || null, party: party || null, note: note || null, tags: tags.split(","), validFrom: from || null, validUntil: until || null, noticeDays }, { onSuccess: onClose });
    }}>
      {canPreview(doc.contentType) && <Preview file={file} brief />}
      <div className="row">
        {canPreview(doc.contentType) && <OpenFile file={file} />}
        {isPage(doc.contentType) && doc.canEdit && <Link className="btn small" to={`/documents/page/${doc.id}`}>{t("Edit text")}</Link>}
        <a className="btn small" href={fileUrl(doc.versionId)}>{t("Download")}</a>
        {doc.canEdit && !isPage(doc.contentType) && status.data?.closed === null && <AddFiles label={version.isPending ? t("Storing…") : t("New version")} multiple={false} className="small" disabled={version.isPending} onFiles={([f]) => f && version.mutate(f)} />}
      </div>
      <ErrorText error={version.error} />
      <fieldset className="plain" disabled={readOnly}>
        <div className="fields">
          <Field label={t("Title")} wide><input value={title} onChange={(e) => setTitle(e.target.value)} maxLength={200} required /></Field>
          <Field label={t("Type")}><input list="document-types" value={type} onChange={(e) => setType(e.target.value)} maxLength={60} placeholder={t("Contract, invoice…")} /></Field>
          <Field label={t("Other party")}><input value={party} onChange={(e) => setParty(e.target.value)} maxLength={200} placeholder={t("Insurance company")} /></Field>
          <Field label={t("Valid from")}><input type="date" value={from} onChange={(e) => setFrom(e.target.value)} /></Field>
          <Field label={t("Valid until")}><input type="date" value={until} onChange={(e) => setUntil(e.target.value)} /></Field>
          {until && <Field label={t("Notice, days before the end")}><input inputMode="numeric" value={notice} onChange={(e) => setNotice(e.target.value)} placeholder={t("None")} /></Field>}
          <Field label={t("Tags, separated by commas")} wide><input value={tags} onChange={(e) => setTags(e.target.value)} /></Field>
          <ShareSelect value={community} onChange={setCommunity} record={doc} />
          <Field label={t("Note")} wide><textarea rows={2} value={note} onChange={(e) => setNote(e.target.value)} maxLength={5000} /></Field>
        </div>
      </fieldset>
      <datalist id="document-types">{[...new Set([...types, ...suggestedTypes])].map((t) => <option key={t} value={t} />)}</datalist>
    </PanelForm>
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
      <Field label={t("Attach to")}>
        <Choose value="" disabled={link.isPending} onChange={(e) => e.target.value && link.mutate(e.target.value.split(":"))}>
          <option value="">{t("Select…")}</option>
          {groups.map(([kind, rows]) => {
            const free = (rows ?? []).filter((r) => !doc.links.some((l) => l.recordId === r.id));
            return free.length > 0 && <optgroup key={kind} label={kinds[kind]}>{free.map((r) => <option key={r.id} value={`${kind}:${r.id}`}>{r.name}</option>)}</optgroup>;
          })}
        </Choose>
      </Field>
      <ErrorText error={link.error} />
    </>
  );
}
