import { useEffect, useState, type ReactNode } from "react";
import { Icon } from "./icons";
import { usePopup } from "./popup";
import { t } from "./t";

/** Chooses one, several or all of a few things. At least one stays chosen. */
export function Picker({ id, options, chosen: applied, onChange: apply, all: allName, label }: {
  id?: string; options: { id: string; name: string; mark?: ReactNode }[]; chosen: string[]; onChange: (ids: string[]) => void; /** "All accounts" */ all: string; /** What the list is, for a screen reader. */ label: string;
}) {
  const { box, open, setOpen } = usePopup();
  // The page behind may follow a moment later (it changes the address); the ticks must answer at once.
  const [chosen, setChosen] = useState(applied);
  const key = applied.join();
  useEffect(() => setChosen(key.split(",")), [key]);
  const onChange = (ids: string[]) => { setChosen(ids); apply(ids); };
  const all = chosen.length === options.length;
  const names = options.filter((a) => chosen.includes(a.id)).map((a) => a.name);
  const toggle = (one: string) => {
    const next = chosen.includes(one) ? chosen.filter((c) => c !== one) : [...chosen, one];
    if (next.length) onChange(next);
  };
  return (
    <div className="picker" ref={box}>
      <button id={id} type="button" aria-expanded={open} onClick={() => setOpen(!open)}>
        <span>{all && options.length > 1 ? allName : names.join(", ")}</span><Icon name="down" size={16} />
      </button>
      {open && (
        <div className="menu" role="group" aria-label={label}>
          {options.length > 1 && (
            <label className="check"><input type="checkbox" checked={all} onChange={() => onChange(all ? [options[0].id] : options.map((a) => a.id))} /><b>{allName}</b></label>
          )}
          {options.map((a) => (
            <div key={a.id} className="pick">
              <label className="check"><input type="checkbox" checked={chosen.includes(a.id)} disabled={chosen.length === 1 && chosen[0] === a.id} onChange={() => toggle(a.id)} />{a.mark}{a.name}</label>
              {options.length > 1 && <button type="button" className="small" aria-label={t("Only {0}", a.name)} onClick={() => { onChange([a.id]); setOpen(false); }}>{t("Only")}</button>}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
