import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useState, type ReactNode } from "react";
import { useSearchParams } from "react-router";
import { ago, date } from "./format";
import { PanelCard, Split } from "./panel";
import { auth, outcome, type Factor, type MySignIn } from "./signIn";
import { AskForm, CodeField, FactorSetUp, PasswordField, passwordHint, RecoveryCodes } from "./signInParts";
import { ErrorText, Section, useAction } from "./ui";
import { t, tx } from "./t";

type Doing = { what: "confirm"; then?: "reset" | "delete" } | { what: "reset" } | { what: "delete" } | { what: "password" } | { what: "factor"; factor: Factor } | { what: "codes"; codes: string[] } | null;
const key = ["my-sign-in"];

/**
 * How one signs in, the second factor, and where one is signed in. Changes only for some minutes after showing that it is oneself.
 * The rest of the profile comes along, because the forms stand in the panel beside all of it.
 */
export function ProfileSignIn({ before, children, reset }: { before: ReactNode; children: ReactNode; /** The part about starting again, and its form, which needs the same proof as a new password. */ reset: { section: (open: (what: "reset" | "delete") => void) => ReactNode; form: (what: "reset" | "delete", close: () => void) => ReactNode } }) {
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
  if (!d) return <>{before}<Section title={t("Sign-in methods")}><ErrorText error={mine.error} /></Section>{children}</>;
  const fresh = until > Date.now();
  const ways = d.methods.filter((m) => m.connected).length + (d.account ? 1 : 0);
  // There is no second look at the codes.
  const close = () => {
    if (doing?.what === "codes" && !window.confirm(t("The codes are displayed only once. Have you stored them safely?"))) return;
    setDoing(null);
    void refresh();
  };
  const panel = doing?.what === "codes" ? <PanelCard title={t("Recovery codes")} label={t("Recovery codes")} onClose={close}><RecoveryCodes codes={doing.codes} button={t("Done")} inPanel onDone={() => { setDoing(null); void refresh(); }} /></PanelCard>
    : doing?.what === "confirm" && !fresh ? <Confirm mine={d} close={close} go={(id) => go.mutate(() => auth.confirmWith(id))} done={async () => { await refresh(); if (doing.then) return setDoing({ what: doing.then }); setSaid(outcome("confirmed")); setDoing(null); }} />
    : (doing?.what === "reset" || doing?.what === "delete") && fresh ? reset.form(doing.what, close)
    : doing?.what === "password" && fresh ? <NewPassword mine={d} close={close} done={(codes) => { setSaid({ good: true, text: t("Your password has been set. You have been signed out on all other devices.") }); setDoing(codes ? { what: "codes", codes } : null); return refresh(); }} />
    : doing?.what === "factor" && fresh ? (
      <PanelCard title={t("Set up second factor")} label={t("Second factor")} onClose={close}>
        <FactorSetUp factor={doing.factor} onConfirm={async (code) => setDoing({ what: "codes", codes: (await auth.confirmFactor(code)).codes })} below={<button type="button" onClick={close}>{t("Cancel")}</button>} />
      </PanelCard>
    ) : null;

  return (
    <Split panel={panel} id={doing?.what ?? ""} onClose={close}>
      {before}
      <Section title={t("Sign-in methods")}>
        {d.account?.resetAt && (
          <div className="card notice" role="alert">
            <p>{tx("{0} If this was not you, set a new password immediately and contact the server administrator.", <b>{tx("On {0}, your password was set using a link created on the server.", date(d.account.resetAt.slice(0, 10)))}</b>)}</p>
            <div className="row"><button type="button" onClick={() => change.mutate(auth.resetSeen)}>{t("Dismiss")}</button></div>
          </div>
        )}
        {said && <p className={said.good ? "empty" : "error"} role={said.good ? "status" : "alert"}>{said.text}</p>}
        <ErrorText error={go.error ?? change.error} />
        {!fresh && <div className="row"><span className="muted">{t("Confirm your identity before making changes.")}</span><button type="button" className="small" onClick={() => setDoing({ what: "confirm" })}>{t("Edit")}</button></div>}
        <div className="list">
          {d.methods.map((m) => (
            <div key={m.provider}>
              <span><b>{m.name}</b><span className="muted under">{m.connected ? (m.label || t("Connected")) : t("Not connected")}{m.host && `, ${m.host}`}{!m.on && t(". Currently disabled on this server")}</span></span>
              {fresh && (m.connected
                ? ways > 1 && <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm(t("Stop signing in with {0}? You will be signed out on all other devices.", m.name))) change.mutate(() => auth.disconnect(m.provider)); }}>{t("Disconnect")}</button>
                : m.on && <button type="button" className="small" disabled={go.isPending} onClick={() => {
                    // Whoever vouches for a person can sign in as them.
                    if (!m.host || window.confirm(t("Connect {0}? The operator of {1} will be able to sign in to your account. Connect only a service that you trust.", m.name, m.host))) go.mutate(() => auth.connect(m.id));
                  }}>{t("Connect")}</button>)}
            </div>
          ))}
          {(d.account || (d.password && d.canAddPassword)) && (
            <div>
              <span><b>{t("Password")}</b><span className="muted under">{d.account ? t("{0}, set on {1}", d.account.email, date(d.account.setAt.slice(0, 10))) : t("None")}{d.account && !d.password && t(". Currently disabled on this server")}</span></span>
              {fresh && (
                <span className="row end">
                  {d.password && <button type="button" className="small" onClick={() => setDoing({ what: "password" })}>{d.account ? t("Change") : t("Add")}</button>}
                  {d.account && ways > 1 && <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm(t("Remove your password, second factor and recovery codes? You will be able to sign in only with your remaining methods and will be signed out on all other devices."))) change.mutate(() => auth.disconnect("local")); }}>{t("Remove")}</button>}
                </span>
              )}
            </div>
          )}
          {d.account && d.password && (d.account.factorSince || d.password.factor !== "off") && (
            <div>
              <span><b>{t("Second factor")}</b><span className="muted under">{d.account.factorSince ? t("Codes from an app, since {0}", date(d.account.factorSince.slice(0, 10))) : t("Off. A code from your phone protects your account even if your password becomes known.")}</span></span>
              {fresh && (d.account.factorSince
                ? <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm(d.password?.factor === "required" ? t("Turn off to set it up on another phone? You will be asked for it at your next sign-in.") : t("Turn off the second factor? Your account will then be protected only by your password."))) change.mutate(auth.factorOff); }}>{t("Turn off")}</button>
                : <button type="button" className="small" disabled={change.isPending} onClick={() => change.mutate(async () => setDoing({ what: "factor", factor: await auth.factor() }))}>{t("Set up")}</button>)}
            </div>
          )}
          {d.account && (
            <div>
              <span><b>{t("Recovery codes")}</b><span className={`under ${d.account.codesLeft < 3 ? "warn" : "muted"}`}>{tx("{0} of 10 remaining. For use if you lose your phone or forget your password.", d.account.codesLeft)}</span></span>
              {fresh && d.password && <button type="button" className="small" disabled={change.isPending} onClick={() => { if (window.confirm(t("Create new codes? The existing codes will no longer be valid."))) change.mutate(async () => setDoing({ what: "codes", codes: (await auth.newCodes()).codes })); }}>{t("Create new codes")}</button>}
            </div>
          )}
        </div>
      </Section>
      <Section title={t("Active sessions")} actions={d.sessions.length > 1 && <button type="button" className="small" disabled={change.isPending} onClick={() => change.mutate(() => auth.endSessions(null))}>{t("Sign out other devices")}</button>}>
        <div className="list">
          {d.sessions.map((s) => (
            <div key={s.id}>
              <span><b>{s.device}</b><span className="muted under">{tx("{0}. Signed in {1}, {2}", s.current ? t("This device") : t("Last used {0}", ago(s.lastUsedAt)), ago(s.createdAt), s.method)}</span></span>
              {!s.current && <button type="button" className="small" disabled={change.isPending} onClick={() => change.mutate(() => auth.endSessions(s.id))}>{t("Sign out")}</button>}
            </div>
          ))}
        </div>
        <p className="muted small">{t("You are signed out after 8 hours of inactivity, and after 30 days at the latest.")}</p>
      </Section>
      {children}
      {reset.section((what) => setDoing(fresh ? { what } : { what: "confirm", then: what }))}
    </Split>
  );
}

