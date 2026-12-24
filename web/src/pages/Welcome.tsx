import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Logo } from "../icons";
import { auth, type Factor, type Step } from "../signIn";
import { AskForm, FactorSetUp, PasswordField, passwordHint, RecoveryCodes } from "../signInParts";
import { ErrorText, Loading } from "../ui";
import { CodeStep } from "./Login";

/**
 * Where a link from an invitation or from the server's command leads. The secret stands behind the # of the address, which browsers
 * send to nobody. It is taken out of the address at once, but some browsers keep the first address in their history all the same:
 * so a link works for one more hour once it has been opened (0033_sign_in.sql, link_good).
 */
const secret = window.location.pathname === "/welcome" ? window.location.hash.slice(1) : "";
if (secret) window.history.replaceState(null, "", "/welcome");

export function Welcome() {
  const link = useQuery({ queryKey: ["welcome"], queryFn: () => auth.link(secret), enabled: secret !== "", retry: false, staleTime: Infinity, refetchOnWindowFocus: false });
  const [name, setName] = useState<string | null>(null);
  const [password, setPassword] = useState("");
  const [going, setGoing] = useState(false);
  const [codes, setCodes] = useState<{ list: string[]; then: Step } | null>(null);
  const [step, setStep] = useState<"code" | { factor: Factor } | null>(null);
  const home = () => { window.location.replace("/"); return Promise.resolve(); };

  let inside;
  if (step === "code") inside = <CodeStep next={home} />;
  else if (step) {
    inside = (
      <>
        <h2>One more thing: a second factor</h2>
        <p>This server asks everybody for a code from their phone besides the password. You set it up once.</p>
        <FactorSetUp factor={step.factor} onConfirm={async (code) => { setCodes({ list: (await auth.confirmSetUp(code)).codes, then: "done" }); setStep(null); }} />
      </>
    );
  } else if (codes) {
    inside = codes.then === "set-up"
      // Setting up the second factor makes new codes, so showing these would only confuse.
      ? <AskForm button="Continue" onSubmit={async () => setStep({ factor: await auth.setUp() })}><h2>Your password is set</h2><p>Next you set up the codes from your phone that this server asks for.</p></AskForm>
      : <RecoveryCodes codes={codes.list} onDone={() => { if (codes.then === "code") setStep("code"); else void home(); }} />;
  } else if (!secret || link.error) {
    inside = <>{secret ? <ErrorText error={link.error} /> : <p>Open the whole link you were sent. If you have opened it before, <a href="/">sign in</a> instead.</p>}<a className="btn" href="/">To the sign-in page</a></>;
  } else if (!link.data) inside = <Loading />;
  else if (link.data.signedInAs && !going) {
    inside = (
      <>
        <h2>{link.data.signedInAs} is signed in here</h2>
        <p>This link is for {link.data.email}. Is that not you? Then close this page. If you go on, {link.data.signedInAs} is signed out in this browser.</p>
        <button type="button" className="primary" onClick={() => setGoing(true)}>Go on as {link.data.email}</button>
        <a className="btn" href="/">Back to cTrack</a>
      </>
    );
  }
  else {
    const invited = link.data.kind === "invite";
    inside = (
      <AskForm button={invited ? "Make my account" : "Set the new password"} label={invited ? "Invitation" : "New password"} onSubmit={async () => {
        const r = await auth.acceptLink(secret, name ?? link.data.name, password, going);
        setCodes({ list: r.codes, then: r.next });
      }}>
        <h2>{invited ? "Welcome to cTrack" : "Set a new password"}</h2>
        <p>{invited ? "You were invited. Choose a password that only you know. Whoever invited you can never see it, nor what you enter here." : `For ${link.data.name || "your account"}. Everywhere you are signed in now you will be signed out.`}</p>
        <div className="f">
          <label htmlFor="welcome-email">You sign in with this address</label>
          <input id="welcome-email" name="username" type="email" autoComplete="username" readOnly value={link.data.email} />
        </div>
        {invited && (
          <div className="f">
            <label htmlFor="welcome-name">Your name, as others see it</label>
            <input id="welcome-name" name="name" autoComplete="name" required maxLength={200} value={name ?? link.data.name} onChange={(e) => setName(e.target.value)} />
          </div>
        )}
        <PasswordField label="New password" fresh value={password} onChange={setPassword} hint={passwordHint} />
      </AskForm>
    );
  }
  return <main className="login"><div className="card"><h1 className="brand"><Logo size={36} />cTrack</h1>{inside}</div></main>;
}
