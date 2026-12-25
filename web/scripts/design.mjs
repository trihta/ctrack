// Holds the app to docs/design.md: what can be checked by reading the code. Runs with every build.
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";

const root = new URL("../src", import.meta.url).pathname;
const files = (dir) => readdirSync(dir, { withFileTypes: true }).flatMap((f) => (f.isDirectory() ? files(join(dir, f.name)) : [join(dir, f.name)]));
const wrong = [];
const say = (file, line, what) => wrong.push(`${file.slice(root.length + 1)}:${line}  ${what}`);

const css = join(root, "styles.css");
const lines = readFileSync(css, "utf8").split("\n");
const end = lines.findIndex((l) => l.startsWith("}"));
const sizes = ["11", "12", "13", "14", "15", "16", "20", "24"], radii = ["0", "2px", "4px", "6px", "8px", "12px", "50%", "99px", "var(--radius)"];
lines.forEach((l, i) => {
  if (i <= end) return;
  // The camera page is dark, and the kinds of the calendar have a colour each.
  if (!/^\s*\.scan\b/.test(l) && !l.includes("--dot: #")) for (const [c] of l.replace(/url\("[^"]*"\)/g, "").matchAll(/#[0-9a-fA-F]{3,8}\b/g)) say(css, i + 1, `the colour ${c}: use one that has a name at the top of the file`);
  for (const [, s] of l.matchAll(/font-size: ([\d.]+)px/g)) if (!sizes.includes(s)) say(css, i + 1, `text of ${s} px: the sizes are ${sizes.join(", ")}`);
  for (const [, r] of l.matchAll(/border-radius: ([^;}]+)/g)) for (const x of r.trim().split(/\s+/)) if (!radii.includes(x)) say(css, i + 1, `corners of ${x}: use ${radii.join(", ")}`);
});

for (const file of files(root).filter((f) => f.endsWith(".tsx"))) {
  const text = readFileSync(file, "utf8");
  const at = (index) => text.slice(0, index).split("\n").length;
  // Only what depends on a value belongs there, such as the length of a bar.
  for (const m of text.matchAll(/style=\{\{([^}]*)\}\}/g)) if (!/[a-z]\w*[.(]|\+|\*/i.test(m[1].replace(/"[^"]*"/g, "")) && !m[1].includes("var(--")) say(file, at(m.index), "a fixed style: use a class");
  if (!file.endsWith("icons.tsx")) for (const m of text.matchAll(/["'`]#[0-9a-fA-F]{6}\b/g)) say(file, at(m.index), "a colour: use a class");
  if (!file.endsWith("Choose.tsx")) for (const m of text.matchAll(/<select\b[^]*?<\/select>/g)) if (m[0].includes(".map(")) say(file, at(m.index), "a drop-down over data: use <Choose>");
  // The first is shown while the app starts, the second is a sheet of paper with its own head.
  if (/<main className="page/.test(text) && !text.includes("<PageHead") && !/(App|PageEditor)\.tsx$/.test(file)) say(file, 1, "a page without <PageHead>");
}
if (wrong.length) { console.error(wrong.join("\n")); console.error(`\n${wrong.length} against docs/design.md`); process.exit(1); }
console.log("The design follows docs/design.md");
