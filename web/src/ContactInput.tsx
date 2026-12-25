import { useQuery } from "@tanstack/react-query";
import { useId, useRef, useState, type KeyboardEvent } from "react";
import { api } from "./api";
import { t, tx } from "./t";

export interface ContactName { name: string; defaultCategoryId: string | null; listed: boolean }

export function useContactNames() {
  return useQuery({ queryKey: ["payees", "names"], queryFn: () => api.get<ContactName[]>("/api/contacts/names") });
}

const plain = (s: string) => s.toLowerCase().normalize("NFD").replace(/\p{M}/gu, "");

/**
 * A searchable drop-down of contacts: opens on focus, filters while typing, and accepts a new name as it is typed.
 * `onPick` also gets the contact when one was chosen, for its usual category.
 */
export function ContactInput({ id, value, onChange, onPick, placeholder, disabled }: {
  id?: string; value: string; onChange: (name: string) => void; onPick?: (contact: ContactName) => void; placeholder?: string; disabled?: boolean;
}) {
  const { data } = useContactNames();
  const [open, setOpen] = useState(false);
  const [typed, setTyped] = useState(false); // everything is listed until something is typed
  const [at, setAt] = useState(-1);
  const list = useId();
  const input = useRef<HTMLInputElement>(null);
  const words = typed ? plain(value.trim()) : "";
  const found = (data ?? []).filter((c) => plain(c.name).includes(words))
    .sort((a, b) => Number(plain(b.name).startsWith(words)) - Number(plain(a.name).startsWith(words)) || Number(b.listed) - Number(a.listed)).slice(0, 50);
  const shown = open && !disabled && (found.length > 0 || words !== "");

  const pick = (c: ContactName) => { onChange(c.name); onPick?.(c); setOpen(false); setAt(-1); setTyped(false); };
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
      <input ref={input} id={id} role="combobox" aria-expanded={shown} aria-controls={list} aria-autocomplete="list" aria-activedescendant={shown && found[at] ? `${list}-${at}` : undefined}
        autoComplete="off" value={value} placeholder={placeholder} disabled={disabled}
        onFocus={() => setOpen(true)} onClick={() => setOpen(true)} onKeyDown={key}
        onChange={(e) => { onChange(e.target.value); setTyped(true); setOpen(true); setAt(-1); }} />
      {shown && (
        <ul id={list} role="listbox" className="options" aria-label={t("Contacts")}>
          {found.map((c, i) => (
            // mousedown keeps the focus in the field, so the list doesn't close before the click
            <li key={c.name} id={`${list}-${i}`} role="option" aria-selected={i === at} className={i === at ? "on" : undefined}
              ref={i === at ? (el) => el?.scrollIntoView({ block: "nearest" }) : undefined} onMouseDown={(e) => e.preventDefault()} onClick={() => pick(c)}>{c.name}</li>
          ))}
          {found.length === 0 && <li className="muted" role="presentation">{tx("No match. “{0}” is saved as a new name.", value.trim())}</li>}
        </ul>
      )}
    </div>
  );
}
