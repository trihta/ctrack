import { useQuery } from "@tanstack/react-query";
import { lazy, Suspense, useEffect, useRef, useState } from "react";
import { Link, useNavigate, useParams, useSearchParams } from "react-router";
import { api, ApiError, type Doc } from "../api";
import { closedText, fileUrl, useDocStatus } from "../documents";
import { dateTime } from "../format";
import { isPage } from "../Preview";
import { ErrorText, Field, Loading, useAction, useCommunities } from "../ui";

const Markdown = lazy(() => import("../Markdown"));

// Text that was typed but not saved when the person went to another page. Only in memory: nothing stays behind in the browser.
const unsaved = new Map<string, { text: string; title: string; base: string | null }>();

/** A page written in cTrack: a document whose content is text. Every save is a version, so nothing is lost. */
export function PageEditor() {
  const { id } = useParams();
  const detail = useQuery({ queryKey: ["documents", "one", id], queryFn: () => api.get<{ document: Doc }>(`/api/documents/${id}`), enabled: !!id });
  const doc = detail.data?.document;
  const content = useQuery({
    queryKey: ["documents", "text", doc?.versionId], enabled: !!doc && isPage(doc.contentType), staleTime: Infinity, gcTime: 0,
    queryFn: async () => {
      const r = await fetch(fileUrl(doc!.versionId), { credentials: "same-origin" });
      if (!r.ok) throw new Error("The page could not be loaded.");
      return r.text();
    },
  });
  if (id && (detail.isLoading || content.isLoading)) return <main className="page"><Loading /></main>;
  if (id && (!doc || !isPage(doc.contentType) || content.data === undefined)) return <main className="page"><h1>Page not found</h1><ErrorText error={content.error} /><p><Link to="/documents">All documents</Link></p></main>;
  return <Editor key={id ?? "new"} doc={doc} start={content.data ?? ""} />;
}

function Editor({ doc, start }: { doc?: Doc; start: string }) {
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
  const [base, setBase] = useState(before ? before.base : doc?.versionId ?? null);
  const [reading, setReading] = useState(!!doc && !doc.canEdit);
  const dirty = text !== saved || (!doc && title !== "");
  const readOnly = !!doc && !doc.canEdit;

  const now = useRef({ text, title, base, dirty });
  now.current = { text, title, base, dirty };
  useEffect(() => {
    unsaved.delete(slot);
    const ask = (e: BeforeUnloadEvent) => { if (now.current.dirty) e.preventDefault(); };
    window.addEventListener("beforeunload", ask);
    return () => { window.removeEventListener("beforeunload", ask); if (now.current.dirty) unsaved.set(slot, now.current); };
  }, [slot]);

  const save = useAction(async (over: boolean) => {
    // An empty page is still a page.
    const file = new File([text || "\n"], `${(doc?.title ?? title).trim().replace(/[\\/]/g, "-").slice(0, 100)}.md`, { type: "text/markdown" });
    return api.upload<{ id: string; versionId: string }>(doc ? `/api/documents/${doc.id}/versions` : `/api/documents${community ? `?community=${community.id}` : ""}`, file, over ? undefined : base ?? undefined);
  }, [["documents"]]);
  const conflict = save.error instanceof ApiError && save.error.status === 409 && !!doc;
  const submit = (over: boolean) => {
    const sent = text;
    save.mutate(over, { onSuccess: (made) => {
      setSaved(sent); setBase(made.versionId);
      if (!doc) { now.current.dirty = false; go(`/documents/page/${made.id}`, { replace: true }); }
    } });
  };

  return (
    <main className="page">
      <p className="small"><Link to={doc ? `/documents?open=${doc.id}` : "/documents"}>{doc ? "Details of this document" : "Documents"}</Link></p>
      <form className="stack" aria-label="Page" onSubmit={(e) => { e.preventDefault(); submit(false); }}>
        <div className="head">
          <h1>{doc ? doc.title : "New page"}</h1>
          {!readOnly && <span className="row">
            <span className="seg" role="group" aria-label="View">
              <button type="button" aria-pressed={!reading} onClick={() => setReading(false)}>Write</button>
              <button type="button" aria-pressed={reading} onClick={() => setReading(true)}>Read</button>
            </span>
            <button className="primary" disabled={save.isPending || !dirty || status.data?.closed !== null}>{save.isPending ? "Saving…" : "Save"}</button>
          </span>}
        </div>
        {status.data?.closed && !readOnly && <p className="empty">{closedText[status.data.closed]}</p>}
        {before && dirty && <p className="warn">This is the text you had not saved. <button type="button" className="linklike" onClick={() => { setText(start); setBase(doc?.versionId ?? null); if (!doc) setTitle(""); }}>Throw it away</button></p>}
        {!doc && <Field label="Title"><input value={title} onChange={(e) => setTitle(e.target.value)} maxLength={100} required autoFocus /></Field>}
        {!doc && <p className="muted small">{community ? <>Shared with <b>{community.name}</b>.</> : "Only for you."} You can change that and attach it to something once it is saved.</p>}
        {reading ? <div className="card"><Suspense fallback={<Loading />}>{text.trim() ? <Markdown text={text} /> : <p className="muted">The page is empty.</p>}</Suspense></div> : (
          <>
            <textarea className="page-text" aria-label="Text" value={text} onChange={(e) => setText(e.target.value)} spellCheck placeholder={"# Heading\n\nWrite here."}
              onKeyDown={(e) => { if ((e.ctrlKey || e.metaKey) && e.key === "s") { e.preventDefault(); if (dirty) e.currentTarget.form?.requestSubmit(); } }} />
            <p className="muted small"># heading, **bold**, *italic*, - list, - [ ] task, [link](https://…). Every save is a version you can go back to under Details.</p>
          </>
        )}
        {conflict ? (
          <div className="error" role="alert">
            <p>Someone has saved a newer version since you opened this page. Open it in another tab to compare, or save yours on top; theirs stays among the versions.</p>
            <button type="button" onClick={() => submit(true)}>Save mine on top</button>
          </div>
        ) : <ErrorText error={save.error} />}
        {doc && !dirty && <p className="muted small">Saved {dateTime(doc.changedAt)}</p>}
      </form>
    </main>
  );
}
