import { createElement, Fragment, type ReactNode } from "react";

/** A text in another language. With one form per number where the language needs it: "on" says which of the values counts. */
export type Entry = string | { on?: number; zero?: string; one?: string; two?: string; few?: string; other: string };

let entries: Record<string, Entry> = {};
let current = "en";
let plural = new Intl.PluralRules("en");
let appName = "Talerino";
/** Texts with values in them, for what the server says (see told). */
let patterns: [RegExp, string][] | null = null;

export const language = () => current;
export const app = () => appName;

/** Before anything of the app is loaded (main.tsx): some texts are read only once. */
export function speak(lang: string, texts: Record<string, Entry>, name = "Talerino") {
  current = lang;
  entries = texts;
  appName = name;
  plural = new Intl.PluralRules(lang);
  patterns = null;
}

function find(key: string, values: readonly unknown[]): string {
  // "Bin#throw away": what follows # tells two meanings of one English word apart.
  const entry = Object.hasOwn(entries, key) ? entries[key] : key.replace(/(?<=\w)#[\w ]+$/, "");
  if (typeof entry === "string") return entry;
  const n = Number(values[entry.on ?? 0]);
  if (n === 0 && entry.zero !== undefined) return entry.zero;
  return (Number.isFinite(n) ? entry[plural.select(n) as "one" | "two" | "few" | "other"] : undefined) ?? entry.other;
}

/** The English text in the chosen language. {0}, {1} stand for the values after it, {app} for the name of the app. */
export function t(key: string, ...values: (string | number | null | undefined)[]): string {
  return find(key, values).replace(/\{(app|\d+)\}/g, (_, i: string) => (i === "app" ? appName : String(values[Number(i)] ?? "")));
}

/** The same for texts with elements in them, such as a link in the middle of a sentence. */
export function tx(key: string, ...values: ReactNode[]): ReactNode {
  const parts = find(key, values).split(/\{(app|\d+)\}/).map((part, i) => (i % 2 === 0 ? part : part === "app" ? appName : values[Number(part)]));
  return createElement(Fragment, null, ...parts);
}

/** What the server says is English. The same list has it, also with names and numbers in it. */
export function told(message: string): string {
  if (Object.hasOwn(entries, message)) return t(message);
  patterns ??= Object.keys(entries).filter((k) => /\{\d\}/.test(k) && /\p{L}{3}/u.test(k)).sort((a, b) => b.length - a.length)
    .map((k) => [new RegExp(`^${k.split(/\{\d+\}/).map((p) => p.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join("(.+)")}$`), k]);
  for (const [pattern, key] of patterns) {
    const found = pattern.exec(message);
    if (!found) continue;
    const values: string[] = [];
    [...key.matchAll(/\{(\d+)\}/g)].forEach((m, i) => { values[Number(m[1])] = found[i + 1]; });
    return t(key, ...values);
  }
  return message;
}
