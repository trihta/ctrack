import type { PDFDocumentProxy } from "pdfjs-dist";

/**
 * The PDF viewer, loaded when the first PDF is opened. It draws pages as pictures: nothing in a file runs, no links, no forms.
 * Taking files apart happens here, in the browser of the person who opened them, never on the server.
 */
async function engine() {
  const [pdfjs, { default: PdfWorker }] = await Promise.all([import("pdfjs-dist"), import("pdfjs-dist/build/pdf.worker.min.mjs?worker")]);
  if (!pdfjs.GlobalWorkerOptions.workerPort) pdfjs.GlobalWorkerOptions.workerPort = new PdfWorker();
  return pdfjs;
}

export async function openPdf(data: ArrayBuffer): Promise<PDFDocumentProxy> {
  const pdfjs = await engine();
  return pdfjs.getDocument({
    data, enableXfa: false, stopAtErrors: false,
    wasmUrl: "/pdfjs/wasm/", standardFontDataUrl: "/pdfjs/standard_fonts/", cMapUrl: "/pdfjs/cmaps/", cMapPacked: true,
  }).promise;
}

const maxText = 500_000;

/**
 * The words in a PDF. Empty for a scan without a text layer, and for one that is damaged or has a password. Anything else that goes
 * wrong, like the viewer not loading, is an error: "no text" is stored for good, so it must be true.
 */
export async function textOf(data: ArrayBuffer): Promise<string> {
  let doc: PDFDocumentProxy | null = null;
  try {
    doc = await openPdf(data);
    let text = "";
    for (let n = 1; n <= Math.min(doc.numPages, 500) && text.length < maxText; n++) {
      const page = await doc.getPage(n);
      const content = await page.getTextContent();
      text += content.items.map((i) => ("str" in i ? i.str + (i.hasEOL ? "\n" : "") : "")).join(" ") + "\n";
      page.cleanup();
    }
    return text.normalize("NFC").replace(/\0/g, "").slice(0, maxText).trim();
  } catch (e) {
    if (["InvalidPDFException", "PasswordException"].includes((e as Error)?.name)) return "";
    throw e;
  } finally { void doc?.loadingTask.destroy(); }
}
