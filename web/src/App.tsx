import { useQuery, useQueryClient } from "@tanstack/react-query";
import { NavLink, Route, Routes } from "react-router";
import { api, ApiError, type Me } from "./api";
import { Accounts } from "./pages/Accounts";
import { Agents } from "./pages/Agents";
import { Communities } from "./pages/Communities";
import { Dashboard } from "./pages/Dashboard";
import { Inventory } from "./pages/Inventory";
import { Ledger } from "./pages/Ledger";
import { Login } from "./pages/Login";
import { Pantry } from "./pages/Pantry";
import { Receipts } from "./pages/Receipts";
import { Shopping } from "./pages/Shopping";
import { Loading } from "./ui";

const links: [string, string][] = [
  ["/", "Dashboard"],
  ["/ledger", "Ledger"],
  ["/accounts", "Accounts"],
  ["/inventory", "Inventory"],
  ["/pantry", "Pantry"],
  ["/shopping", "Shopping"],
  ["/receipts", "Receipts"],
  ["/communities", "Communities"],
  ["/agents", "Receipt agents"],
];

export function App() {
  const qc = useQueryClient();
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });

  if (me.isLoading) return <div className="page"><Loading /></div>;
  if (me.error instanceof ApiError && me.error.status === 401) return <Login />;
  if (me.error) return <div className="page"><p className="error">The server is not reachable. Try again in a moment.</p></div>;

  const signOut = async () => {
    await api.post("/api/logout");
    qc.clear();
    window.location.href = "/";
  };

  return (
    <>
      <header className="topbar">
        <div className="in">
          <NavLink to="/" className="brand">ctrack</NavLink>
          <nav className="nav" aria-label="Main">
            {links.map(([to, label]) => (
              <NavLink key={to} to={to} end={to === "/"}>{label}</NavLink>
            ))}
          </nav>
          <span className="spacer" />
          <span className="muted hide-sm">{me.data?.name || me.data?.email}</span>
          <button className="small" onClick={signOut}>Sign out</button>
        </div>
      </header>
      <Routes>
        <Route path="/" element={<Dashboard />} />
        <Route path="/ledger" element={<Ledger />} />
        <Route path="/accounts" element={<Accounts />} />
        <Route path="/inventory" element={<Inventory />} />
        <Route path="/pantry" element={<Pantry />} />
        <Route path="/shopping" element={<Shopping />} />
        <Route path="/receipts" element={<Receipts />} />
        <Route path="/communities" element={<Communities />} />
        <Route path="/agents" element={<Agents />} />
        <Route path="*" element={<div className="page"><h1>Not found</h1></div>} />
      </Routes>
    </>
  );
}
