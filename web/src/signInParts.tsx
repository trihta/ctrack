import { useEffect, useId, useState, type FormEvent, type ReactNode } from "react";
import type { Factor } from "./signIn";
import { ErrorText } from "./ui";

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
        <button type="button" aria-pressed={shown} aria-label={shown ? "Hide the password" : "Show the password"} onClick={() => setShown(!shown)}>{shown ? "Hide" : "Show"}</button>
      </div>
      {hint && <span className="muted small" id={`${id}-hint`}>{hint}</span>}
    </div>
  );
}

export const passwordHint = "At least 12 characters. Three or four words that don't belong together are good, and easy to type.";

export function CodeField({ label = "6-digit code from the app", value, onChange, recovery, autoFocus }: { label?: string; value: string; onChange: (v: string) => void; /** A recovery code goes in here too. */ recovery?: boolean; autoFocus?: boolean }) {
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
      <button className="primary" disabled={busy}>{busy ? "One moment…" : button}</button>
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
  return picture ? <img className="qr" src={picture} alt="QR code for the authenticator app" /> : null;
}

/** Setting up codes from an app: the picture, the key for typing, and the first code as proof. */
export function FactorSetUp({ factor, onConfirm, below }: { factor: Factor; onConfirm: (code: string) => Promise<unknown>; below?: ReactNode }) {
  const [code, setCode] = useState("");
  return (
    <AskForm button="Switch on" label="Set up the second factor" onSubmit={() => onConfirm(code)} below={below}>
      <p>1. Get an authenticator app on your phone if you have none: Aegis, 2FAS, Google Authenticator, or your password manager.</p>
      <p>2. Scan this picture with it. On this phone? <a href={factor.address}>Open it in the app</a>.</p>
      <QrCode text={factor.address} />
      <details><summary>Type the key in by hand</summary><p className="key">{factor.secret.match(/.{1,4}/g)?.join(" ")}</p></details>
      <p>3. Type the code the app shows now.</p>
      <CodeField value={code} onChange={setCode} />
    </AskForm>
  );
}

/** Shown once. Going on needs a tick, because there is no second look at them. */
export function RecoveryCodes({ codes, onDone, button = "Continue", inPanel }: { codes: string[]; onDone: () => void; button?: string; /** Which has a title of its own. */ inPanel?: boolean }) {
  const [kept, setKept] = useState(false);
  const [copied, setCopied] = useState(false);
  const text = `Recovery codes for cTrack (${window.location.host})\r\nEach works once.\r\n\r\n${codes.join("\r\n")}\r\n`;
  const save = () => {
    const url = URL.createObjectURL(new Blob([text], { type: "text/plain" }));
    const a = document.createElement("a");
    a.href = url; a.download = "ctrack-recovery-codes.txt"; a.click();
    setTimeout(() => URL.revokeObjectURL(url), 10_000);
  };
  return (
    <div className="stack" role="group" aria-label="Recovery codes">
      {!inPanel && <h2>Your recovery codes</h2>}
      <p>Keep them outside your phone: on paper or in a password manager. One of them lets you in when you have lost your phone, or lets you set a new password when you have forgotten it. Each works once. Earlier codes don't work any more.</p>
      <p><b>Keep them like a key.</b> Whoever has one of them and knows your address can set a new password for your account.</p>
      <ul className="codes">{codes.map((c) => <li key={c}>{c}</li>)}</ul>
      <div className="row">
        <button type="button" onClick={() => void navigator.clipboard.writeText(codes.join("\n")).then(() => setCopied(true), () => { /* not allowed here: they can be marked by hand */ })}>{copied ? "Copied" : "Copy"}</button>
        <button type="button" onClick={save}>Save as a file</button>
      </div>
      <label className="check"><input type="checkbox" checked={kept} onChange={(e) => setKept(e.target.checked)} />I have kept them. They are not shown again.</label>
      <button type="button" className="primary" disabled={!kept} onClick={onDone}>{button}</button>
    </div>
  );
}
