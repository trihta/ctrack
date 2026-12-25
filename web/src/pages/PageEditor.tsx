import { useQuery } from "@tanstack/react-query";
import { lazy, Suspense, useEffect, useRef, useState } from "react";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { api, ApiError, type Doc } from "../api";
import { Boundary } from "../Boundary";
import { closedText, fileUrl, useDocStatus } from "../documents";
import { dateTime } from "../format";
import { isPage } from "../Preview";
import { ErrorText, Field, Loading, useAction, useCommunities } from "../ui";
import { t, tx } from "../t";

const Markdown = lazy(() => import("../Markdown"));

// Text that was typed but not saved when the person went to another page. Only in memory: nothing stays behind in the browser.
const unsaved = new Map<string, { text: string; title: string; base: string | null }>();

/** A page written in cTrack: a document whose content is text. Every save is a version, so nothing is lost. */
export function PageEditor() {
  const { id } = useParams();
  const detail = useQuery({ queryKey: ["documents", "one", id], queryFn: () => api.get<{ document: Doc }>(`/api/documents/${id}`), enabled: !!id });
  const doc = detail.data?.document;
  // Loaded once, when the page is opened, with the version it is. Saving makes a new version, but the editor stays as it is.
  const content = useQuery({
    queryKey: ["page-text", id], enabled: !!doc && isPage(doc.contentType) && !detail.isFetching, staleTime: Infinity, gcTime: 0,
    queryFn: async () => {
      const version = doc!.versionId;
      const r = await fetch(fileUrl(version), { credentials: "same-origin" });
      if (!r.ok) throw new Error(t("The page could not be loaded."));
      return { version, text: await r.text() };
    },
  });
  if (id && !content.data && (detail.isFetching || content.isFetching)) return <main className="page"><Loading /></main>;
  if (id && (!doc || !isPage(doc.contentType) || content.data === undefined)) return <main className="page"><h1>{t("Page not found")}</h1><ErrorText error={content.error} /><p><Link to="/documents">{t("All documents")}</Link></p></main>;
  return <Editor key={id ?? "new"} doc={doc} start={content.data?.text ?? ""} from={content.data?.version ?? null} />;
}

