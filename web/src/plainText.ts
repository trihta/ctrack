import { t } from "./t";
/** Longer than this a page is shown as it was written: formatting it would keep the browser busy for seconds. */
const longest = 100_000;
/** Nobody writes lists in lists or quotes in quotes this deep, and the formatter runs out of memory for them. */
const deepest = 50;

/** Why a text is better shown as it was written, or null when it can be formatted. Quick: it looks at each character a few times at most. */
export function whyPlain(text: string): string | null {
  if (text.length > longest) return t("This page is too long to be shown with its formatting.");
  let brackets = 0, marks = 0;
  for (const line of text.split("\n")) {
    if (!line.trim()) { brackets = marks = 0; continue; } // what is inside a line ends with its paragraph
    if (blocks(line) > deepest) return tooDeep;
    for (let i = 0; i < line.length; i++) {
      const ch = line[i];
      if (ch === "\\") i++;
      else if (ch === "[") { if (++brackets > deepest) return tooDeep; }
      else if (ch === "]") brackets = Math.max(0, brackets - 1);
      else if (ch === "*" || ch === "_" || ch === "~") {
        let end = i + 1;
        while (line[end] === "*" || line[end] === "_" || line[end] === "~") end++;
        const opens = end < line.length && !/\s/.test(line[end]), closes = i > 0 && !/\s/.test(line[i - 1]);
        if (opens && !closes) marks += end - i;
        else if (closes && !opens) marks = Math.max(0, marks - (end - i));
        else if (opens && end - i > deepest) return tooDeep;
        if (marks > deepest) return tooDeep;
        i = end - 1;
      }
    }
  }
  return null;
}
const tooDeep = t("This page is nested too deeply to be shown with its formatting.");

/** How many quotes and lists a line is in: the signs at its start, and two spaces for each list around it. */
function blocks(line: string): number {
  let depth = 0, spaces = 0;
  for (let i = 0; i < line.length; i++) {
    const ch = line[i];
    if (ch === " ") spaces++;
    else if (ch === "\t") spaces += 4;
    else if (ch === ">") depth++;
    else if ((ch === "-" || ch === "+" || ch === "*") && /\s/.test(line[i + 1] ?? "")) depth++;
    else {
      const number = /^\d{1,9}[.)](?=\s)/.exec(line.slice(i, i + 11));
      if (!number) break;
      depth++;
      i += number[0].length - 1;
    }
  }
  return depth + Math.floor(spaces / 2);
}
