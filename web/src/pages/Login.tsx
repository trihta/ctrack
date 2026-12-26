import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { ApiError } from "../api";
import { Logo } from "../icons";
import { auth, refusal, type Factor, type Step } from "../signIn";
import { AskForm, CodeField, FactorSetUp, PasswordField, passwordHint, RecoveryCodes } from "../signInParts";
import { ErrorText } from "../ui";
import { app, language, t, tx } from "../t";

type View = { at: "start" } | { at: "code" } | { at: "set-up"; factor: Factor } | { at: "codes"; codes: string[] } | { at: "forgotten" };

/**
 * resume: the session ended while the app was open. Providers open in another tab, so that this one keeps what was typed.
 * onHold: signed in already, but there is something to read first (recovery codes); the app must not go on by itself meanwhile.
 */
export function Login({ resume, onHold }: { resume?: boolean; onHold: (hold: boolean) => void }) {
  const qc = useQueryClient();
  const ways = useQuery({ queryKey: ["sign-in-ways"], queryFn: auth.ways });
  const [view, setView] = useState<View>({ at: "start" });
  const [email, setEmail] = useState("");
  const [note, setNote] = useState<string | null>(null);
  const error = refusal(new URLSearchParams(window.location.search).get("signin_error"));

  const done = () => {
    const url = new URL(window.location.href);
    url.searchParams.delete("signin_error");
    window.history.replaceState(null, "", url);
    onHold(false);
    return qc.invalidateQueries({ queryKey: ["me"] });
  };
  const next = async (step: Step) => {
    if (step === "done") return done();
    setView(step === "code" ? { at: "code" } : { at: "set-up", factor: await auth.setUp() });
  };
  const back = (text: string) => <button type="button" className="plain" onClick={() => setView({ at: "start" })}>{text}</button>;

  return (
    <main className="login">
      <div className="card">
        <h1 className="brand"><Logo size={36} />{app()}</h1>
        {view.at === "start" && (
          <>
            {resume && !ways.data?.demoMinutes ? <p role="status">{t("Your session has ended. Sign in again. Your input has been kept.")}</p> : <p className="muted">{t("The management platform for your household, on your own server.")}</p>}
            {window.location.pathname === "/join" && <p className="empty" role="status">{t("You have been invited to a community. Sign in to view the invitation. The invitation does not create an account: if you do not have one on this server, contact the person who invited you.")}</p>}
            {note && <p className="empty" role="status">{note}</p>}
            {error && !note && <p className="error" role="alert">{error}</p>}
            <ErrorText error={ways.error} />
            {ways.data && <Ways ways={ways.data} resume={resume} email={email} setEmail={setEmail} next={next} forgotten={() => { setNote(null); setView({ at: "forgotten" }); }} />}
          </>
        )}
        {view.at === "code" && <CodeStep next={done} back={back(t("Sign in with another account"))} />}
        {view.at === "set-up" && (
          <>
            <h2>{t("Set up a second factor")}</h2>
            <p>{t("This server requires a code from your phone in addition to your password. You set it up only once.")}</p>
            <FactorSetUp factor={view.factor} below={back(t("Later"))} onConfirm={async (code) => {
              onHold(true);
              try { setView({ at: "codes", codes: (await auth.confirmSetUp(code)).codes }); } catch (e) { onHold(false); throw e; }
            }} />
          </>
        )}
        {view.at === "codes" && <RecoveryCodes codes={view.codes} onDone={() => void done()} />}
        {view.at === "forgotten" && <Forgotten email={email} setEmail={setEmail} back={back(t("Back"))} done={() => { setNote(t("Your new password has been set. Use it to sign in.")); setView({ at: "start" }); }} />}
      </div>
    </main>
  );
}

