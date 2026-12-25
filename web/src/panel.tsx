import { useEffect, useRef, useState, type KeyboardEvent, type PointerEvent, type ReactNode } from "react";
import { Icon } from "./icons";
import { ErrorText } from "./ui";
import { t } from "./t";

/** The top of every page: its name on the left, what can be done on the right, the main button last. */
export function PageHead({ title, children }: { title: ReactNode; children?: ReactNode }) {
  return <div className="head page-head"><h1>{title}</h1>{children && <span className="row">{children}</span>}</div>;
}

/** The main button of a page, always in the top right corner. Opens a form in the side panel. */
export function NewButton({ children, onClick }: { children: ReactNode; onClick: () => void }) {
  return <button type="button" className="primary" onClick={onClick}><Icon name="plus" size={18} />{children}</button>;
}

/**
 * A page's content with a form or details beside it on the right (the whole screen on a phone). There is one panel at a time.
 * `id` says what is in it: when it changes, the panel starts at its top and takes the focus again.
 */
export function Split({ panel, id, onClose, children }: { panel: ReactNode; id: string; onClose: () => void; children: ReactNode }) {
  return (
    <div className="split">
      <div className="main">{children}</div>
      {panel && <SidePanel key={id} onClose={onClose}>{panel}</SidePanel>}
    </div>
  );
}

const least = 320;
const stored = "ctrack.panelWidth";
function readWidth(): number | null {
  try { const n = Number(localStorage.getItem(stored)); return n >= least && n < 10_000 ? n : null; } catch { return null; }
}
function keepWidth(width: number | null) {
  try { if (width === null) localStorage.removeItem(stored); else localStorage.setItem(stored, String(width)); } catch { /* only for this visit then */ }
}
/** Something that lies over the page and closes by itself with Escape. */
const covered = () => document.querySelector("dialog[open], .menu, .options") !== null;

function SidePanel({ onClose, children }: { onClose: () => void; children: ReactNode }) {
  const box = useRef<HTMLDivElement>(null);
  const [opener] = useState(() => document.activeElement); // read before a field in the form takes the focus
  const [width, setWidth] = useState(readWidth); // null: as wide as the screen suggests
  const typed = useRef(false);
  const close = useRef(onClose);
  close.current = onClose;

  useEffect(() => {
    const panel = box.current!;
    if (!panel.contains(document.activeElement)) {
      // On a phone a field would open the keyboard over what one wants to see; forms that start with typing ask for it themselves.
      const field = matchMedia("(min-width: 801px)").matches
        ? panel.querySelector<HTMLElement>("form :is(input:not([type=file], [type=checkbox], [type=radio]), select, textarea):not(:disabled)") : null;
      (field ?? panel).focus({ preventScroll: true });
    }
    const key = (e: globalThis.KeyboardEvent) => {
      if (e.key !== "Escape" || e.defaultPrevented || covered()) return;
      if (e.target instanceof HTMLInputElement && e.target.type === "search" && e.target.value) return; // it empties the field
      if (typed.current && !window.confirm(t("Close without saving your changes?"))) return;
      close.current();
    };
    // Before the menus: they are gone from the page once their own Escape has run.
    document.addEventListener("keydown", key, true);
    return () => {
      document.removeEventListener("keydown", key, true);
      // Back to where one was, unless the focus went somewhere on purpose.
      if ((!document.activeElement || document.activeElement === document.body) && opener instanceof HTMLElement && opener.isConnected) opener.focus({ preventScroll: true });
    };
  }, [opener]);

  const most = () => Math.max(least, Math.round((box.current?.parentElement?.clientWidth ?? 0) * 0.6));
  const now = () => Math.round(box.current?.getBoundingClientRect().width ?? least);
  const resize = (to: number) => { const w = Math.min(Math.max(Math.round(to), least), most()); setWidth(w); return w; };
  const drag = (e: PointerEvent<HTMLElement>) => {
    if (e.button !== 0) return;
    e.preventDefault();
    const handle = e.currentTarget;
    const [from, start] = [e.clientX, now()];
    let last = start;
    handle.setPointerCapture(e.pointerId);
    const move = (m: globalThis.PointerEvent) => { last = resize(start + from - m.clientX); };
    const end = () => {
      handle.removeEventListener("pointermove", move);
      handle.removeEventListener("pointerup", end);
      handle.removeEventListener("pointercancel", end);
      if (last !== start) keepWidth(last);
    };
    handle.addEventListener("pointermove", move);
    handle.addEventListener("pointerup", end);
    handle.addEventListener("pointercancel", end);
  };
  const press = (e: KeyboardEvent) => {
    const to = e.key === "ArrowLeft" ? now() + 20 : e.key === "ArrowRight" ? now() - 20 : e.key === "Home" ? least : e.key === "End" ? most() : null;
    if (to === null) return;
    e.preventDefault();
    keepWidth(resize(to));
  };
  // The separator tells its place in numbers; they are known once the panel is drawn.
  const [size, setSize] = useState({ now: least, most: least });
  useEffect(() => {
    const watch = new ResizeObserver(() => setSize({ now: now(), most: most() }));
    watch.observe(box.current!);
    return () => watch.disconnect();
  }, []);

  return (
    <div className="panel" ref={box} tabIndex={-1} style={width === null ? undefined : { width: `clamp(${least}px, ${width}px, 60%)` }}
      onInput={() => { typed.current = true; }}>
      <div className="grab" role="separator" aria-orientation="vertical" aria-label={t("Width of the panel")} aria-valuemin={least} aria-valuemax={size.most} aria-valuenow={size.now} tabIndex={0}
        title={t("Drag to change the width; double-click to restore the default")} onPointerDown={drag} onKeyDown={press} onDoubleClick={() => { keepWidth(null); setWidth(null); }} />
      <div className="inside">{children}</div>
    </div>
  );
}

