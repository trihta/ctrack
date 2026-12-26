import { forgetJoinSecret } from "./join";
import { useQueryClient } from "@tanstack/react-query";
import { Fragment, useEffect, type ReactNode } from "react";
import { Link, NavLink, useLocation, useNavigate } from "react-router";
import { api, type Me } from "./api";
import { time } from "./format";
import { chapterOf } from "./guide";
import { Icon, Logo } from "./icons";
import { barOf, moduleOf, modules, placeOf, sectionOf } from "./places";
import { useModules } from "./plugins";
import { usePopup } from "./popup";
import { dropShared, hasShared } from "./shared";
import { useDefaults } from "./ui";
import { ServerBuild } from "./versions";
import { app, t } from "./t";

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
  const all = useModules();
  // A plugin's page that isn't in the menu is opened from Settings.
  const current = moduleOf(pathname, all) ?? (pathname.startsWith("/p/") ? all.find((m) => m.id === "settings") : undefined);
  const bar = barOf(useDefaults().phoneBar);
  // The place that is open, or else the first one that belongs to the same module.
  const section = sectionOf(pathname);
  const lit = bar.find((p) => p === section) ?? bar.find((p) => moduleOf(p)?.id === current?.id);
  return (
    <div className="shell">
      <div className="side">
        <Link to="/" className="brand"><Logo />{app()}</Link>
        <nav aria-label={t("Main")} className="hide-phone">
          {all.map((m) => <Link key={m.name} to={m.sections[0][0]} aria-current={m === current ? "page" : undefined}><Icon name={m.icon} />{m.name}</Link>)}
        </nav>
        {/* Phones: four places of one's choice, and adding something one tap away in the middle. */}
        <nav aria-label={t("Main")} className="only-sm">
          {bar.map((path, i) => {
            const place = placeOf(path)!;
            return (
              <Fragment key={path}>
                {i === 2 && <AddButton />}
                <Link to={path} aria-current={path === lit ? "page" : undefined}><Icon name={place.icon} />{place.short}</Link>
              </Fragment>
            );
          })}
        </nav>
      </div>
      <div className="body">
        <header className="topbar">
          <Link to="/" className="brand only-sm" aria-label={t("{app}, overview")}><Logo size={28} /></Link>
          {current ? (
            <nav aria-label={t("Sections")}>
              {current.sections.map(([path, label]) => <NavLink key={path} to={path} end={path === "/" || path === "/documents"}>{label}</NavLink>)}
            </nav>
          ) : <span className="spacer" />}
          {!pathname.startsWith("/help") && <Link to={`/help/${chapterOf(pathname)}`} className="help" aria-label={t("Help for this page")} title={t("Help for this page")}><Icon name="help" size={22} /></Link>}
          <AccountMenu me={me} bar={bar} />
        </header>
        {me?.demoEndsAt && <p className="demo" role="note">{t("Demo with sample data. It will be deleted at {0}. Do not enter real data.", time(me.demoEndsAt))}</p>}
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
      <button type="button" className="add" aria-label={t("Quick add")} aria-expanded={open} onClick={() => setOpen(!open)}><Icon name={open ? "close" : "plus"} size={26} /></button>
      {open && (
        <div className="menu up">
          <Link to="/scan"><Icon name="camera" size={18} />{t("Scan receipt or bill")}</Link>
          <Link to="/ledger?new=1" onClick={() => setOpen(false)}><Icon name="money" size={18} />{t("New entry")}</Link>
        </div>
      )}
    </div>
  );
}

/** What concerns the person: who they are and signing out. How the app behaves lives under Settings. */
function AccountMenu({ me, bar }: { me?: Me; bar: string[] }) {
  // On phones: the modules that no place in the bar leads to.
  const others = modules.filter((m) => !bar.some((p) => moduleOf(p) === m));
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
      <button type="button" className="avatar" aria-label={t("Your account")} aria-expanded={open} onClick={() => setOpen(!open)}>{initials(me)}</button>
      {open && (
        <div className="menu">
          <div className="who"><b>{me?.name || me?.email}</b>{me?.name && <span className="muted">{me.email}</span>}</div>
          <Link to="/profile"><Icon name="user" size={18} />{t("Profile")}</Link>
          <Link to="/help"><Icon name="help" size={18} />{t("User guide")}</Link>
          {others.map((m) => <Link key={m.name} to={m.sections[0][0]} className="only-sm"><Icon name={m.icon} size={18} />{m.name}</Link>)}
          <Link to="/settings/ui" className="only-sm"><Icon name="edit" size={18} />{t("Change the bottom bar")}</Link>
          <button type="button" onClick={signOut}><Icon name="out" size={18} />{t("Sign out")}</button>
        </div>
      )}
    </div>
  );
}