function Ways({ ways, resume, email, setEmail, next, forgotten }: {
  ways: { methods: { id: string; name: string; host: string | null }[]; password: string | null; dev: boolean; demoMinutes: number | null }; resume?: boolean; email: string; setEmail: (v: string) => void; next: (step: Step) => Promise<unknown>; forgotten: () => void;
}) {
  const [password, setPassword] = useState("");
  const [dev, setDev] = useState("");
  const returnUrl = encodeURIComponent(resume ? "/" : window.location.pathname);
  const tab = resume ? { target: "_blank", rel: "noopener" } : {};
  if (ways.demoMinutes !== null) {
    return (
      <AskForm button={t("Open the demo")} label={t("Demo")} onSubmit={async () => { await auth.demo(language()); await next("done"); }}>
        <p>{resume ? t("This demo has ended and its data has been deleted. You can start a new one.") : t("You get a household of your own with sample data. No registration is required, and other visitors do not see what you enter.")}</p>
        <p className="muted small">{ways.demoMinutes === 60 ? t("Everything is deleted after 1 hour. Do not enter real data.") : ways.demoMinutes % 60 === 0 ? t("Everything is deleted after {0} hours. Do not enter real data.", ways.demoMinutes / 60) : t("Everything is deleted after {0} minutes. Do not enter real data.", ways.demoMinutes)}</p>
      </AskForm>
    );
  }
  return (
    <>
      {ways.methods.map((m, i) => (
        <a key={m.id} className={`btn${i === 0 && ways.password === null ? " primary" : ""}`} href={`/auth/login/${m.id}?returnUrl=${returnUrl}`} {...tab}><span>{tx("Sign in with {0}{1}", m.name, m.host && <span className="muted under">{m.host}</span>)}</span></a>
      ))}
      {resume && ways.methods.length > 0 && <p className="muted small">{t("A new tab opens. Return to this page afterwards.")}</p>}
      {ways.password !== null && (
        <>
          {ways.methods.length > 0 && <p className="or"><span>{t("or")}</span></p>}
          <AskForm button={t("Sign in")} label={t("Sign in with a password")} onSubmit={async () => {
            let step;
            try { step = await auth.signIn(email, password); } catch (e) {
              // Somebody else has signed in in another tab meanwhile.
              if (!(e instanceof ApiError && e.status === 409 && window.confirm(t("{0} Continue?", e.message)))) throw e;
              step = await auth.signIn(email, password, true);
            }
            await next(step.next);
          }}
            below={<button type="button" className="plain" onClick={forgotten}>{t("Forgot your password?")}</button>}>
            <div className="f">
              <label htmlFor="sign-in-email">{t("Email address")}</label>
              <input id="sign-in-email" name="username" type="email" autoComplete="username" autoCapitalize="none" spellCheck={false} required value={email} onChange={(e) => setEmail(e.target.value)} />
            </div>
            <PasswordField label={t("Password")} value={password} onChange={setPassword} />
          </AskForm>
        </>
      )}
      {ways.dev && (
        <form className="stack" onSubmit={(e) => {
          e.preventDefault();
          const url = `/auth/dev?email=${encodeURIComponent(dev)}&returnUrl=${returnUrl}`;
          if (resume) window.open(url, "_blank", "noopener"); else window.location.href = url;
        }}>
          <p className="muted small">{t("Development sign-in (not available in production)")}</p>
          <input type="email" required placeholder={t("you@example.com")} value={dev} onChange={(e) => setDev(e.target.value)} aria-label={t("Email")} />
          <button type="submit">{t("Continue")}</button>
        </form>
      )}
      {ways.methods.length === 0 && ways.password === null && !ways.dev && <p className="error">{t("No sign-in method is configured on this server, or its settings are currently unavailable.")}</p>}
    </>
  );
}

export function CodeStep({ next, back }: { next: () => Promise<unknown>; back?: React.ReactNode }) {
  const [code, setCode] = useState("");
  const [lost, setLost] = useState(false);
  return (
    <AskForm key={String(lost)} button={t("Continue")} label={t("Second factor")} onSubmit={async () => { await auth.code(code); await next(); }}
      below={<><button type="button" className="plain" onClick={() => { setLost(!lost); setCode(""); }}>{lost ? t("Use the authenticator app") : t("Phone not available")}</button>{back}</>}>
      <h2>{lost ? t("Use a recovery code") : t("Your code")}</h2>
      <p>{lost ? t("Enter one of the ten codes you received during setup. Each code can be used once. If you have no codes left, use another sign-in method or ask the server administrator for a link.") : t("Open your authenticator app and enter the code displayed for {app}.")}</p>
      <CodeField label={lost ? t("Recovery code") : t("6-digit code")} recovery={lost} value={code} onChange={setCode} autoFocus />
    </AskForm>
  );
}

function Forgotten({ email, setEmail, back, done }: { email: string; setEmail: (v: string) => void; back: React.ReactNode; done: () => void }) {
  const [code, setCode] = useState("");
  const [password, setPassword] = useState("");
  return (
    <AskForm button={t("Set the new password")} label={t("Reset password")} onSubmit={async () => { await auth.recover(email, code, password); done(); }} below={back}>
      <h2>{t("Forgot your password?")}</h2>
      <p>{t("{app} does not send emails. The following options are available:")}</p>
      <ul className="plain-list">
        <li>{tx("{0} Use one of the ten codes you received when your account was created. Enter it here.", <b>{t("With a recovery code.")}</b>)}</li>
        <li>{tx("{0} If you have connected another method, e.g. Google, sign in with it and set a new password in your profile.", <b>{t("Another sign-in method.")}</b>)}</li>
        <li>{tx("{0} The server administrator can create a link on the server.", <b>{t("A link.")}</b>)}</li>
      </ul>
      <div className="f">
        <label htmlFor="recover-email">{t("Email address")}</label>
        <input id="recover-email" name="username" type="email" autoComplete="username" autoCapitalize="none" spellCheck={false} required value={email} onChange={(e) => setEmail(e.target.value)} />
      </div>
      <CodeField label={t("Recovery code")} recovery value={code} onChange={setCode} />
      <PasswordField label={t("New password")} fresh value={password} onChange={setPassword} hint={passwordHint} />
    </AskForm>
  );
}
