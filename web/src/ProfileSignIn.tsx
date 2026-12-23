import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { useSearchParams } from "react-router";
import { ago, date } from "./format";
import { auth, outcome, type Factor, type MySignIn } from "./signIn";
import { AskForm, CodeField, FactorSetUp, PasswordField, passwordHint, RecoveryCodes } from "./signInParts";
import { ErrorText, Section, useAction } from "./ui";

type Doing = { what: "password" } | { what: "factor"; factor: Factor } | { what: "codes"; codes: string[] } | null;
const key = ["my-sign-in"];

/** How one signs in, the second factor, and where one is signed in. Changes only for some minutes after showing that it is oneself. */
export function ProfileSignIn() {
  const qc = useQueryClient();
  const mine = useQuery({ queryKey: key, queryFn: auth.mine });
  const [params, setParams] = useSearchParams();
  const [said, setSaid] = useState(() => outcome(params.get("signin")));
  const [doing, setDoing] = useState<Doing>(null);
  const [, tick] = useState(0);
  useEffect(() => { if (params.has("signin")) setParams({}, { replace: true }); }, [params, setParams]);
  // The time for changes runs out while the page is open.
  const until = mine.data ? new Date(mine.data.freshUntil).getTime() : 0;
  useEffect(() => {
    const left = until - Date.now();
    if (left <= 0) return;
    const timer = setTimeout(() => tick((n) => n + 1), left + 100);
    return () => clearTimeout(timer);
  }, [until]);

  const go = useAction(async (to: () => Promise<{ url: string }>) => { window.location.href = (await to()).url; }, []);
  const change = useAction(async (what: () => Promise<unknown>) => { setSaid(null); await what(); }, [key]);
  const refresh = () => qc.invalidateQueries({ queryKey: key });

  const d = mine.data;
  if (!d) return <Section title="How I sign in"><ErrorText error={mine.error} /></Section>;
  const fresh = until > Date.now();
  const ways = d.methods.filter((m) => m.connected).length + (d.account ? 1 : 0);
  // The codes are shown whatever happens to the rest: there is no second look at them.
  if (doing?.what === "codes") return <Section title="How I sign in"><div className="card"><RecoveryCodes codes={doing.codes} button="Done" onDone={() => { setDoing(null); void refresh(); }} /></div></Section>;

  return (
    <>
      <Section title="How I sign in">
        {d.account?.resetAt && (
          <div className="card notice" role="alert">
            <p><b>On {date(d.account.resetAt.slice(0, 10))} your password was set with a link made on the server.</b> If that was not you, set a new one now and speak with whoever runs this server.</p>
            <div className="row"><button type="button" onClick={() => change.mutate(auth.resetSeen)}>I know about it</button></div>
          </div>
        )}
        {said && <p className={said.good ? "empty" : "error"} role={said.good ? "status" : "alert"}>{said.text}</p>}
        <ErrorText error={go.error ?? change.error} />
        {!fresh && <Confirm mine={d} go={(id) => go.mutate(() => auth.confirmWith(id))} done={() => { setSaid(outcome("confirmed")); return refresh(); }} />}
        <div className="list">
          {d.methods.map((m) => (
            <div key={m.provider}>
              <span><b>{m.name}</b><span className="muted under">{m.connected ? (m.label || "Connected") : "Not connected"}{!m.on && ". Switched off on this server at present"}</span></span>
              {fresh && (m.connected
                ? ways > 1 && <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm(`Stop signing in with ${m.name}? Everywhere else you are signed out.`)) change.mutate(() => auth.disconnect(m.provider)); }}>Disconnect</button>
                : m.on && <button type="button" className="small" disabled={go.isPending} onClick={() => go.mutate(() => auth.connect(m.id))}>Connect</button>)}
            </div>
          ))}
          {(d.password || d.account) && (
            <div>
              <span><b>Password</b><span className="muted under">{d.account ? `${d.account.email}, set on ${date(d.account.setAt.slice(0, 10))}` : "None"}{d.account && !d.password && ". Switched off on this server at present"}</span></span>
              {fresh && (
                <span className="row end">
                  {d.password && <button type="button" className="small" onClick={() => setDoing({ what: "password" })}>{d.account ? "Change" : "Add"}</button>}
                  {d.account && ways > 1 && <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm("Remove your password, its second factor and the recovery codes? You sign in only with the other ways then, and everywhere else you are signed out.")) change.mutate(() => auth.disconnect("local")); }}>Remove</button>}
                </span>
              )}
            </div>
          )}
          {d.account && d.password && (d.account.factorSince || d.password.factor !== "off") && (
            <div>
              <span><b>Second factor</b><span className="muted under">{d.account.factorSince ? `Codes from an app, since ${date(d.account.factorSince.slice(0, 10))}` : "Off. With a code from your phone nobody gets in with your password alone"}</span></span>
              {fresh && (d.account.factorSince
                ? <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm(d.password?.factor === "required" ? "Switch it off to set it up on another phone? You are asked for it at your next sign-in." : "Switch off the second factor? Your password alone is enough then.")) change.mutate(auth.factorOff); }}>Switch off</button>
                : <button type="button" className="small" disabled={change.isPending} onClick={() => change.mutate(async () => setDoing({ what: "factor", factor: await auth.factor() }))}>Set up</button>)}
            </div>
          )}
          {d.account && (
            <div>
              <span><b>Recovery codes</b><span className={`under ${d.account.codesLeft < 3 ? "warn" : "muted"}`}>{d.account.codesLeft} of 10 left. For a lost phone or a forgotten password</span></span>
              {fresh && d.password && <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm("Make new codes? The ones you have don't work any more then.")) change.mutate(async () => setDoing({ what: "codes", codes: (await auth.newCodes()).codes })); }}>Make new ones</button>}
            </div>
          )}
        </div>
        {fresh && doing?.what === "password" && <NewPassword mine={d} close={() => setDoing(null)} done={(codes) => { setSaid({ good: true, text: "Your password is set. Everywhere else you are signed out." }); setDoing(codes ? { what: "codes", codes } : null); return refresh(); }} />}
        {fresh && doing?.what === "factor" && (
          <div className="card">
            <h3>Set up the second factor</h3>
            <FactorSetUp factor={doing.factor} onConfirm={async (code) => setDoing({ what: "codes", codes: (await auth.confirmFactor(code)).codes })} below={<button type="button" onClick={() => setDoing(null)}>Cancel</button>} />
          </div>
        )}
      </Section>
      <Section title="Where I am signed in" actions={d.sessions.length > 1 && <button type="button" className="small" disabled={change.isPending} onClick={() => change.mutate(() => auth.endSessions(null))}>Sign out everywhere else</button>}>
        <div className="list">
          {d.sessions.map((s) => (
            <div key={s.id}>
              <span><b>{s.device}</b><span className="muted under">{s.current ? "Here, now" : `Last used ${ago(s.lastUsedAt)}`}. Signed in {ago(s.createdAt)}, {s.method}</span></span>
              {!s.current && <button type="button" className="small" disabled={change.isPending} onClick={() => change.mutate(() => auth.endSessions(s.id))}>Sign out</button>}
            </div>
          ))}
        </div>
        <p className="muted small">You are signed out after 8 hours without using cTrack, and after 30 days in any case.</p>
      </Section>
    </>
  );
}