export function PanelHead({ title, onClose }: { title: ReactNode; onClose: () => void }) {
  return <div className="head"><h3>{title}</h3><button type="button" className="icon" aria-label={t("Close")} onClick={onClose}><Icon name="close" size={18} /></button></div>;
}

/** Details in the panel that are no form of their own. */
export function PanelCard({ title, label, onClose, children }: { title: ReactNode; label: string; onClose: () => void; children: ReactNode }) {
  return <div className="card" role="group" aria-label={label}><PanelHead title={title} onClose={onClose} />{children}</div>;
}

/**
 * The form in the panel: title and Close, the fields, then the buttons in the same order everywhere: the main one, Cancel, others,
 * and what deletes last. `after` stands below them, for things that are saved apart from the form.
 */
export function PanelForm({ title, label, onSubmit, onClose, submit = t("Save"), pending, disabled, wrong, error, more, onDelete, deleting, deleteLabel = t("Delete"), after, children }: {
  title: ReactNode; label?: string; onSubmit: () => void; onClose: () => void; /** null: nothing can be saved. */ submit?: ReactNode | null; pending?: boolean; disabled?: boolean;
  wrong?: string; error?: unknown; more?: ReactNode; onDelete?: () => void; deleting?: boolean; deleteLabel?: string; after?: ReactNode; children: ReactNode;
}) {
  return (
    <form className="card" aria-label={label ?? (typeof title === "string" ? title : undefined)} onSubmit={(e) => { e.preventDefault(); onSubmit(); }}>
      <PanelHead title={title} onClose={onClose} />
      {children}
      {wrong && <p className="error" role="alert">{wrong}</p>}
      <ErrorText error={error} />
      <div className="row">
        {submit !== null && <button className="primary" disabled={pending || disabled}>{submit}</button>}
        <button type="button" onClick={onClose}>{t("Cancel")}</button>
        {more}
        {onDelete && <button type="button" className="danger" disabled={deleting} onClick={onDelete}>{deleteLabel}</button>}
      </div>
      {after}
    </form>
  );
}
