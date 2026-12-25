import { language, speak, type Entry } from "./t";

/** English is in the code; every other language is one file in lang/. A new one: add its file and its name here, and in the admin console's Settings page. */
export const languages: Record<string, string> = { en: "English", sl: "Slovenščina" };
const files = import.meta.glob<{ default: Record<string, Entry> }>("./lang/??.json");
const kept = "ctrack.language";

/** "browser" follows the browser; a language that isn't there becomes English. */
const actual = (setting: string) => {
  const wanted = setting === "browser" ? navigator.languages.map((l) => l.slice(0, 2)).find((l) => l in languages) : setting;
  return wanted && wanted in languages ? wanted : "en";
};

const read = () => { try { return localStorage.getItem(kept); } catch { return null; } };

/** Before the app is loaded: what the server allows only, else what this browser showed last, else the server's default. */
export async function chooseLanguage(): Promise<void> {
  const look = await fetch("/auth/look", { signal: AbortSignal.timeout(4000) }).then((r) => (r.ok ? r.json() as Promise<{ language: string; forced: boolean }> : null)).catch(() => null);
  const lang = actual((look?.forced ? look.language : read() ?? look?.language) ?? "en");
  const file = files[`./lang/${lang}.json`];
  // Without its texts the app still works, in English.
  const texts = file ? await file().catch(() => null) : { default: {} };
  speak(texts ? lang : "en", texts?.default ?? {});
  document.documentElement.lang = language();
}

/** What the signed-in person has chosen. Another language than the one shown takes a fresh page, once. */
export function follow(setting: string): void {
  try { localStorage.setItem(kept, setting); } catch { return; }
  if (actual(setting) !== language() && read() === setting && !tried(actual(setting))) window.location.reload();
}

/** Its texts could not be loaded a moment ago: go on with what is shown instead of loading again and again. */
const tried = (lang: string) => {
  const last = sessionStorage.getItem("ctrack.languageTried");
  const now = Date.now();
  sessionStorage.setItem("ctrack.languageTried", `${lang} ${now}`);
  return !!last && last.split(" ")[0] === lang && now - Number(last.split(" ")[1]) < 10_000;
};
