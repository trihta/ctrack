import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { Navigate, Route, Routes, useLocation } from "react-router";
import { api, ApiError, type Me, type Preferences } from "./api";
import { setFormats } from "./format";
import { follow } from "./languages";
import { Accounts } from "./pages/Accounts";
import { Agents } from "./pages/Agents";
import { Backups } from "./pages/Backups";
import { Analytics } from "./pages/Analytics";
import { Calendar } from "./pages/Calendar";
import { Communities } from "./pages/Communities";
import { CommunityPage } from "./pages/CommunityPage";
import { Dashboard } from "./pages/Dashboard";
import { Defaults } from "./pages/Defaults";
import { Documents } from "./pages/Documents";
import { CostCentrePage } from "./pages/CostCentrePage";
import { CostCentres } from "./pages/CostCentres";
import { ForecastPage } from "./pages/ForecastPage";
import { Forecasts } from "./pages/Forecasts";
import { PageEditor } from "./pages/PageEditor";
import { Join } from "./pages/Join";
import { Customize } from "./pages/Customize";
import { Guide } from "./pages/Guide";
import { Inventory } from "./pages/Inventory";
import { Ledger } from "./pages/Ledger";
import { Lists } from "./pages/Lists";
import { Login } from "./pages/Login";
import { Consumables } from "./pages/Consumables";
import { Planned } from "./pages/Planned";
import { Profile } from "./pages/Profile";
import { ProjectPage } from "./pages/ProjectPage";
import { PluginPage } from "./pages/PluginPage";
import { Plugins } from "./pages/Plugins";
import { Projects } from "./pages/Projects";
import { Receipts } from "./pages/Receipts";
import { Scan } from "./pages/Scan";
import { Shopping } from "./pages/Shopping";
import { Welcome } from "./pages/Welcome";
import { Shell } from "./Shell";
import { Loading } from "./ui";
import { t } from "./t";

/** A link from an invitation is for whoever has it, signed in or not. */
export function App() {
  return useLocation().pathname === "/welcome" ? <Welcome /> : <SignedIn />;
}

function SignedIn() {
  const { pathname } = useLocation();
  // Signed in already, but the sign-in page still has something to show (Login.tsx).
  const [held, setHeld] = useState(false);
  const qc = useQueryClient();
  // Asked whenever the tab is looked at, and again and again after a failure, so that the page goes on by itself.
  const me = useQuery({
    queryKey: ["me"], queryFn: () => api.get<Me>("/api/me"), refetchOnWindowFocus: "always", enabled: !held,
    refetchInterval: (q) => (q.state.status === "error" && (q.state.data || !is401(q.state.error)) ? 5000 : false),
  });
  // Somebody else has signed in, in another tab: nothing of the first person may stay, neither what is shown nor what was typed.
  const first = useRef<string | undefined>(undefined);
  const other = !!me.data && !!first.current && first.current !== me.data.id;
  useEffect(() => {
    if (other) { qc.clear(); window.location.replace("/"); }
    else if (me.data) first.current = me.data.id;
  }, [other, me.data, qc]);

  const prefs = useQuery({ queryKey: ["preferences"], queryFn: () => api.get<Preferences>("/api/preferences"), enabled: !!me.data });
  setFormats(prefs.data?.locale, prefs.data?.defaultCurrency);
  const chosen = prefs.data?.language;
  useEffect(() => { if (chosen) follow(chosen); }, [chosen]);

  const out = is401(me.error);
  // A file shown over the page isn't inside it and would stay in view.
  useEffect(() => { if (out) document.querySelectorAll("dialog").forEach((d) => d.close()); }, [out]);

  if (me.isLoading || prefs.isLoading) return <div className="page"><Loading /></div>;
  if (other) return null;
  if (!me.data) return out ? <Login onHold={setHeld} /> : <div className="page"><p className="error">{t("The server is not reachable. This page retries automatically.")}</p></div>;

  // Signed out in the middle of something: the page is only hidden, so that what was typed is still there after signing in again.
  return (
    <>
      {out && <Login resume onHold={setHeld} />}
      {me.error && !out && <p className="card error offline" role="status">{t("The server is not reachable. Your input has been kept. {app} continues as soon as the connection is restored.")}</p>}
      <div hidden={out}>{pathname === "/scan" ? !out && <Scan /> /* the camera takes the whole screen */ : <Pages me={me.data} />}</div>
    </>
  );
}

const is401 = (e: unknown) => e instanceof ApiError && e.status === 401;

function Pages({ me }: { me: Me }) {
  return (
    <Shell me={me}>
      <Routes>
        <Route path="/" element={<Dashboard />} />
        <Route path="/analytics" element={<Analytics />} />
        <Route path="/calendar" element={<Calendar />} />
        <Route path="/ledger" element={<Ledger />} />
        <Route path="/planned" element={<Planned />} />
        <Route path="/forecasts" element={<Forecasts />} />
        <Route path="/forecasts/:id" element={<ForecastPage />} />
        <Route path="/cost-centres" element={<CostCentres />} />
        <Route path="/cost-centres/:id" element={<CostCentrePage />} />
        <Route path="/accounts" element={<Accounts />} />
        <Route path="/inventory" element={<Inventory />} />
        <Route path="/consumables" element={<Consumables />} />
        <Route path="/shopping" element={<Shopping />} />
        <Route path="/receipts" element={<Receipts />} />
        <Route path="/projects" element={<Projects />} />
        <Route path="/projects/:id" element={<ProjectPage />} />
        <Route path="/documents" element={<Documents view="all" />} />
        <Route path="/documents/expiring" element={<Documents view="expiring" />} />
        <Route path="/documents/receipts" element={<Documents view="receipts" />} />
        <Route path="/documents/page/new" element={<PageEditor />} />
        <Route path="/documents/page/:id" element={<PageEditor />} />
        <Route path="/documents/bin" element={<Documents view="bin" />} />
        <Route path="/communities" element={<Communities />} />
        <Route path="/join" element={<Join />} />
        <Route path="/communities/:id" element={<CommunityPage />} />
        <Route path="/settings/defaults" element={<Defaults />} />
        <Route path="/settings/lists" element={<Lists />} />
        <Route path="/settings/receipts" element={<Agents />} />
        <Route path="/settings/plugins" element={<Plugins />} />
        <Route path="/p/:plugin/:page" element={<PluginPage />} />
        <Route path="/settings/ui" element={<Customize />} />
        <Route path="/settings/backups" element={<Backups />} />
        <Route path="/profile" element={<Profile />} />
        <Route path="/help/:chapter?" element={<Guide />} />
        {/* Addresses from before the new layout. */}
        <Route path="/pantry" element={<Navigate to="/consumables" replace />} />
        <Route path="/agents" element={<Navigate to="/settings/receipts" replace />} />
        <Route path="*" element={<main className="page"><h1>{t("Not found")}</h1></main>} />
      </Routes>
    </Shell>
  );
}
