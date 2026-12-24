import { forgetJoinSecret } from "./join";
import { useQueryClient } from "@tanstack/react-query";
import { Fragment, useEffect, type ReactNode } from "react";
import { Link, NavLink, useLocation, useNavigate } from "react-router";
import { api, type Me } from "./api";
import { Icon, Logo, type IconName } from "./icons";
import { usePopup } from "./popup";
import { dropShared, hasShared } from "./shared";
import { ServerBuild } from "./versions";

interface Module { name: string; icon: IconName; sections: [path: string, label: string][] }

/** The left menu holds the modules; the top menu holds the sections of the open one. */
const modules: Module[] = [
  { name: "Overview", icon: "overview", sections: [["/", "Overview"]] },
  { name: "Finance", icon: "money", sections: [["/ledger", "Ledger"], ["/planned", "Planned"], ["/forecasts", "Forecasts"], ["/accounts", "Accounts"]] },
  { name: "Receipts", icon: "receipts", sections: [["/receipts", "Receipts"]] },
  { name: "Inventory", icon: "inventory", sections: [["/inventory", "Assets"], ["/consumables", "Consumables"], ["/shopping", "Purchase lists"]] },
  { name: "Projects", icon: "projects", sections: [["/projects", "Projects"]] },
  { name: "Documents", icon: "documents", sections: [["/documents", "All documents"], ["/documents/expiring", "Expiring"], ["/documents/receipts", "Receipts"], ["/documents/bin", "Bin"]] },
  { name: "Communities", icon: "communities", sections: [["/communities", "Communities"]] },
  { name: "Settings", icon: "settings", sections: [["/settings/defaults", "Defaults"], ["/settings/lists", "Lists"], ["/settings/receipts", "Agent - OCR"], ["/settings/backups", "Agent - Backup"]] },
];

// The phone bar has room for four modules and the add button; the others are in the account menu there.
const inMenuOnPhones = ["Projects", "Documents", "Communities", "Settings"];

function initials(me?: Me): string {
  const words = (me?.name || me?.email || "?").split(/[\s.@_-]+/).filter(Boolean);
  return ((words[0]?.[0] ?? "?") + (me?.name && words.length > 1 ? words[words.length - 1][0] : words[0]?.[1] ?? "")).toUpperCase();
}

export function Shell({ me, children }: { me?: Me; children: ReactNode }) {
  const { pathname } = useLocation();
  const go = useNavigate();
  // Something shared from another app while signed out is picked up after signing in.
  useEffect(() => { void hasShared().then((yes) => { if (yes && window.location.pathname !== "/receipts") go("/receipts?shared=1", { replace: true }); }); }, [go]);
  // On phones the sections scroll sideways: bring the open one into view.
  useEffect(() => { document.querySelector(".topbar nav [aria-current=page]")?.scrollIntoView({ block: "nearest", inline: "nearest" }); }, [pathname]);
  const current = modules.find((m) => m.sections.some(([path]) => (path === "/" ? pathname === "/" : pathname.startsWith(path))));
  return (
    <div className="shell">
      <div className="side">
        <Link to="/" className="brand"><Logo />cTrack</Link>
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
          <Link to="/" className="brand only-sm" aria-label="cTrack, overview"><Logo size={28} /></Link>
          {current ? (
            <nav aria-label="Sections">
              {current.sections.map(([path, label]) => <NavLink key={path} to={path} end={path === "/" || path === "/documents"}>{label}</NavLink>)}
            </nav>
          ) : <span className="spacer" />}
          <AccountMenu me={me} />
        </header>
        {children}
        {pathname.startsWith("/settings") && <ServerBuild />}
      </div>
    </div>
  );
}

/** The + on phones: scan a receipt or bill with the camera, or type an entry. */
function AddButton() {
  const { box, open, setOpen } = usePopup();
  return (
    <div className="addbox only-sm" ref={box}>
      <button type="button" className="add" aria-label="Quick add" aria-expanded={open} onClick={() => setOpen(!open)}><Icon name={open ? "close" : "plus"} size={26} /></button>
      {open && (
        <div className="menu up">
          <Link to="/scan"><Icon name="camera" size={18} />Scan receipt or bill</Link>
          <Link to="/ledger?new=1" onClick={() => setOpen(false)}><Icon name="money" size={18} />New entry</Link>
        </div>
      )}
    </div>
  );
}

/** What concerns the person: who they are and signing out. How the app behaves lives under Settings. */
function AccountMenu({ me }: { me?: Me }) {
  const qc = useQueryClient();
  const { box, open, setOpen } = usePopup();

  const signOut = async () => {
    forgetJoinSecret();
    await api.post("/api/logout");
    await dropShared();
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
          <Link to="/projects" className="only-sm"><Icon name="projects" size={18} />Projects</Link>
          <Link to="/documents" className="only-sm"><Icon name="documents" size={18} />Documents</Link>
          <Link to="/communities" className="only-sm"><Icon name="communities" size={18} />Communities</Link>
          <Link to="/settings/defaults" className="only-sm"><Icon name="settings" size={18} />Settings</Link>
          <button type="button" onClick={signOut}><Icon name="out" size={18} />Sign out</button>
        </div>
      )}
    </div>
  );
}
