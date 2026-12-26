// Checks the user guide (docs/frontend.md): every chapter in every language with the same parts, and every name in bold is one the app really shows.
import { existsSync, readdirSync, readFileSync } from "node:fs";

const json = (path) => JSON.parse(readFileSync(path, "utf8"));
const sl = json("src/lang/sl.json");
const names = { en: new Set(Object.keys(sl).map((k) => k.split("#")[0])), sl: new Set(Object.values(sl).filter((v) => typeof v === "string")) };
// Not names of the app, but the beginning of a paragraph.
const words = { en: ["Android:", "iPhone:", "Owned by the community.", "Yours, but shared."], sl: ["Android:", "iPhone:", "V lasti skupnosti.", "Vaše, a v skupni rabi."] };
const wrong = [];
const chapters = json("src/guide/chapters.json");
for (const { id, slug, pages } of chapters) {
  const parts = {};
  for (const lang of Object.keys(names)) {
    const path = `src/guide/${lang}/${id}.md`;
    if (!existsSync(path)) { wrong.push(`${path} is missing`); continue; }
    const text = readFileSync(path, "utf8");
    if (!/^# .+\n\n/.test(text)) wrong.push(`${path}: begins with its title`);
    parts[lang] = text.split("\n").filter((l) => /^(#+|\d+\.|-) /.test(l)).map((l) => l.replace(/ .*/, "").replace(/\d+/, "1")).join(" ");
    for (const [, name] of text.matchAll(/\*\*(.+?)\*\*/g)) if (!names[lang].has(name) && !words[lang].includes(name)) wrong.push(`${path}: the app has no "${name}"`);
    if (!/^[a-z0-9-]+$/.test(slug[lang] ?? "")) wrong.push(`${id}: no address in ${lang}`);
  }
  if (parts.en !== parts.sl) wrong.push(`${id}: not the same parts in every language`);
  if (!pages.length) wrong.push(`${id}: belongs to no page`);
}
for (const lang of Object.keys(names)) for (const f of readdirSync(`src/guide/${lang}`).filter((f) => f !== "index.ts")) if (!chapters.some((c) => `${c.id}.md` === f)) wrong.push(`${lang}/${f} is not in chapters.json`);
// Every page of the menu has a chapter.
for (const [, path] of readFileSync("src/places.ts", "utf8").matchAll(/\["(\/[^"]*)", t\(/g)) if (!chapters.some((c) => c.pages.some((p) => p === path || (p !== "/" && path.startsWith(`${p}/`))))) wrong.push(`No chapter for ${path}`);
if (wrong.length) { console.error(wrong.join("\n")); process.exit(1); }
console.log(`${chapters.length} chapters of the guide, their names are those of the app`);