function Editor({ doc, start, from }: { doc?: Doc; start: string; from: string | null }) {
  const go = useNavigate();
  const [params] = useSearchParams();
  const status = useDocStatus();
  const communities = useCommunities();
  const community = communities.data?.find((c) => c.id === params.get("community") && c.myRole !== "viewer");
  const slot = doc?.id ?? "new";
  const [before] = useState(() => unsaved.get(slot));
  const [title, setTitle] = useState(before?.title ?? doc?.title ?? "");
  const [text, setText] = useState(before?.text ?? start);
  const [saved, setSaved] = useState(start);
  const [base, setBase] = useState(before ? before.base : from);
  const [reading, setReading] = useState(!!doc && !doc.canEdit);
  const dirty = text !== saved || (!doc && title !== "");
  const readOnly = !!doc && !doc.canEdit;

  const now = useRef({ text, title, base, dirty });
  now.current = { text, title, base, dirty };
  const made = useRef(false); // a new page that is saved now, and about to be opened under its own address
  useEffect(() => {
    unsaved.delete(slot);
    const ask = (e: BeforeUnloadEvent) => { if (now.current.dirty) e.preventDefault(); };
    window.addEventListener("beforeunload", ask);
    return () => { window.removeEventListener("beforeunload", ask); if (now.current.dirty && !made.current) unsaved.set(slot, now.current); };
  }, [slot]);

  const save = useAction(async (over: boolean) => {
    // An empty page is still a page.
    const file = new File([text || "\n"], `${(doc?.title ?? title).trim().replace(/[\\/]/g, "-").slice(0, 100)}.md`, { type: "text/markdown" });
    const stored = await api.upload<{ id: string; versionId: string }>(doc ? `/api/documents/${doc.id}/versions` : `/api/documents${community ? `?community=${community.id}` : ""}`, file, over ? undefined : base ?? undefined);
    setSaved(text); setBase(stored.versionId);
    // Left in the meantime: what was put aside is saved now, or goes on from this version.
    const aside = unsaved.get(slot);
    if (aside?.text === text) unsaved.delete(slot); else if (aside && doc) unsaved.set(slot, { ...aside, base: stored.versionId });
    return stored;
  }, [["documents"]]);
  const conflict = save.error instanceof ApiError && save.error.status === 409 && !!doc;
  const submit = (over: boolean) => {
    const sent = text;
    save.mutate(over, { onSuccess: (stored) => {
      if (doc) return;
      made.current = true;
      // Typed while it was being saved.
      if (now.current.text !== sent) unsaved.set(stored.id, { ...now.current, base: stored.versionId });
      go(`/documents/page/${stored.id}`, { replace: true });
    } });
  };

  return (
    <main className="page">
      <p className="small"><Link to={doc ? `/documents?open=${doc.id}` : "/documents"}>{doc ? t("Details of this document") : t("Documents")}</Link></p>
      <form className="stack" aria-label={t("Page")} onSubmit={(e) => { e.preventDefault(); submit(false); }}>
        <div className="head">
          <h1>{doc ? doc.title : t("New page")}</h1>
          {!readOnly && <span className="row">
            <span className="seg" role="group" aria-label={t("View")}>
              <button type="button" aria-pressed={!reading} onClick={() => setReading(false)}>{t("Write")}</button>
              <button type="button" aria-pressed={reading} onClick={() => setReading(true)}>{t("Read")}</button>
            </span>
            <button className="primary" disabled={save.isPending || !dirty || status.data?.closed !== null}>{save.isPending ? t("Saving…") : t("Save")}</button>
          </span>}
        </div>
        {status.data?.closed && !readOnly && <p className="empty">{closedText[status.data.closed]}</p>}
        {before && dirty && <p className="warn">{tx("This is the text you had not saved. {0}", <button type="button" className="linklike" onClick={() => { setText(start); setBase(from); if (!doc) setTitle(""); }}>{t("Throw it away")}</button>)}</p>}
        {!doc && <Field label={t("Title")}><input value={title} onChange={(e) => setTitle(e.target.value)} maxLength={100} required autoFocus /></Field>}
        {!doc && <p className="muted small">{tx("{0} You can change that and attach it to something once it is saved.", community ? <>{tx("Shared with {0}.", <b>{community.name}</b>)}</> : t("Only for you."))}</p>}
        {reading ? <div className="card"><Boundary><Suspense fallback={<Loading />}>{text.trim() ? <Markdown text={text} /> : <p className="muted">{t("The page is empty.")}</p>}</Suspense></Boundary></div> : (
          <>
            <textarea className="page-text" aria-label={t("Text")} value={text} onChange={(e) => setText(e.target.value)} spellCheck placeholder={t("# Heading\n\nWrite here.")}
              onKeyDown={(e) => { if ((e.ctrlKey || e.metaKey) && e.key === "s") { e.preventDefault(); if (dirty) e.currentTarget.form?.requestSubmit(); } }} />
            <p className="muted small">{t("# heading, **bold**, *italic*, - list, - [ ] task, [link](https://…). Every save is a version you can go back to under Details.")}</p>
          </>
        )}
        {conflict ? (
          <div className="error" role="alert">
            <p>{t("Someone has saved a newer version since you opened this page. Open it in another tab to compare, or save yours on top; theirs stays among the versions.")}</p>
            <button type="button" onClick={() => submit(true)}>{t("Save mine on top")}</button>
          </div>
        ) : <ErrorText error={save.error} />}
        {doc && !dirty && <p className="muted small">{tx("Saved {0}", dateTime(doc.changedAt))}</p>}
      </form>
    </main>
  );
}
