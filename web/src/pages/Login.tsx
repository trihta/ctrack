import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { api } from "../api";
import { Logo } from "../icons";

/** resume: the session ended while the app was open. Signing in happens in another tab, so that this one keeps what was typed. */
export function Login({ resume }: { resume?: boolean }) {
  const providers = useQuery({ queryKey: ["providers"], queryFn: () => api.get<string[]>("/auth/providers") });
  const [email, setEmail] = useState("");
  const returnUrl = encodeURIComponent(resume ? "/" : window.location.pathname);
  const tab = resume ? { target: "_blank", rel: "noopener" } : {};
  const signinError = new URLSearchParams(window.location.search).get("signin_error");

  return (
    <main className="login">
      <div className="card">
        <h1 className="brand"><Logo size={36} />cTrack</h1>
        {resume ? <p role="status">You were signed out. Sign in in a new tab, then come back here: what you typed is still here.</p>
          : <p className="muted">Your money, your household, your server.</p>}
        {providers.data?.includes("google") && (
          <a className="btn primary" href={`/auth/login/google?returnUrl=${returnUrl}`} {...tab}>Sign in with Google</a>
        )}
        {providers.data?.includes("entra") && (
          <a className="btn" href={`/auth/login/entra?returnUrl=${returnUrl}`} {...tab}>Sign in with Microsoft</a>
        )}
        {providers.data?.includes("dev") && (
          <form
            className="stack"
            onSubmit={(e) => {
              e.preventDefault();
              const url = `/auth/dev?email=${encodeURIComponent(email)}&returnUrl=${returnUrl}`;
              if (resume) window.open(url, "_blank", "noopener"); else window.location.href = url;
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
