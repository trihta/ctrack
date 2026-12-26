import { language, t } from "./t";
const browserLocale = typeof navigator !== "undefined" ? navigator.language : "sl-SI";
let locale = browserLocale;
let defaultCurrency = "EUR";
/** For dates with words in them: the names of months are in the language of the app. */
const worded = () => (language() === "en" || locale.startsWith(language()) ? locale : language());

/** The user's choices from Settings > Defaults. Called before anything is drawn. */
export function setFormats(chosenLocale: string | null | undefined, currency: string | undefined): void {
  locale = chosenLocale ?? browserLocale;
  defaultCurrency = currency ?? "EUR";
}

export function money(minor: number | null | undefined, currency = defaultCurrency): string {
  if (minor === null || minor === undefined) return "—";
  const cents = Math.round(minor) || 0; // never "-0"
  const format = new Intl.NumberFormat(locale, { style: "currency", currency, useGrouping: "always" });
  // Forints and yen are written without decimals, but what is stored must add up on the page too.
  return (cents % 100 !== 0 && format.resolvedOptions().maximumFractionDigits! < 2
    ? new Intl.NumberFormat(locale, { style: "currency", currency, useGrouping: "always", minimumFractionDigits: 2 }) : format).format(cents / 100);
}

/** Does the person write 12,50? Then their spreadsheet expects semicolons between the columns of a CSV. */
export const decimalComma = () => new Intl.NumberFormat(locale).format(1.5).includes(",");

/** The largest amount the server keeps. */
const largest = 100_000_000_000_000;

const plainAmount = (text: string) => text.replace(/\p{Sc}|EUR/giu, "").replace(/[\u2212\u2013]/g, "-").replace(/\s+/g, " ").replace(/\u2019/g, "'").trim().replace(/^- /, "-");

/** Is it a thousand or a decimal sign? "1.234" can be both. */
const unclear = (s: string) => /^-?(\d{1,3})[.,](\d{3})$/.exec(s);

/**
 * "12,34", "12.34", "1.234,56", "1,234.56", "1'234.56" and "1 234,56" → minor units; null if it isn't an amount, or if it can be read in
 * two ways ("1.234"). Never use a null as nothing: say amountProblem().
 */
export function parseMoney(text: string): number | null {
  const s = plainAmount(text);
  if (unclear(s)) return null;
  const m = /^(-?)(\d+)(?:[.,](\d{0,2}))?$/.exec(s) ?? /^(-?)(\d{1,3}(?:([.,' ])\d{3})(?:\3\d{3})*)(?:(?!\3)[.,](\d{0,2}))?$/.exec(s);
  if (!m) return null;
  const minor = Number(m[2].replace(/\D/g, "")) * 100 + Number((m[m.length - 1] ?? "").replace(/\D/g, "").padEnd(2, "0"));
  return minor > largest ? null : m[1] && minor ? -minor : minor;
}

/** Why an amount can't be taken, in words; otherwise what the form itself has to say. */
export function amountProblem(text: string, otherwise = t("Enter an amount, e.g. 12,50")): string {
  const s = plainAmount(text);
  const two = unclear(s);
  if (two) return t("{0} is ambiguous. Enter {1} or {2}.", s, Number(two[1] + two[2]), `${two[1]}.${two[2]},00`);
  return /^-?[\d.,' ]{15,}$/.test(s) ? t("The amount is too large") : otherwise;
}

/** "3,2", "-15" or "3 %" → a number; null if it isn't one. */
export function parsePercent(text: string): number | null {
  const s = text.replace(/[\s%]/g, "").replace(/[\u2212\u2013]/g, "-").replace(",", ".");
  return /^-?\d{1,3}(\.\d{0,4})?$/.test(s) ? Number(s) : null;
}

/** "2,5" or "2.5" → 2.5; null if it isn't a quantity above zero. */
export function parseQuantity(text: string): number | null {
  const s = text.trim().replace(",", ".");
  return /^\d{1,9}(\.\d*)?$/.test(s) && Number(s) > 0 ? Number(s) : null;
}

export function minorToInput(minor: number | null | undefined): string {
  return minor === null || minor === undefined ? "" : (minor / 100).toFixed(2).replace(".", (1.5).toLocaleString(locale).includes(",") ? "," : ".");
}

/** A quantity for an input: "2,5" where that is how it is written. */
export function decimal(n: number | null): string {
  return n === null ? "" : n.toLocaleString(locale, { useGrouping: false, maximumFractionDigits: 3 });
}

export function date(iso: string | null | undefined): string {
  if (!iso) return "—";
  const d = new Date(iso.length === 10 ? iso + "T00:00:00" : iso);
  return d.toLocaleDateString(worded(), { day: "numeric", month: "short", year: d.getFullYear() === new Date().getFullYear() ? undefined : "numeric" });
}

export function dateTime(iso: string | null | undefined): string {
  if (!iso) return "—";
  return new Date(iso).toLocaleString(worded(), { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });
}

/** The time of day alone. */
export function time(iso: string): string {
  return new Date(iso).toLocaleTimeString(locale, { hour: "2-digit", minute: "2-digit" });
}

export function ago(iso: string | null | undefined): string {
  if (!iso) return t("never");
  const s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 60) return t("{0}s ago", s);
  if (s < 3600) return t("{0} min ago", Math.round(s / 60));
  if (s < 86400) return t("{0} h ago", Math.round(s / 3600));
  return t("{0} days ago", Math.round(s / 86400));
}

export function today(): string {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;
}

export function thisMonth(): string {
  return today().slice(0, 7);
}

const iso = (d: Date) => `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`;

export function addDays(day: string, by: number): string {
  const [y, m, d] = day.split("-").map(Number);
  return iso(new Date(y, m - 1, d + by));
}

/** The same day some months later (or another day of the month), or the month's last day when it is shorter. */
export function addMonths(day: string, by: number, on?: number): string {
  const [y, m, d] = day.split("-").map(Number);
  return iso(new Date(y, m - 1 + by, Math.min(on ?? d, new Date(y, m + by, 0).getDate())));
}

/** "2026-12" moved by a number of months. */
export function shiftMonth(ym: string, by: number): string {
  const [y, m] = ym.split("-").map(Number);
  const d = new Date(y, m - 1 + by, 1);
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}`;
}

export function monthName(ym: string): string {
  const [y, m] = ym.split("-").map(Number);
  return new Date(y, m - 1, 1).toLocaleDateString(worded(), { month: "short" });
}

export function monthYear(ym: string): string {
  const [y, m] = ym.split("-").map(Number);
  return new Date(y, m - 1, 1).toLocaleDateString(worded(), { month: "long", year: "numeric" });
}

/** Why a date read from a receipt deserves a second look; null when it looks normal. */
export function receiptDateWarning(read: string | null | undefined, chosen: string): string | null {
  const days = Math.round((new Date(today() + "T00:00:00").getTime() - new Date(chosen + "T00:00:00").getTime()) / 86_400_000);
  if (days < 0) return t("This date is in the future. Compare it with the photo.");
  if (days > 31) return t("This date is {0} days in the past; the entry will be recorded in {1}. Compare it with the photo.", days, monthYear(chosen.slice(0, 7)));
  if (!read) return t("No date could be read. Today's date has been entered. Compare it with the photo.");
  return null;
}

export const visibilityLabel: Record<string, string> = {
  account: t("Everyone on account"),
  amount_only: t("Amount only"),
  custom: t("Selected people"),
};
