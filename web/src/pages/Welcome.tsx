import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Logo } from "../icons";
import { auth, type Factor, type Step } from "../signIn";
import { AskForm, FactorSetUp, PasswordField, passwordHint, RecoveryCodes } from "../signInParts";
import { ErrorText, Loading } from "../ui";
import { CodeStep } from "./Login";
import { app, t, tx } from "../t";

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
        <h2>{t("One more thing: a second factor")}</h2>
        <p>{t("This server asks everybody for a code from their phone besides the password. You set it up once.")}</p>
        <FactorSetUp factor={step.factor} onConfirm={async (code) => { setCodes({ list: (await auth.confirmSetUp(code)).codes, then: "done" }); setStep(null); }} />
      </>
    );
  } else if (codes) {
    inside = codes.then === "set-up"
      // Setting up the second factor makes new codes, so showing these would only confuse.
      ? <AskForm button={t("Continue")} onSubmit={async () => setStep({ factor: await auth.setUp() })}><h2>{t("Your password is set")}</h2><p>{t("Next you set up the codes from your phone that this server asks for.")}</p></AskForm>
      : <RecoveryCodes codes={codes.list} onDone={() => { if (codes.then === "code") setStep("code"); else void home(); }} />;
  } else if (!secret || link.error) {
    inside = <>{secret ? <ErrorText error={link.error} /> : <p>{tx("Open the whole link you were sent. If you have opened it before, {0} instead.", <a href="/">{t("sign in")}</a>)}</p>}<a className="btn" href="/">{t("To the sign-in page")}</a></>;
  } else if (!link.data) inside = <Loading />;
  else if (link.data.signedInAs && !going) {
    inside = (
      <>
        <h2>{tx("{0} is signed in here", link.data.signedInAs)}</h2>
        <p>{tx("This link is for {0}. Is that not you? Then close this page. If you go on, {1} is signed out in this browser.", link.data.email, link.data.signedInAs)}</p>
        <button type="button" className="primary" onClick={() => setGoing(true)}>{tx("Go on as {0}", link.data.email)}</button>
        <a className="btn" href="/">{t("Back to {app}")}</a>
      </>
    );
  }
  else {
    const invited = link.data.kind === "invite";
    inside = (
      <AskForm button={invited ? t("Make my account") : t("Set the new password")} label={invited ? t("Invitation") : t("New password")} onSubmit={async () => {
        const r = await auth.acceptLink(secret, name ?? link.data.name, password, going);
        setCodes({ list: r.codes, then: r.next });
      }}>
        <h2>{invited ? t("Welcome to {app}") : t("Set a new password")}</h2>
        <p>{invited ? t("You were invited. Choose a password that only you know. Whoever invited you can never see it, nor what you enter here.") : t("For {0}. Everywhere you are signed in now you will be signed out.", link.data.name || t("your account"))}</p>
        <div className="f">
          <label htmlFor="welcome-email">{t("You sign in with this address")}</label>
          <input id="welcome-email" name="username" type="email" autoComplete="username" readOnly value={link.data.email} />
        </div>
        {invited && (
          <div className="f">
            <label htmlFor="welcome-name">{t("Your name, as others see it")}</label>
            <input id="welcome-name" name="name" autoComplete="name" required maxLength={200} value={name ?? link.data.name} onChange={(e) => setName(e.target.value)} />
          </div>
        )}
        <PasswordField label={t("New password")} fresh value={password} onChange={setPassword} hint={passwordHint} />
      </AskForm>
    );
  }
  return <main className="login"><div className="card"><h1 className="brand"><Logo size={36} />{app()}</h1>{inside}</div></main>;
}
