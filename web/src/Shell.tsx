import { useQueryClient } from "@tanstack/react-query";
import { Fragment, useEffect, useRef, useState, type ReactNode } from "react";
import { Link, NavLink, useLocation, useNavigate } from "react-router";
import { api, type Me } from "./api";
import { findBill } from "./bill";
import { Icon, Logo, type IconName } from "./icons";
import { sendReceipt } from "./scans";
import { ErrorText, FileButton } from "./ui";

interface Module { name: string; icon: IconName; sections: [path: string, label: string][] }

/** The left menu holds the modules; the top menu holds the sections of the open one. */
const modules: Module[] = [
  { name: "Overview", icon: "overview", sections: [["/", "Overview"]] },
  { name: "Finance", icon: "money", sections: [["/ledger", "Ledger"], ["/planned", "Planned"], ["/accounts", "Accounts"]] },
  { name: "Receipts", icon: "receipts", sections: [["/receipts", "Receipts"]] },
  { name: "Inventory", icon: "inventory", sections: [["/inventory", "Assets"], ["/consumables", "Consumables"], ["/shopping", "Shopping"]] },
  { name: "Communities", icon: "communities", sections: [["/communities", "Communities"]] },
  { name: "Settings", icon: "settings", sections: [["/settings/lists", "Lists"], ["/settings/receipts", "Receipt reading"]] },
];

// The phone bar has room for four modules and the add button; these two are in the account menu there.
const inMenuOnPhones = ["Communities", "Settings"];

function initials(me?: Me): string {
  const words = (me?.name || me?.email || "?").split(/[\s.@_-]+/).filter(Boolean);
  return ((words[0]?.[0] ?? "?") + (me?.name && words.length > 1 ? words[words.length - 1][0] : words[0]?.[1] ?? "")).toUpperCase();
}

export function Shell({ me, children }: { me?: Me; children: ReactNode }) {
  const { pathname } = useLocation();
  const current = modules.find((m) => m.sections.some(([path]) => (path === "/" ? pathname === "/" : pathname.startsWith(path))));
  return (
    <div className="shell">
      <div className="side">
        <Link to="/" className="brand"><Logo />ctrack</Link>
        <nav aria-label="Main">
          {modules.map((m) => (
            <Fragment key={m.name}>
              {/* Phones: adding an entry is one tap away, in the middle of the bar. */}
              {m.name === "Receipts" && <AddButton />}
              <Link to={m.sections[0][0]} className={inMenuOnPhones.includes(m.name) ? "hide-phone" : undefined} aria-current={m === current ? "page" : undefined}>
                <Icon name={m.icon} />{m.name}
              </Link>
            </Fragment>
          ))}
        </nav>
      </div>
      <div className="body">
        <header className="topbar">
          <Link to="/" className="brand only-sm" aria-label="ctrack, overview"><Logo size={28} /></Link>
          {current ? (
            <nav aria-label="Sections">
              {current.sections.map(([path, label]) => <NavLink key={path} to={path} end={path === "/"}>{label}</NavLink>)}
            </nav>
          ) : <span className="spacer" />}
          <AccountMenu me={me} />
        </header>
        {children}
      </div>
    </div>
  );
}

/** The + on phones: scan one receipt with the camera, or type an entry. */
function AddButton() {
  const go = useNavigate();
  const qc = useQueryClient();
  const { box, open, setOpen } = usePopup();
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<unknown>(null);

  const scan = async ([file]: File[]) => {
    if (!file) return;
    setSending(true);
    setError(null);
    try {
      // A payment slip is read here, on the phone; everything else goes to the receipt reader.
      const bill = await findBill(file);
      if (bill) {
        setOpen(false);
        go("/planned", { state: { bills: [bill] } });
        return;
      }
      const { id } = await sendReceipt(file);
      await qc.invalidateQueries({ queryKey: ["scans"] });
      setOpen(false);
      go(`/receipts?scan=${id}`);
    } catch (e) {
      setError(e);
    } finally {
      setSending(false);
    }
  };

  return (
    <div className="addbox only-sm" ref={box}>
      <button type="button" className="add" aria-label="Quick add" aria-expanded={open} onClick={() => { setError(null); setOpen(!open); }}><Icon name={open ? "close" : "plus"} size={26} /></button>
      {open && (
        <div className="menu up">
          <FileButton label={sending ? "Reading…" : "Scan receipt or bill"} camera disabled={sending} onFiles={scan} />
          <Link to="/ledger?new=1" onClick={() => setOpen(false)}><Icon name="money" size={18} />New entry</Link>
          <ErrorText error={error} />
        </div>
      )}
    </div>
  );
}

/** A menu that closes on a click elsewhere, on Escape and when the page changes. */
function usePopup() {
  const { pathname } = useLocation();
  const [open, setOpen] = useState(false);
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => setOpen(false), [pathname]);
  useEffect(() => {
    if (!open) return;
    const click = (e: MouseEvent) => { if (!box.current?.contains(e.target as Node)) setOpen(false); };
    const key = (e: KeyboardEvent) => { if (e.key === "Escape") { setOpen(false); box.current?.querySelector("button")?.focus(); } };
    document.addEventListener("mousedown", click);
    document.addEventListener("keydown", key);
    return () => { document.removeEventListener("mousedown", click); document.removeEventListener("keydown", key); };
  }, [open]);
  return { box, open, setOpen };
}

/** What concerns the person: who they are and signing out. How the app behaves lives under Settings. */
function AccountMenu({ me }: { me?: Me }) {
  const qc = useQueryClient();
  const { box, open, setOpen } = usePopup();

  const signOut = async () => {
    await api.post("/api/logout");
    qc.clear();
    window.location.href = "/";
  };

  return (
    <div className="account" ref={box}>
      <button type="button" className="avatar" aria-label="Your account" aria-expanded={open} onClick={() => setOpen(!open)}>{initials(me)}</button>
      {open && (
        <div className="menu">
          <div className="who"><b>{me?.name || me?.email}</b>{me?.name && <span className="muted">{me.email}</span>}</div>
          <Link to="/profile"><Icon name="user" size={18} />Profile</Link>
          <Link to="/communities" className="only-sm"><Icon name="communities" size={18} />Communities</Link>
          <Link to="/settings/lists" className="only-sm"><Icon name="settings" size={18} />Settings</Link>
          <button type="button" onClick={signOut}><Icon name="out" size={18} />Sign out</button>
        </div>
      )}
    </div>
  );
}
