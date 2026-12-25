import { useEffect, useId, useState, type FormEvent, type ReactNode } from "react";
import type { Factor } from "./signIn";
import { ErrorText } from "./ui";
import { t, tx } from "./t";

/** A password with a button to look at it. Managers and pasting work: nothing here gets in their way. */
export function PasswordField({ label, value, onChange, fresh, autoFocus, hint }: {
  label: string; value: string; onChange: (v: string) => void; /** A new one is chosen here. */ fresh?: boolean; autoFocus?: boolean; hint?: ReactNode;
}) {
  const id = useId();
  const [shown, setShown] = useState(false);
  return (
    <div className="f">
      <label htmlFor={id}>{label}</label>
      <div className="password">
        <input id={id} name="password" type={shown ? "text" : "password"} autoComplete={fresh ? "new-password" : "current-password"} required minLength={fresh ? 12 : undefined} maxLength={256}
          autoCapitalize="none" autoCorrect="off" spellCheck={false} autoFocus={autoFocus} value={value} onChange={(e) => onChange(e.target.value)} aria-describedby={hint ? `${id}-hint` : undefined} />
        <button type="button" aria-pressed={shown} aria-label={shown ? t("Hide password") : t("Show password")} onClick={() => setShown(!shown)}>{shown ? t("Hide") : t("Show")}</button>
      </div>
      {hint && <span className="muted small" id={`${id}-hint`}>{hint}</span>}
    </div>
  );
}

export const passwordHint = t("At least 12 characters. Three or four unrelated words are secure and easy to enter.");

export function CodeField({ label = t("6-digit code from the app"), value, onChange, recovery, autoFocus }: { label?: string; value: string; onChange: (v: string) => void; /** A recovery code goes in here too. */ recovery?: boolean; autoFocus?: boolean }) {
  const id = useId();
  return (
    <div className="f">
      <label htmlFor={id}>{label}</label>
      <input id={id} name="code" className="one-time" inputMode={recovery ? "text" : "numeric"} autoComplete="one-time-code" autoCapitalize="characters" autoCorrect="off" spellCheck={false} required maxLength={40}
        autoFocus={autoFocus} value={value} onChange={(e) => onChange(e.target.value)} />
    </div>
  );
}

/** A form with one main button, which can't be pressed twice. The action's error is shown. */
export function AskForm({ button, onSubmit, children, below, label }: { button: string; onSubmit: () => Promise<unknown>; children?: ReactNode; below?: ReactNode; label?: string }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const submit = async (e: FormEvent) => {
    e.preventDefault();
    if (busy) return;
    setBusy(true); setError(null);
    try { await onSubmit(); } catch (x) { setError(x); } finally { setBusy(false); }
  };
  return (
    <form className="stack ask-form" onSubmit={submit} aria-label={label}>
      {children}
      <ErrorText error={error} />
      <button className="primary" disabled={busy}>{busy ? t("Please wait…") : button}</button>
      {below}
    </form>
  );
}

function QrCode({ text }: { text: string }) {
  const [picture, setPicture] = useState<string | null>(null);
  useEffect(() => {
    let gone = false;
    // Drawn here: the secret in it goes to nobody. Loaded only when somebody sets up a second factor.
    void Promise.all([import("zxing-wasm/writer"), import("zxing-wasm/writer/zxing_writer.wasm?url")]).then(async ([{ prepareZXingModule, writeBarcode }, wasm]) => {
      prepareZXingModule({ overrides: { locateFile: () => wasm.default } });
      const { svg } = await writeBarcode(text, { format: "QRCode", options: "ecLevel=M" });
      if (!gone && svg) setPicture("data:image/svg+xml," + encodeURIComponent(svg));
    }).catch(() => { /* typing the key works too */ });
    return () => { gone = true; };
  }, [text]);
  return picture ? <img className="qr" src={picture} alt={t("QR code for the authenticator app")} /> : null;
}

/** Setting up codes from an app: the picture, the key for typing, and the first code as proof. */
export function FactorSetUp({ factor, onConfirm, below }: { factor: Factor; onConfirm: (code: string) => Promise<unknown>; below?: ReactNode }) {
  const [code, setCode] = useState("");
  return (
    <AskForm button={t("Turn on")} label={t("Set up second factor")} onSubmit={() => onConfirm(code)} below={below}>
      <p>{t("1. Install an authenticator app on your phone, e.g. Aegis, 2FAS, Google Authenticator or your password manager.")}</p>
      <p>{tx("2. Scan this code with the app. If you are using this phone: {0}.", <a href={factor.address}>{t("Open it in the app")}</a>)}</p>
      <QrCode text={factor.address} />
      <details><summary>{t("Enter the key manually")}</summary><p className="key">{factor.secret.match(/.{1,4}/g)?.join(" ")}</p></details>
      <p>{t("3. Enter the code displayed in the app.")}</p>
      <CodeField value={code} onChange={setCode} />
    </AskForm>
  );
}

/** Shown once. Going on needs a tick, because there is no second look at them. */
export function RecoveryCodes({ codes, onDone, button = t("Continue"), inPanel }: { codes: string[]; onDone: () => void; button?: string; /** Which has a title of its own. */ inPanel?: boolean }) {
  const [kept, setKept] = useState(false);
  const [copied, setCopied] = useState(false);
  const text = t("Recovery codes for {app} ({0})\r\nEach works once.\r\n\r\n{1}\r\n", window.location.host, codes.join("\r\n"));
  const save = () => {
    const url = URL.createObjectURL(new Blob([text], { type: "text/plain" }));
    const a = document.createElement("a");
    a.href = url; a.download = "ctrack-recovery-codes.txt"; a.click();
    setTimeout(() => URL.revokeObjectURL(url), 10_000);
  };
  return (
    <div className="stack" role="group" aria-label={t("Recovery codes")}>
      {!inPanel && <h2>{t("Your recovery codes")}</h2>}
      <p>{t("Store these codes separately from your phone, on paper or in a password manager. Use them to sign in if you lose your phone, or to set a new password if you forget it. Each code can be used once. Previous codes are no longer valid.")}</p>
      <p>{tx("{0} Anyone who has one of these codes and knows your email address can set a new password for your account.", <b>{t("Store them securely.")}</b>)}</p>
      <ul className="codes">{codes.map((c) => <li key={c}>{c}</li>)}</ul>
      <div className="row">
        <button type="button" onClick={() => void navigator.clipboard.writeText(codes.join("\n")).then(() => setCopied(true), () => { /* not allowed here: they can be marked by hand */ })}>{copied ? t("Copied") : t("Copy")}</button>
        <button type="button" onClick={save}>{t("Save as a file")}</button>
      </div>
      <label className="check"><input type="checkbox" checked={kept} onChange={(e) => setKept(e.target.checked)} />{t("I have stored the codes. They will not be displayed again.")}</label>
      <button type="button" className="primary" disabled={!kept} onClick={onDone}>{button}</button>
    </div>
  );
}