function Confirm({ mine, go, done }: { mine: MySignIn; go: (id: string) => void; done: () => Promise<unknown> }) {
  const [open, setOpen] = useState(false);
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const others = mine.methods.filter((m) => m.connected && m.on);
  if (!open) return <div className="row"><span className="muted">To change something, show first that it is you.</span><button type="button" className="small" onClick={() => setOpen(true)}>Make changes</button></div>;
  return (
    <div className="card">
      <h3>Is it you?</h3>
      {mine.account && mine.password && (
        <AskForm button="Confirm" label="Confirm with your password" onSubmit={async () => { await auth.confirm(password, code); await done(); }}>
          <input type="hidden" name="username" autoComplete="username" value={mine.account.email} readOnly />
          <PasswordField label="Password" value={password} onChange={setPassword} autoFocus />
          {mine.account.factorSince && <CodeField label="6-digit code, or a recovery code" recovery value={code} onChange={setCode} />}
        </AskForm>
      )}
      {others.map((m) => <button type="button" key={m.id} onClick={() => go(m.id)}>Confirm with {m.name}</button>)}
      <button type="button" className="plain" onClick={() => setOpen(false)}>Cancel</button>
    </div>
  );
}

function NewPassword({ mine, close, done }: { mine: MySignIn; close: () => void; done: (codes: string[] | null) => Promise<unknown> }) {
  const [password, setPassword] = useState("");
  return (
    <div className="card">
      <h3>{mine.account ? "Change the password" : "Add a password"}</h3>
      {!mine.account && <p className="muted">You can then also sign in with your address and this password. Everything else stays as it is.</p>}
      <AskForm button={mine.account ? "Change the password" : "Add the password"} label="New password" onSubmit={async () => done((await auth.setPassword(password)).codes)} below={<button type="button" onClick={close}>Cancel</button>}>
        <input type="hidden" name="username" autoComplete="username" value={mine.account?.email ?? ""} readOnly />
        <PasswordField label="New password" fresh value={password} onChange={setPassword} hint={passwordHint} autoFocus />
      </AskForm>
    </div>
  );
}
