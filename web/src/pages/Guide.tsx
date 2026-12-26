import { useQuery } from "@tanstack/react-query";
import { lazy, Suspense, useEffect } from "react";
import { Link, NavLink, useNavigate, useParams } from "react-router";
import { Choose } from "../Choose";
import { loadGuide } from "../guide";
import { PageHead } from "../panel";
import { ErrorText, Field, Loading } from "../ui";
import { t } from "../t";

const Markdown = lazy(() => import("../Markdown"));

/** How to use the app, a chapter at a time. The question mark at the top opens the one for the page. */
export function Guide() {
  const { chapter } = useParams();
  const go = useNavigate();
  const guide = useQuery({ queryKey: ["guide"], queryFn: loadGuide, staleTime: Infinity });
  const all = guide.data ?? [];
  const at = Math.max(0, all.findIndex((c) => c.id === chapter));
  const open = all[at];
  useEffect(() => { window.scrollTo(0, 0); }, [chapter]);
  return (
    <main className="page">
      <PageHead title={t("User guide")} />
      <ErrorText error={guide.error} />
      {!open ? <Loading /> : (
        <div className="guide">
          <nav aria-label={t("Chapters")} className="hide-phone">{all.map((c) => <NavLink key={c.id} to={`/help/${c.id}`} className={c === open ? "active" : undefined}>{c.title}</NavLink>)}</nav>
          <div className="only-sm"><Field label={t("Chapter")}><Choose value={open.id} onChange={(e) => go(`/help/${e.target.value}`)}>{all.map((c) => <option key={c.id} value={c.id}>{c.title}</option>)}</Choose></Field></div>
          <article>
            <h2>{open.title}</h2>
            <Suspense fallback={<Loading />}><Markdown text={open.text} /></Suspense>
            {all[at + 1] && <p className="next"><span className="muted small">{t("Next chapter")}</span><Link to={`/help/${all[at + 1].id}`}>{all[at + 1].title}</Link></p>}
          </article>
        </div>
      )}
    </main>
  );
}