function Confirm({ mine, go, done, close }: { mine: MySignIn; go: (id: string) => void; done: () => Promise<unknown>; close: () => void }) {
  const [password, setPassword] = useState("");
  const [code, setCode] = useState("");
  const others = mine.methods.filter((m) => m.connected && m.on);
  return (
    <PanelCard title={t("Confirm your identity")} label={t("Confirm your identity")} onClose={close}>
      {mine.account && mine.password && (
        <AskForm button={t("Confirm")} label={t("Confirm with your password")} onSubmit={async () => { await auth.confirm(password, code); await done(); }}>
          <input type="text" name="username" autoComplete="username" value={mine.account.email} readOnly hidden />
          <PasswordField label={t("Password")} value={password} onChange={setPassword} autoFocus />
          {mine.account.factorSince && <CodeField label={t("6-digit code, or a recovery code")} recovery value={code} onChange={setCode} />}
        </AskForm>
      )}
      {others.map((m) => <button type="button" key={m.id} onClick={() => go(m.id)}>{tx("Confirm with {0}", m.name)}</button>)}
      <button type="button" onClick={close}>{t("Cancel")}</button>
    </PanelCard>
  );
}

function NewPassword({ mine, close, done }: { mine: MySignIn; close: () => void; done: (codes: string[] | null) => Promise<unknown> }) {
  const [password, setPassword] = useState("");
  return (
    <PanelCard title={mine.account ? t("Change the password") : t("Add a password")} label={t("New password")} onClose={close}>
      {!mine.account && <p className="muted">{t("You will also be able to sign in with your email address and this password. Your other sign-in methods are not affected.")}</p>}
      <AskForm button={mine.account ? t("Change the password") : t("Add the password")} label={t("New password")} onSubmit={async () => done((await auth.setPassword(password)).codes)} below={<button type="button" onClick={close}>{t("Cancel")}</button>}>
        <input type="text" name="username" autoComplete="username" value={mine.account?.email ?? ""} readOnly hidden />
        <PasswordField label={t("New password")} fresh value={password} onChange={setPassword} hint={passwordHint} autoFocus />
      </AskForm>
    </PanelCard>
  );
}
