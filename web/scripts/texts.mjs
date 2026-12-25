// Checks that every text of the app is in every language: node scripts/texts.mjs [--list]. Runs with every build.
import { readdirSync, readFileSync } from "node:fs";

const files = readdirSync("src", { recursive: true }).filter((f) => /\.tsx?$/.test(f) && f !== "t.ts").sort();
const used = new Map();

/** Everything in quotes in the first argument of t(…) and tx(…): it can be a choice between texts. */
for (const file of files) {
  const s = readFileSync(`src/${file}`, "utf8");
  for (const call of s.matchAll(/(?<![\w.$])tx?\(/g)) {
    let i = call.index + call[0].length;
    let depth = 0;
    let before = "";
    for (; i < s.length; i++) {
      const c = s[i];
      if (c === '"') {
        let j = i + 1;
        while (s[j] !== '"') j += s[j] === "\\" ? 2 : 1;
        const text = JSON.parse(s.slice(i, j + 1));
        if (!/(===|!==)\s*$/.test(before)) used.set(text, [...(used.get(text) ?? []), file]);
        before = "";
        i = j;
      } else if ("([{".includes(c)) depth++;
      else if (")]}".includes(c)) { if (depth-- === 0) break; }
      else if (c === "," && depth === 0) break;
      else before += c;
    }
  }
}

if (process.argv.includes("--list")) {
  let last = "";
  for (const [text, where] of used) {
    if (where[0] !== last) console.log(`\n# ${(last = where[0])}`);
    console.log(JSON.stringify(text));
  }
  process.exit();
}

// What the server says isn't in the app's own code: src/lang/server.json lists it.
const server = JSON.parse(readFileSync("src/lang/server.json", "utf8"));
const holes = (text) => [...new Set(text.match(/\{(app|\d+)\}/g) ?? [])].sort().join();
let bad = 0;
const say = (what) => { bad++; console.error(what); };
// The app speaks professionally: docs/frontend.md, Wording.
const chatty = /\b\w+(n't|'re|'ve|'ll)\b|\b(it's|that's|there's|whoever|somebody|nobody|anybody|by itself|by themselves|for good|any more|in a moment|all the same)\b/i;
for (const text of [...used.keys(), ...server]) if (chatty.test(text)) say(`Not professional wording (docs/frontend.md): ${JSON.stringify(text)}`);
for (const name of readdirSync("src/lang").filter((f) => /^[a-z]{2}\.json$/.test(f))) {
  const entries = JSON.parse(readFileSync(`src/lang/${name}`, "utf8"));
  for (const text of [...used.keys(), ...server]) if (!Object.hasOwn(entries, text)) say(`${name} lacks ${JSON.stringify(text)}`);
  for (const [text, entry] of Object.entries(entries)) {
    if (!used.has(text) && !server.includes(text)) say(`${name} has ${JSON.stringify(text)}, which nothing uses`);
    const forms = typeof entry === "string" ? [entry] : Object.entries(entry).filter(([k]) => k !== "on").map(([, v]) => v);
    for (const form of forms) if (typeof entry === "string" ? holes(form) !== holes(text) : holes(form).split(",").some((h) => !holes(text).includes(h))) say(`${name}: other values in ${JSON.stringify(form)} than in ${JSON.stringify(text)}`);
  }
}
if (bad) process.exit(1);
console.log(`${used.size} texts, complete in every language`);
