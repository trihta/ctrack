import { useEffect, useState } from "react";
import type { Account } from "./api";
import { Icon } from "./icons";
import { usePopup } from "./popup";
import { t } from "./t";

/** Chooses one, several or all accounts. At least one stays chosen. */
export function AccountPicker({ id, accounts, chosen: applied, onChange: apply }: { id?: string; accounts: Account[]; chosen: string[]; onChange: (ids: string[]) => void }) {
  const { box, open, setOpen } = usePopup();
  // The page behind follows a moment later (it changes the address); the ticks must answer at once.
  const [chosen, setChosen] = useState(applied);
  const key = applied.join();
  useEffect(() => setChosen(key.split(",")), [key]);
  const onChange = (ids: string[]) => { setChosen(ids); apply(ids); };
  const all = chosen.length === accounts.length;
  const names = accounts.filter((a) => chosen.includes(a.id)).map((a) => a.name);
  const toggle = (account: string) => {
    const next = chosen.includes(account) ? chosen.filter((c) => c !== account) : [...chosen, account];
    if (next.length) onChange(next);
  };
  return (
    <div className="picker" ref={box}>
      <button id={id} type="button" aria-expanded={open} onClick={() => setOpen(!open)}>
        <span>{all && accounts.length > 1 ? t("All accounts") : names.join(", ")}</span><Icon name="down" size={16} />
      </button>
      {open && (
        <div className="menu" role="group" aria-label={t("Accounts to show")}>
          {accounts.length > 1 && (
            <label className="check"><input type="checkbox" checked={all} onChange={() => onChange(all ? [accounts[0].id] : accounts.map((a) => a.id))} /><b>{t("All accounts")}</b></label>
          )}
          {accounts.map((a) => (
            <div key={a.id} className="pick">
              <label className="check"><input type="checkbox" checked={chosen.includes(a.id)} disabled={chosen.length === 1 && chosen[0] === a.id} onChange={() => toggle(a.id)} />{a.name}</label>
              {accounts.length > 1 && <button type="button" className="small" aria-label={t("Only {0}", a.name)} onClick={() => { onChange([a.id]); setOpen(false); }}>{t("Only")}</button>}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
