import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { ApiError } from "../api";
import { Logo } from "../icons";
import { auth, refusal, type Factor, type Step } from "../signIn";
import { AskForm, CodeField, FactorSetUp, PasswordField, passwordHint, RecoveryCodes } from "../signInParts";
import { ErrorText } from "../ui";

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
        <h1 className="brand"><Logo size={36} />cTrack</h1>
        {view.at === "start" && (
          <>
            {resume ? <p role="status">You were signed out. Sign in again: what you typed is still here.</p> : <p className="muted">Your money, your household, your server.</p>}
            {window.location.pathname === "/join" && <p className="empty" role="status">You have an invitation to a community. Sign in first, then you see it. The invitation doesn't make an account: if you have none here, ask whoever sent it.</p>}
            {note && <p className="empty" role="status">{note}</p>}
            {error && !note && <p className="error" role="alert">{error}</p>}
            <ErrorText error={ways.error} />
            {ways.data && <Ways ways={ways.data} resume={resume} email={email} setEmail={setEmail} next={next} forgotten={() => { setNote(null); setView({ at: "forgotten" }); }} />}
          </>
        )}
        {view.at === "code" && <CodeStep next={done} back={back("Sign in as somebody else")} />}
        {view.at === "set-up" && (
          <>
            <h2>One more thing: a second factor</h2>
            <p>This server asks everybody for a code from their phone besides the password. You set it up once.</p>
            <FactorSetUp factor={view.factor} below={back("Not now")} onConfirm={async (code) => {
              onHold(true);
              try { setView({ at: "codes", codes: (await auth.confirmSetUp(code)).codes }); } catch (e) { onHold(false); throw e; }
            }} />
          </>
        )}
        {view.at === "codes" && <RecoveryCodes codes={view.codes} onDone={() => void done()} />}
        {view.at === "forgotten" && <Forgotten email={email} setEmail={setEmail} back={back("Back")} done={() => { setNote("Your new password is set. Sign in with it."); setView({ at: "start" }); }} />}
      </div>
    </main>
  );
}

function Ways({ ways, resume, email, setEmail, next, forgotten }: {
  ways: { methods: { id: string; name: string; host: string | null }[]; password: string | null; dev: boolean }; resume?: boolean; email: string; setEmail: (v: string) => void; next: (step: Step) => Promise<unknown>; forgotten: () => void;
}) {
  const [password, setPassword] = useState("");
  const [dev, setDev] = useState("");
  const returnUrl = encodeURIComponent(resume ? "/" : window.location.pathname);
  const tab = resume ? { target: "_blank", rel: "noopener" } : {};
  return (
    <>
      {ways.methods.map((m, i) => (
        <a key={m.id} className={`btn${i === 0 && ways.password === null ? " primary" : ""}`} href={`/auth/login/${m.id}?returnUrl=${returnUrl}`} {...tab}><span>Sign in with {m.name}{m.host && <span className="muted under">{m.host}</span>}</span></a>
      ))}
      {resume && ways.methods.length > 0 && <p className="muted small">This opens a new tab. Come back here afterwards.</p>}
      {ways.password !== null && (
        <>
          {ways.methods.length > 0 && <p className="or"><span>or</span></p>}
          <AskForm button="Sign in" label="Sign in with a password" onSubmit={async () => {
            let step;
            try { step = await auth.signIn(email, password); } catch (e) {
              // Somebody else has signed in in another tab meanwhile.
              if (!(e instanceof ApiError && e.status === 409 && window.confirm(`${e.message} Go on?`))) throw e;
              step = await auth.signIn(email, password, true);
            }
            await next(step.next);
          }}
            below={<button type="button" className="plain" onClick={forgotten}>Forgotten your password?</button>}>
            <div className="f">
              <label htmlFor="sign-in-email">E-mail address</label>
              <input id="sign-in-email" name="username" type="email" autoComplete="username" autoCapitalize="none" spellCheck={false} required value={email} onChange={(e) => setEmail(e.target.value)} />
            </div>
            <PasswordField label="Password" value={password} onChange={setPassword} />
          </AskForm>
        </>
      )}
      {ways.dev && (
        <form className="stack" onSubmit={(e) => {
          e.preventDefault();
          const url = `/auth/dev?email=${encodeURIComponent(dev)}&returnUrl=${returnUrl}`;
          if (resume) window.open(url, "_blank", "noopener"); else window.location.href = url;
        }}>
          <p className="muted small">Development sign-in (not available in production)</p>
          <input type="email" required placeholder="you@example.com" value={dev} onChange={(e) => setDev(e.target.value)} aria-label="Email" />
          <button type="submit">Continue</button>
        </form>
      )}
      {ways.methods.length === 0 && ways.password === null && !ways.dev && <p className="error">No way to sign in is set up on this server, or its settings can't be read now.</p>}
    </>
  );
}

export function CodeStep({ next, back }: { next: () => Promise<unknown>; back?: React.ReactNode }) {
  const [code, setCode] = useState("");
  const [lost, setLost] = useState(false);
  return (
    <AskForm key={String(lost)} button="Continue" label="Second factor" onSubmit={async () => { await auth.code(code); await next(); }}
      below={<><button type="button" className="plain" onClick={() => { setLost(!lost); setCode(""); }}>{lost ? "Use the app instead" : "I don't have my phone"}</button>{back}</>}>
      <h2>{lost ? "Use a recovery code" : "Your code"}</h2>
      <p>{lost ? "Type one of the ten codes you kept when you set this up. It works once. No codes any more? Sign in another way, or ask whoever runs this server for a link." : "Open your authenticator app and type the code it shows for cTrack."}</p>
      <CodeField label={lost ? "Recovery code" : "6-digit code"} recovery={lost} value={code} onChange={setCode} autoFocus />
    </AskForm>
  );
}

function Forgotten({ email, setEmail, back, done }: { email: string; setEmail: (v: string) => void; back: React.ReactNode; done: () => void }) {
  const [code, setCode] = useState("");
  const [password, setPassword] = useState("");
  return (
    <AskForm button="Set the new password" label="Forgotten password" onSubmit={async () => { await auth.recover(email, code, password); done(); }} below={back}>
      <h2>Forgotten your password?</h2>
      <p>cTrack sends no e-mails. There are three ways:</p>
      <ul className="plain-list">
        <li><b>With a recovery code.</b> One of the ten you kept when your account was made. Use it here.</li>
        <li><b>Another way to sign in.</b> If you have connected one, like Google, sign in with it and set a new password in your profile.</li>
        <li><b>A link.</b> Whoever runs this server can make one on the server itself.</li>
      </ul>
      <div className="f">
        <label htmlFor="recover-email">E-mail address</label>
        <input id="recover-email" name="username" type="email" autoComplete="username" autoCapitalize="none" spellCheck={false} required value={email} onChange={(e) => setEmail(e.target.value)} />
      </div>
      <CodeField label="Recovery code" recovery value={code} onChange={setCode} />
      <PasswordField label="New password" fresh value={password} onChange={setPassword} hint={passwordHint} />
    </AskForm>
  );
}
