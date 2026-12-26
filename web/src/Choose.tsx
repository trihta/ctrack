import { Children, Fragment, isValidElement, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { t } from "./t";

interface Option { value: string; text: string; group?: string }
type Props = { value?: string | number; label?: string; children?: ReactNode };

const textOf = (node: ReactNode): string => Children.toArray(node).map((x) => (typeof x === "string" || typeof x === "number" ? x : "")).join("");
function optionsOf(children: ReactNode, group?: string): Option[] {
  return Children.toArray(children).flatMap((x): Option[] => {
    if (!isValidElement<Props>(x)) return [];
    if (x.type === "option") return [{ value: String(x.props.value ?? textOf(x.props.children)), text: textOf(x.props.children), group }];
    if (x.type === "optgroup") return optionsOf(x.props.children, x.props.label);
    if (x.type === Fragment) return optionsOf(x.props.children, group);
    throw new Error("Choose takes only options and groups of options");
  });
}
/** For comparing while someone types: without case and accents. */
export const plain = (s: string) => s.toLowerCase().normalize("NFD").replace(/\p{M}/gu, "");
const few = 8;

/**
 * A drop-down for lists that grow. Written like a <select>, with the same options inside, and it is one while the list is short;
 * a longer list can be searched by typing.
 */
export function Choose(props: { id?: string; value: string | number | undefined; className?: string; onChange: (e: { target: { value: string } }) => void; required?: boolean; disabled?: boolean; "aria-label"?: string; children: ReactNode }) {
  const options = useMemo(() => optionsOf(props.children), [props.children]);
  if (options.length > few) return <Search {...props} options={options} />;
  return <select {...props} />;
}

function Search({ id, value: given, className = "", onChange, required, disabled, options, "aria-label": label }: Parameters<typeof Choose>[0] & { options: Option[] }) {
  const value = String(given ?? "");
  const [typed, setTyped] = useState<string | null>(null); // null: nothing typed, everything is listed
  const [open, setOpen] = useState(false);
  const [at, setAt] = useState(-1);
  const list = useId();
  const input = useRef<HTMLInputElement>(null);
  const now = options.find((o) => o.value === value);
  const words = plain((typed ?? "").trim()).split(/\s+/).filter(Boolean);
  const found = options.filter((o) => (!words.length || o.value !== "") && words.every((w) => plain(`${o.group ?? ""} ${o.text}`).includes(w)));
  // "Select…" is no choice: the field stays empty, so that the browser asks for one.
  const chosen = now && !(required && now.value === "") ? now.text : "";

  const close = () => { setOpen(false); setTyped(null); setAt(-1); };
  const show = () => { if (!open) { setOpen(true); setAt(options.findIndex((o) => o.value === value)); input.current?.select(); } };
  const pick = (o: Option) => { close(); if (o.value !== value) onChange({ target: { value: o.value } }); };
  const key = (e: KeyboardEvent) => {
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (!open) return show();
      if (found.length) setAt((i) => (e.key === "ArrowDown" ? (i + 1) % found.length : (i <= 0 ? found.length : i) - 1));
    } else if (e.key === "Enter" && open) { e.preventDefault(); const o = found[at] ?? (words.length ? found[0] : undefined); if (o) pick(o); else close(); }
    else if (e.key === "Escape" && open) { e.stopPropagation(); close(); }
  };

  return (
    <div className={`combo choose ${className}`} onBlur={(e) => { if (!e.currentTarget.contains(e.relatedTarget)) close(); }}>
      <input ref={input} id={id} role="combobox" aria-label={label} aria-expanded={open} aria-controls={list} aria-autocomplete="list" aria-activedescendant={open && found[at] ? `${list}-${at}` : undefined}
        autoComplete="off" required={required} disabled={disabled} value={typed ?? chosen} placeholder={open && !chosen ? t("Type to search") : options.find((o) => o.value === "")?.text ?? t("Select…")}
        onFocus={show} onClick={show} onKeyDown={key} onChange={(e) => { setTyped(e.target.value); setOpen(true); setAt(e.target.value.trim() ? 0 : -1); }} />
      {open && !disabled && (
        <ul id={list} role="listbox" className="options" aria-label={label ?? t("Choices")}>
          {found.map((o, i) => (
            <Fragment key={o.value}>
              {o.group && o.group !== found[i - 1]?.group && <li className="group" role="presentation">{o.group}</li>}
              {/* mousedown keeps the focus in the field, so the list doesn't close before the click */}
              <li id={`${list}-${i}`} role="option" aria-selected={o.value === value} className={i === at ? "on" : undefined}
                ref={i === at ? (el) => el?.scrollIntoView({ block: "nearest" }) : undefined} onMouseDown={(e) => e.preventDefault()} onClick={() => pick(o)}>{o.text}</li>
            </Fragment>
          ))}
          {found.length === 0 && <li className="muted" role="presentation">{t("No results.")}</li>}
        </ul>
      )}
    </div>
  );
}
