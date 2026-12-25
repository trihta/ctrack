import { parse as read, type LiqeQuery } from "liqe";
import { addDays, addMonths, thisMonth, today } from "./format";
import { t } from "./t";

/** What the page asks for (docs/analytics.md). The query line, the menus and a click on a chart all change this one thing. */
export type Group = "category" | "shop" | "account" | "person" | "centre" | "project";
export type Step = "day" | "week" | "month" | "year";
export interface Filter { field: Group | "kind" | "details" | "text" | "amount"; values?: string[]; none?: boolean; not?: boolean; op?: string; minor?: number }
export interface Look {
  filters: Filter[]; by: Group; show: "expense" | "income"; period: "month" | "3" | "6" | "12" | "year" | "own"; from?: string; to?: string; step: Step | "auto"; compare: "" | "previous" | "year";
}
export type Names = Record<Group, string[]>;

export const groups: Group[] = ["category", "shop", "account", "person", "centre", "project"];
export const usual: Look = { filters: [], by: "category", show: "expense", period: "12", step: "auto", compare: "previous" };

/** The words of the query line, in the person's language. The English ones always work too. Without č, š and ž: they aren't needed to be understood. */
const words = (): Record<Filter["field"] | "by", string> => ({
  category: t("category#query"), shop: t("shop#query"), account: t("account#query"), person: t("person#query"), centre: t("centre#query"), project: t("project#query"),
  amount: t("amount#query"), kind: t("type#query"), details: t("details#query"), by: t("by#query"), text: "",
});
const choices = (): Record<string, [value: string, word: string][]> => ({
  kind: [["expense", t("expense#query")], ["income", t("income#query")]], details: [["visible", t("visible#query")], ["hidden", t("hidden#query")]],
});
const none = () => t("none#query");

const plain = (text: string) => text.normalize("NFD").replace(/\p{M}/gu, "").toLowerCase();
const quote = (value: string) => (/^\p{L}[\p{L}\d]*$/u.test(value) && !/^(and|or|not|true|false|null)$/i.test(value) && ![none(), "none"].includes(value.toLowerCase()) ? value : `"${value.replace(/["\\]/g, " ").trim()}"`);

/** What a filter looks like in the query line. A value on its own, for the button that removes it. */
export function filterText(f: Filter, value?: string | null): string {
  const w = words();
  const not = f.not ? "-" : "";
  if (f.field === "amount") return `${not}${w.amount}:${f.op === "=" ? "" : f.op}${(f.minor ?? 0) / 100}`;
  if (f.field === "text") return (f.values ?? []).map((v) => `${not}${quote(v)}`).join(" ");
  const said = (v: string) => choices()[f.field]?.find(([key]) => key === v)?.[1] ?? quote(v);
  return [...(f.values ?? []).filter((v) => value === undefined || v === value).map((v) => `${not}${w[f.field]}:${said(v)}`), ...(f.none && (value === undefined || value === null) ? [`${not}${w[f.field]}:${none()}`] : [])].join(" ");
}
export const toText = (look: Pick<Look, "filters" | "by">) => [...look.filters.map((f) => filterText(f)), ...(look.by === "category" ? [] : [`${words().by}:${words()[look.by]}`])].filter(Boolean).join(" ");

/**
 * Reads the query line. The library makes a tree of it; only what is known here is taken from the tree, and only as fields and values: no text of the person's
 * is ever part of what the database runs (AnalyticsEndpoints.cs checks it once more).
 */
