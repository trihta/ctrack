import type { PDFDocumentProxy } from "pdfjs-dist";
import { lazy, Suspense, useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { Boundary } from "./Boundary";
import { fileUrl } from "./documents";
import { Icon } from "./icons";
import { Loading } from "./ui";
import { t, tx } from "./t";

const Markdown = lazy(() => import("./Markdown"));

/** url: where the file is when it isn't a document's version, such as the photo of a receipt. */
export interface Previewed { versionId: string; contentType: string; title: string; url?: string }
export const isPage = (contentType: string) => contentType === "text/markdown";
const isPicture = (t: string) => ["image/jpeg", "image/png", "image/gif", "image/webp"].includes(t);
/** What the app can show itself. The rest is a download. */
export const canPreview = (t: string) => t === "application/pdf" || isPicture(t) || t.startsWith("text/");

async function load(file: Previewed): Promise<ArrayBuffer> {
  const r = await fetch(file.url ?? fileUrl(file.versionId), { credentials: "same-origin" });
  if (!r.ok) throw new Error(t("The file could not be loaded."));
  return r.arrayBuffer();
}

/** The content of a file. In a panel only its beginning; a dialog shows it all. */
export function Preview({ file, brief }: { file: Previewed; brief?: boolean }) {
  if (isPicture(file.contentType)) return <img className="receipt-img" src={fileUrl(file.versionId, true)} alt={t("Content of {0}", file.title)} />;
  if (file.contentType === "application/pdf") return <Pdf file={file} brief={brief} />;
  return <TextFile file={file} brief={brief} />;
}

function useFile<T>(file: Previewed, read: (data: ArrayBuffer) => Promise<T>, done?: (value: T) => void) {
  const [state, setState] = useState<{ value?: T; error?: string }>({});
  useEffect(() => {
    let gone = false;
    let made: T | undefined;
    setState({});
    load(file).then(read).then((value) => { made = value; if (gone) done?.(value); else setState({ value }); })
      .catch((e: unknown) => { if (!gone) setState({ error: e instanceof Error && /password/i.test(e.message) ? t("This PDF is password-protected. Download it to open it.") : t("A preview is not available for this file. Download it to open it.") }); });
    return () => { gone = true; if (made !== undefined) done?.(made); };
  }, [file.versionId]); // eslint-disable-line react-hooks/exhaustive-deps
  return state;
}

function TextFile({ file, brief }: { file: Previewed; brief?: boolean }) {
  const { value, error } = useFile(file, async (d) => new TextDecoder().decode(d.slice(0, 1_000_000)));
  if (error) return <p className="error">{error}</p>;
  if (value === undefined) return <Loading />;
  const text = brief ? value.slice(0, 3000) : value;
  return <div className={brief ? "preview brief" : "preview"}>{isPage(file.contentType) ? <Boundary><Suspense fallback={<Loading />}><Markdown text={text} /></Suspense></Boundary> : <pre>{text}</pre>}</div>;
}

function Pdf({ file, brief }: { file: Previewed; brief?: boolean }) {
  const { value: doc, error } = useFile<PDFDocumentProxy>(file, async (d) => (await import("./pdf")).openPdf(d), (d) => void d.loadingTask.destroy());
  if (error) return <p className="error">{error}</p>;
  if (!doc) return <Loading />;
  return (
    <div className={brief ? "preview brief" : "preview"} role="document" aria-label={t("{0}, {1} pages", file.title, doc.numPages)}>
      {Array.from({ length: brief ? 1 : doc.numPages }, (_, i) => <PdfPage key={i} doc={doc} n={i + 1} />)}
      {brief && doc.numPages > 1 && <p className="muted small">{tx("Page 1 of {0}", doc.numPages)}</p>}
    </div>
  );
}

/** One page, drawn when it comes near the screen, so that a long file doesn't fill a phone's memory. */
function PdfPage({ doc, n }: { doc: PDFDocumentProxy; n: number }) {
  const box = useRef<HTMLDivElement>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  const [near, setNear] = useState(false);
  const [ratio, setRatio] = useState(1.414);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    const watch = new IntersectionObserver(([e]) => setNear(e.isIntersecting), { rootMargin: "800px" });
    watch.observe(box.current!);
    return () => watch.disconnect();
  }, []);
  useEffect(() => {
    const target = canvas.current;
    if (!near || !target) return;
    let gone = false;
    let task: { cancel: () => void; promise: Promise<void> } | null = null;
    void (async () => {
      const page = await doc.getPage(n);
      if (gone) return;
      const base = page.getViewport({ scale: 1 });
      setRatio(base.height / base.width);
      // Sharp on dense screens, but never a picture larger than phones can hold.
      const width = Math.min((box.current?.clientWidth ?? 600) * Math.min(window.devicePixelRatio || 1, 2), 2200);
      const viewport = page.getViewport({ scale: width / base.width });
      target.width = viewport.width;
      target.height = viewport.height;
      task = page.render({ canvas: target, viewport });
      await task.promise;
      page.cleanup();
    })().catch((e: unknown) => { if (!gone && (e as Error).name !== "RenderingCancelledException") setFailed(true); });
    return () => { gone = true; task?.cancel(); target.width = 0; target.height = 0; };
  }, [near, doc, n]);
  return <div ref={box} className="pdf-page" style={{ aspectRatio: `1 / ${ratio}` }}>{failed ? <p className="error">{tx("Page {0} cannot be shown.", n)}</p> : <canvas ref={canvas} aria-label={t("Page {0}", n)} />}</div>;
}

/** The whole file over the page. Closes with Escape, the button, or a click beside it. */
export function PreviewDialog({ file, onClose }: { file: Previewed; onClose: () => void }) {
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => { dialog.current?.showModal(); }, []);
  // At the end of the page: it can be opened from inside a form, and a click in it must not reach that form.
  return createPortal(
    <dialog ref={dialog} className="viewer" aria-label={file.title} onClose={onClose} onClick={(e) => { e.stopPropagation(); if (e.target === dialog.current) dialog.current?.close(); }}>
      <div className="head">
        <h3>{file.title}</h3>
        <span className="row">
          <a className="btn small" href={fileUrl(file.versionId)}>{t("Download")}</a>
          <button type="button" className="icon" aria-label={t("Close")} onClick={() => dialog.current?.close()}><Icon name="close" size={18} /></button>
        </span>
      </div>
      <Preview file={file} />
    </dialog>, document.body);
}

/** A button that opens the file here, or a download for what can't be shown. */
export function OpenFile({ file, className = "btn small", label = t("Open") }: { file: Previewed; className?: string; label?: string }) {
  const [open, setOpen] = useState(false);
  if (!canPreview(file.contentType)) return <a className={className} href={fileUrl(file.versionId)}>{t("Download")}</a>;
  return <><button type="button" className={className.replace("btn ", "")} onClick={() => setOpen(true)}>{label}</button>{open && <PreviewDialog file={file} onClose={() => setOpen(false)} />}</>;
}
