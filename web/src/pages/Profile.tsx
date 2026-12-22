import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, type Me } from "../api";
import { Section } from "../ui";

export function Profile() {
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });
  return (
    <main className="page narrow">
      <h1>Profile</h1>
      <Section title="You">
        <div className="list">
          <div><span className="muted">Name</span><b>{me.data?.name || "—"}</b></div>
          <div><span className="muted">Email</span><b>{me.data?.email}</b></div>
        </div>
        <p className="muted">Your name and email come from the account you sign in with. Change them there.</p>
      </Section>
      <p className="muted">Defaults, formats, lists and receipt reading are under <Link to="/settings/defaults">Settings</Link>.</p>
    </main>
  );
}