export function toLook(text: string): { filters: Filter[]; by: Group } | { problem: string } {
  const w = words();
  const known = new Map<string, Filter["field"] | "by">();
  for (const [field, word] of Object.entries(w)) if (word) { known.set(plain(word), field as Filter["field"]); known.set(field === "kind" ? "type" : field, field as Filter["field"]); }
  // Outside of quotes: racun for račun, and 12.5 for 12,5.
  const simple = text.replace(/"(?:[^"\\]|\\.)*"?|[^"]+/g, (part) => (part.startsWith('"') ? part : part.replace(/[\p{L}\p{M}]+(?=:)/gu, plain).replace(/(:[<>]?=?\d+),(\d+)/g, "$1.$2")));
  let tree: LiqeQuery;
  try { tree = read(simple); } catch (e) { return { problem: t("The query cannot be read from position {0}. Use quotation marks for names with spaces or special characters.", ((e as { offset?: number }).offset ?? 0) + 1) }; }
  const filters: Filter[] = [];
  let by: Group = "category";
  let problem = "";
  const add = (f: Filter) => {
    // The same field again widens the choice: one of them is enough. Words, amounts and what is excluded stand for themselves.
    const same = f.field === "amount" || (f.field === "text" && f.not) ? undefined : filters.find((x) => x.field === f.field && !!x.not === !!f.not);
    if (!same) { filters.push(f); return; }
    same.values = [...new Set([...(same.values ?? []), ...(f.values ?? [])])];
    if (f.none) same.none = true;
  };
  const visit = (node: LiqeQuery, not: boolean): void => {
    if (problem) return;
    if (node.type === "EmptyExpression") return;
    if (node.type === "ParenthesizedExpression") return visit(node.expression, not);
    if (node.type === "UnaryOperator") return node.operand.type === "Tag" && !not ? visit(node.operand, true) : void (problem = t("Exclude one value at a time, e.g. {0}", `-${w.category}:…`));
    if (node.type === "LogicalExpression") {
      if (node.operator.operator === "OR") { problem = t("OR is not supported. Values of the same field are combined automatically: any of them matches."); return; }
      visit(node.left, not);
      return visit(node.right, not);
    }
    if (node.expression.type !== "LiteralExpression") { problem = t("Ranges and patterns are not supported."); return; }
    const value = String(node.expression.value ?? "null");
    if (node.field.type === "ImplicitField") { if (value) add({ field: "text", values: [value], not }); return; }
    const field = known.get(plain(node.field.name));
    if (!field) { problem = t("Unknown field: {0}", node.field.name); return; }
    const sign = (node.operator?.operator ?? ":").slice(1);
    if (field === "amount") {
      const amount = Number(value);
      if (!Number.isFinite(amount) || amount < 0 || amount > 1e12) { problem = t("Enter an amount, e.g. {0}", `${w.amount}:>100`); return; }
      add({ field, op: sign || "=", minor: Math.round(amount * 100), not });
      return;
    }
    if (sign && sign !== "=") { problem = t("Comparisons are available only for amounts."); return; }
    if (!value) { problem = t("Enter a value for {0}", node.field.name); return; }
    if (field === "by") {
      const group = groups.find((g) => plain(w[g]) === plain(value) || g === plain(value));
      if (group) by = group; else problem = t("Unknown value: {0}", value);
      return;
    }
    const fixed = choices()[field];
    if (fixed) {
      const found = fixed.find(([key, word]) => key === plain(value) || plain(word) === plain(value));
      if (found) add({ field, values: [found[0]], not }); else problem = t("Unknown value: {0}", value);
      return;
    }
    if (!node.expression.quoted && ["none", plain(none())].includes(plain(value))) add({ field, none: true, not });
    else add({ field, values: [value], not });
  };
  visit(tree, false);
  if (!problem && filters.length > 20) problem = t("Too many filters");
  return problem ? { problem } : { filters, by };
}

/** Adds a value to the filters, or takes it out again: what a click does. null stands for "nothing entered". */
export function toggle(filters: Filter[], field: Filter["field"], value: string | null): Filter[] {
  const at = filters.findIndex((f) => f.field === field && !f.not);
  const same = (v: string) => v.toLowerCase() === value?.toLowerCase();
  if (at < 0) return [...filters, value === null ? { field, none: true } : { field, values: [value] }];
  const old = filters[at];
  const values = value === null ? old.values ?? [] : old.values?.some(same) ? old.values.filter((v) => !same(v)) : [...(old.values ?? []), value];
  const next: Filter = { field, values, none: value === null ? !old.none : old.none };
  return next.values?.length || next.none ? filters.with(at, next) : filters.toSpliced(at, 1);
}
export const has = (filters: Filter[], field: Filter["field"], value: string | null) =>
  filters.some((f) => f.field === field && !f.not && (value === null ? !!f.none : !!f.values?.some((v) => v.toLowerCase() === value.toLowerCase())));

