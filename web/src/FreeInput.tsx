import { useId, useState, type KeyboardEvent, type ReactNode, type Ref } from "react";
import { plain } from "./Choose";

/**
 * A field for any text that suggests what is known already while one types. `onPick` also gets the suggestion when one was chosen.
 * `none` is said when nothing matches; without it the list only opens when there is something to suggest.
 */
export function FreeInput<T extends { name: string; listed?: boolean }>({ options, value, onChange, onPick, hint, none, label, inputRef, ...rest }: {
  options: T[]; value: string; onChange: (text: string) => void; onPick?: (one: T) => void; hint?: (one: T) => ReactNode; none?: ReactNode; /** What the list holds, for a screen reader. */ label: string;
  inputRef?: Ref<HTMLInputElement>; id?: string; placeholder?: string; disabled?: boolean; required?: boolean; maxLength?: number; "aria-label"?: string; enterKeyHint?: "done";
}) {
  const [open, setOpen] = useState(false);
  const [typed, setTyped] = useState(false); // everything is listed until something is typed
  const [at, setAt] = useState(-1);
  const list = useId();
  const words = typed ? plain(value.trim()) : "";
  const found = options.filter((c) => plain(c.name).includes(words))
    .sort((a, b) => Number(plain(b.name).startsWith(words)) - Number(plain(a.name).startsWith(words)) || Number(b.listed ?? 0) - Number(a.listed ?? 0)).slice(0, 50);
  const shown = open && !rest.disabled && (none ? found.length > 0 || words !== "" : found.length > 0 && words !== "");

  const pick = (c: T) => { onChange(c.name); onPick?.(c); setOpen(false); setAt(-1); setTyped(false); };
  const key = (e: KeyboardEvent) => {
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      setOpen(true);
      if (found.length) setAt((i) => (e.key === "ArrowDown" ? (i + 1) % found.length : (i <= 0 ? found.length : i) - 1));
    } else if (e.key === "Enter" && shown && found[at]) { e.preventDefault(); pick(found[at]); }
    else if (e.key === "Escape" && open) { e.stopPropagation(); setOpen(false); setAt(-1); }
  };

  return (
    <div className="combo" onBlur={(e) => { if (!e.currentTarget.contains(e.relatedTarget)) { setOpen(false); setAt(-1); setTyped(false); } }}>
      <input {...rest} ref={inputRef} role="combobox" aria-expanded={shown} aria-controls={list} aria-autocomplete="list" aria-activedescendant={shown && found[at] ? `${list}-${at}` : undefined}
        autoComplete="off" value={value} onFocus={() => setOpen(true)} onClick={() => setOpen(true)} onKeyDown={key}
        onChange={(e) => { onChange(e.target.value); setTyped(true); setOpen(true); setAt(-1); }} />
      {shown && (
        <ul id={list} role="listbox" className="options" aria-label={label}>
          {found.map((c, i) => (
            // mousedown keeps the focus in the field, so the list doesn't close before the click
            <li key={c.name} id={`${list}-${i}`} role="option" aria-selected={i === at} className={i === at ? "on" : undefined}
              ref={i === at ? (el) => el?.scrollIntoView({ block: "nearest" }) : undefined} onMouseDown={(e) => e.preventDefault()} onClick={() => pick(c)}>{c.name}{hint?.(c)}</li>
          ))}
          {found.length === 0 && <li className="muted" role="presentation">{none}</li>}
        </ul>
      )}
    </div>
  );
}
