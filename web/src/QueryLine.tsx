import { acceptCompletion, autocompletion, completionStatus, startCompletion, type CompletionContext } from "@codemirror/autocomplete";
import { history, historyKeymap, standardKeymap } from "@codemirror/commands";
import { EditorState, Prec } from "@codemirror/state";
import { drawSelection, EditorView, keymap, placeholder } from "@codemirror/view";
import { useEffect, useRef } from "react";
import { suggest, toLook, toText, type Filter, type Group, type Names } from "./analytics";
import { t } from "./t";

const look = EditorView.theme({
  "&": { fontSize: "15px", color: "var(--ink)", backgroundColor: "#fff", border: "1px solid var(--edge)", borderRadius: "6px" },
  "&.cm-focused": { outline: "2px solid var(--green)", outlineOffset: "2px" },
  ".cm-scroller": { fontFamily: "ui-monospace, Menlo, Consolas, monospace", lineHeight: "22px", overflowX: "auto" },
  ".cm-content": { padding: "10px 0", caretColor: "var(--ink)" },
  ".cm-line": { padding: "0 12px" },
  ".cm-placeholder": { color: "var(--muted)" },
  ".cm-tooltip": { border: "1px solid var(--edge)", borderRadius: "8px", backgroundColor: "#fff", overflow: "hidden", zIndex: "20" },
  ".cm-tooltip.cm-tooltip-autocomplete > ul": { fontFamily: "Inter, system-ui, sans-serif", maxHeight: "264px", minWidth: "240px", maxWidth: "min(420px, 90vw)" },
  ".cm-tooltip.cm-tooltip-autocomplete > ul > li": { padding: "9px 12px", display: "flex", justifyContent: "space-between", gap: "16px", lineHeight: "1.4" },
  ".cm-tooltip-autocomplete ul li[aria-selected]": { background: "var(--green-soft)", color: "var(--ink)" },
  ".cm-completionDetail": { fontStyle: "normal", color: "var(--muted)", marginLeft: "0" },
});

/**
 * The query line with suggestions. The editor lives in a shadow root: it brings its styles with it, and the page's content security policy allows them only there
 * (a style sheet made by script, no <style> element).
 */
export default function QueryLine({ value, names, onChange, onProblem }: { value: string; names?: Names; onChange: (look: { filters: Filter[]; by: Group }) => void; onProblem: (problem: string) => void }) {
  const host = useRef<HTMLDivElement>(null);
  const view = useRef<EditorView | null>(null);
  const now = useRef({ names, onChange, onProblem, value });
  now.current = { names, onChange, onProblem, value };

  useEffect(() => {
    const root = host.current!.shadowRoot ?? host.current!.attachShadow({ mode: "open" });
    let wait = 0;
    const apply = (finished: boolean) => {
      window.clearTimeout(wait);
      // Half a name isn't what is meant while the whole ones are on offer.
      if (!finished && completionStatus(view.current!.state)) return;
      const read = toLook(view.current!.state.doc.toString());
      // While one is typing, half a word is no mistake.
      if ("problem" in read) { if (finished) now.current.onProblem(read.problem); return; }
      now.current.onProblem("");
      if (toText(read) !== now.current.value) now.current.onChange(read);
    };
    const complete = (c: CompletionContext) => {
      // After a space nothing is begun yet: the fields come when one asks for them, or with the first letter.
      if (!c.explicit && /(^|\s)$/.test(c.state.sliceDoc(0, c.pos))) return null;
      const { at, list } = suggest(c.state.sliceDoc(0, c.pos), now.current.names);
      return list.length ? {
        from: at, filter: false,
        options: list.map((s) => ({ label: s.label, detail: s.detail, apply: (v: EditorView, _: unknown, from: number, to: number) => {
          v.dispatch({ changes: { from, to, insert: s.apply }, selection: { anchor: from + s.apply.length }, userEvent: "input.complete" });
          if (s.more) startCompletion(v);
        } })),
      } : null;
    };
    view.current = new EditorView({
      root, parent: root,
      state: EditorState.create({
        doc: now.current.value,
        extensions: [
          look, history(), drawSelection(), placeholder(t("Filter, e.g. {0}", toText({ filters: [{ field: "category", values: [t("Groceries")] }, { field: "amount", op: ">", minor: 5000 }], by: "category" }))),
          autocompletion({ override: [complete], icons: false, activateOnTyping: true, interactionDelay: 0 }),
          EditorView.contentAttributes.of({ "aria-label": t("Query"), "aria-multiline": "false", autocapitalize: "off", autocorrect: "off", spellcheck: "false", enterkeyhint: "search" }),
          // One line: Enter takes the suggestion or shows the result, and what is pasted loses its line breaks.
          Prec.highest(keymap.of([{ key: "Enter", run: (v) => (completionStatus(v.state) === "active" && acceptCompletion(v)) || (apply(true), true) }, { key: "Tab", run: acceptCompletion }])),
          keymap.of([...standardKeymap, ...historyKeymap]),
          EditorState.transactionFilter.of((tr) => (tr.newDoc.lines > 1 ? [{ changes: { from: 0, to: tr.startState.doc.length, insert: tr.newDoc.toString().replace(/\s*\n\s*/g, " ") }, selection: { anchor: tr.newDoc.toString().replace(/\s*\n\s*/g, " ").length } }] : tr)),
          EditorView.updateListener.of((u) => {
            if (!u.docChanged || u.transactions.some((tr) => tr.isUserEvent("page"))) return;
            window.clearTimeout(wait);
            wait = window.setTimeout(() => apply(false), 500);
          }),
          EditorView.domEventHandlers({ focus: (_, v) => { window.setTimeout(() => v.hasFocus && startCompletion(v)); }, blur: () => { apply(true); } }),
        ],
      }),
    });
    return () => { window.clearTimeout(wait); view.current?.destroy(); view.current = null; };
  }, []);

  // Changed elsewhere on the page: the line follows. What one is typing stays as it was typed.
  useEffect(() => {
    const v = view.current;
    if (!v) return;
    const text = v.state.doc.toString();
    const read = toLook(text);
    if ("problem" in read ? value !== "" || !v.hasFocus : toText(read) !== value) v.dispatch({ changes: { from: 0, to: text.length, insert: value }, selection: { anchor: value.length }, userEvent: "page" });
  }, [value]);

  return <div ref={host} className="queryline" />;
}
