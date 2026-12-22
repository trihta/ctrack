import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api } from "../api";
import { Logo } from "../icons";

export function Login() {
  const providers = useQuery({ queryKey: ["providers"], queryFn: () => api.get<string[]>("/auth/providers") });
  const [email, setEmail] = useState("");
  const returnUrl = encodeURIComponent(window.location.pathname);
  const signinError = new URLSearchParams(window.location.search).get("signin_error");

  return (
    <main className="login">
      <div className="card">
        <h1 className="brand"><Logo size={36} />cTrack</h1>
        <p className="muted">Your money, your household, your server.</p>
        {providers.data?.includes("google") && (
          <a className="btn primary" href={`/auth/login/google?returnUrl=${returnUrl}`}>Sign in with Google</a>
        )}
        {providers.data?.includes("entra") && (
          <a className="btn" href={`/auth/login/entra?returnUrl=${returnUrl}`}>Sign in with Microsoft</a>
        )}
        {providers.data?.includes("dev") && (
          <form
            className="stack"
            onSubmit={(e) => {
              e.preventDefault();
              window.location.href = `/auth/dev?email=${encodeURIComponent(email)}&returnUrl=${returnUrl}`;
            }}
          >
            <p className="muted small">Development sign-in (not available in production)</p>
            <input type="email" required placeholder="you@example.com" value={email} onChange={(e) => setEmail(e.target.value)} aria-label="Email" />
            <button type="submit">Continue</button>
          </form>
        )}
        {signinError && <p className="error" role="alert">{signinError}</p>}
        {providers.data?.length === 0 && <p className="error">No sign-in method is configured on this server.</p>}
      </div>
    </main>
  );
}