export function range(look: Look): { from: string; to: string } {
  const now = today();
  if (look.period === "own" && look.from && look.to) return { from: look.from, to: look.to };
  if (look.period === "year") return { from: `${now.slice(0, 4)}-01-01`, to: now };
  return { from: addMonths(`${thisMonth()}-01`, 1 - (look.period === "month" ? 1 : Number(look.period) || 12)), to: now };
}
const days = (from: string, to: string) => Math.round((Date.parse(to) - Date.parse(from)) / 86_400_000) + 1;
export function stepOf(look: Look): Step {
  if (look.step !== "auto") return look.step;
  const { from, to } = range(look);
  const n = days(from, to);
  return n <= 31 ? "day" : n <= 100 ? "week" : n <= 1200 ? "month" : "year";
}

/** The first day of the step a day is in, as the database counts: weeks begin on Monday. */
function start(day: string, step: Step): string {
  if (step === "month") return `${day.slice(0, 7)}-01`;
  if (step === "year") return `${day.slice(0, 4)}-01-01`;
  if (step === "day") return day;
  const [y, m, d] = day.split("-").map(Number);
  return addDays(day, -((new Date(y, m - 1, d).getDay() + 6) % 7));
}
const next = (day: string, step: Step) => (step === "day" ? addDays(day, 1) : step === "week" ? addDays(day, 7) : addMonths(day, step === "month" ? 1 : 12));
/** Every step of the period, also those without a payment. */
export function steps(from: string, to: string, step: Step): string[] {
  const all: string[] = [];
  for (let day = start(from, step); day <= to && all.length <= 500; day = next(day, step)) all.push(day);
  return all;
}
/** One step as a period of its own, cut to the one it is in. */
export function within(day: string, step: Step, from: string, to: string): { from: string; to: string } {
  const last = addDays(next(day, step), -1);
  return { from: day < from ? from : day, to: last > to ? to : last };
}

export interface Suggestion { label: string; apply: string; detail?: string; /** A field: its values come next. */ more?: boolean }
/** What could come next. `at` is where the word begins that it replaces. */
export function suggest(before: string, names: Names | undefined): { at: number; list: Suggestion[] } {
  const word = /(?:-?[\p{L}\p{M}]+:(?:[<>]=?)?(?:"[^"]*|[^\s"]*)|[^\s:"]*)$/u.exec(before)?.[0] ?? "";
  const at = before.length - word.length;
  const not = word.startsWith("-") ? "-" : "";
  const [head, rest] = word.includes(":") ? [word.slice(not.length, word.indexOf(":")), word.slice(word.indexOf(":") + 1)] : [word.slice(not.length), null];
  const w = words();
  const about: Record<string, string> = {
    category: t("Category"), shop: t("Shop"), account: t("Account"), person: t("Person"), centre: t("Cost centre"), project: t("Project"), amount: t("Amount"), kind: t("Expense or income"), details: t("Visibility of details"), by: t("Group by"),
  };
  const fields = Object.entries(w).filter(([f, x]) => x && !(not && f === "by"));
  if (rest === null) return { at, list: fields.filter(([f, x]) => plain(x).startsWith(plain(head)) || plain(about[f]).startsWith(plain(head))).map(([f, x]) => ({ label: `${not}${x}:`, apply: `${not}${x}:`, detail: about[f], more: true })) };
  const field = fields.find(([f, x]) => plain(x) === plain(head) || f === plain(head))?.[0];
  if (!field) return { at, list: [] };
  const begin = `${not}${w[field as Group]}:`;
  const typed = plain(rest.replace(/"/g, ""));
  const give = (values: [string, string][]) => ({ at, list: values.map(([label, value]) => ({ label, apply: `${begin}${value} ` })) });
  if (field === "amount") return rest ? { at, list: [] } : { at, list: [">100", ">=50", "<20"].map((x) => ({ label: `${begin}${x}`, apply: `${begin}${x} ` })) };
  if (field === "by") return give(groups.filter((g) => plain(w[g]).startsWith(typed)).map((g) => [w[g], w[g]]));
  if (choices()[field]) return give(choices()[field].filter(([, x]) => plain(x).startsWith(typed)).map(([, x]) => [x, x]));
  const all = names?.[field as Group] ?? [];
  const fits = [...all.filter((n) => plain(n).startsWith(typed)), ...all.filter((n) => !plain(n).startsWith(typed) && plain(n).includes(typed))].slice(0, 50);
  return give([...fits.map((n): [string, string] => [n, quote(n)]), ...(plain(none()).startsWith(typed) ? [[none(), none()] as [string, string]] : [])]);
}
