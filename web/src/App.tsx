import { useQuery } from "@tanstack/react-query";
import { Navigate, Route, Routes, useLocation } from "react-router";
import { api, ApiError, type Me, type Preferences } from "./api";
import { setFormats } from "./format";
import { Accounts } from "./pages/Accounts";
import { Agents } from "./pages/Agents";
import { Backups } from "./pages/Backups";
import { Communities } from "./pages/Communities";
import { CommunityPage } from "./pages/CommunityPage";
import { Dashboard } from "./pages/Dashboard";
import { Defaults } from "./pages/Defaults";
import { Documents } from "./pages/Documents";
import { ForecastPage } from "./pages/ForecastPage";
import { Forecasts } from "./pages/Forecasts";
import { PageEditor } from "./pages/PageEditor";
import { Inventory } from "./pages/Inventory";
import { Ledger } from "./pages/Ledger";
import { Lists } from "./pages/Lists";
import { Login } from "./pages/Login";
import { Consumables } from "./pages/Consumables";
import { Planned } from "./pages/Planned";
import { Profile } from "./pages/Profile";
import { ProjectPage } from "./pages/ProjectPage";
import { Projects } from "./pages/Projects";
import { Receipts } from "./pages/Receipts";
import { Scan } from "./pages/Scan";
import { Shopping } from "./pages/Shopping";
import { Shell } from "./Shell";
import { Loading } from "./ui";

export function App() {
  const { pathname } = useLocation();
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });

  const prefs = useQuery({ queryKey: ["preferences"], queryFn: () => api.get<Preferences>("/api/preferences"), enabled: !!me.data });
  setFormats(prefs.data?.locale, prefs.data?.defaultCurrency);

  if (me.isLoading || prefs.isLoading) return <div className="page"><Loading /></div>;
  if (me.error instanceof ApiError && me.error.status === 401) return <Login />;
  if (me.error) return <div className="page"><p className="error">The server is not reachable. Try again in a moment.</p></div>;

  if (pathname === "/scan") return <Scan />; // the camera takes the whole screen

  return (
    <Shell me={me.data}>
      <Routes>
        <Route path="/" element={<Dashboard />} />
        <Route path="/ledger" element={<Ledger />} />
        <Route path="/planned" element={<Planned />} />
        <Route path="/forecasts" element={<Forecasts />} />
        <Route path="/forecasts/:id" element={<ForecastPage />} />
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
        <Route path="/communities/:id" element={<CommunityPage />} />
        <Route path="/settings/defaults" element={<Defaults />} />
        <Route path="/settings/lists" element={<Lists />} />
        <Route path="/settings/receipts" element={<Agents />} />
        <Route path="/settings/backups" element={<Backups />} />
        <Route path="/profile" element={<Profile />} />
        {/* Addresses from before the new layout. */}
        <Route path="/pantry" element={<Navigate to="/consumables" replace />} />
        <Route path="/agents" element={<Navigate to="/settings/receipts" replace />} />
        <Route path="*" element={<main className="page"><h1>Not found</h1></main>} />
      </Routes>
    </Shell>
  );
}
